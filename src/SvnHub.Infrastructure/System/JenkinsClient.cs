using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using SvnHub.App.Support;
using SvnHub.App.System;

namespace SvnHub.Infrastructure.System;

public sealed class JenkinsClient(HttpClient http) : IJenkinsClient
{
    public IJenkinsApi Connect(Uri baseUrl, string userName, string token) => new JenkinsApi(http, baseUrl, userName, token);
}

internal sealed class JenkinsApi(HttpClient http, Uri baseUrl, string userName, string token) : IJenkinsApi
{
    private const string FolderClass = "com.cloudbees.hudson.plugins.folder.Folder";
    private readonly AuthenticationHeaderValue authorization =
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{token}")));

    public async Task<OperationResult<string>> TestAsync(CancellationToken cancellationToken)
    {
        var identity = await GetAsync<Identity, string>(baseUrl, "whoAmI/api/json?tree=authenticated,anonymous,name", (user, _) =>
        {
            // Jenkins can report authenticated=true for an anonymous principal.
            if (user.Anonymous == true)
                return OperationResult<string>.Fail("Jenkins sees an anonymous user. Check the API token and whether the proxy forwards the Authorization header.");
            if (user.Anonymous != false || !user.Authenticated ||
                !string.Equals(user.Name, userName, StringComparison.OrdinalIgnoreCase))
                return OperationResult<string>.Fail("Jenkins did not authenticate the specified user. Check the username and API token.");
            return OperationResult<string>.Ok(userName);
        }, cancellationToken);
        if (!identity.Success) return identity;

        return await GetAsync<Root, string>(baseUrl, "api/json?tree=mode", (root, headers) =>
        {
            if (root.Mode == null) throw new JsonException();
            var version = headers.TryGetValues("X-Jenkins", out var values) &&
                Version.TryParse(values.FirstOrDefault(), out var parsed) ? $" {parsed}" : "";
            return OperationResult<string>.Ok($"Connected to Jenkins{version} as {userName}. API read access confirmed.");
        }, cancellationToken);
    }

    private const string BranchSources = "sources[source[_class]]";
    private const string SourceFields = BranchSources + ",scm[locations[remote]]";

    private Task<OperationResult<Item[]>> ReadItemsAsync(string folder, string fields, CancellationToken ct) =>
        GetAsync<Item, Item[]>(JenkinsPath.Item(baseUrl, folder), $"api/json?tree=jobs[{fields}]", (parent, _) =>
        {
            if (folder.Length > 0 && parent.Class != FolderClass)
                return OperationResult<Item[]>.Fail("Choose a regular Jenkins folder.");
            return OperationResult<Item[]>.Ok(parent.Jobs ?? throw new JsonException());
        }, ct);

    private async Task<JenkinsSvnJob[]> ReadSourcesAsync(string folder, Item[] jobs, CancellationToken ct)
    {
        var results = new JenkinsSvnJob[jobs.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        await Parallel.ForEachAsync(Enumerable.Range(0, jobs.Length), options, async (i, token) =>
        {
            var name = JenkinsPath.Child(folder, jobs[i].Name);
            var result = await SourceUrlsAsync(name, jobs[i], token);
            results[i] = new(name, result.Value ?? [], result.Error);
        });
        return results;
    }

    public async Task<OperationResult<JenkinsSvnFolder>> GetSvnFolderAsync(string folder, IReadOnlySet<string>? selected,
        CancellationToken cancellationToken)
    {
        var items = await ReadItemsAsync(folder, "name," + SourceFields, cancellationToken);
        if (items.Value == null) return OperationResult<JenkinsSvnFolder>.Fail(items.Error!);
        var valid = items.Value.Where(i => JenkinsPath.IsName(i.Name) && JenkinsPath.IsProject(JenkinsPath.Child(folder, i.Name)));
        // Multibranch projects are jobs. Walking their children would link individual branches a second time.
        var folders = valid.Where(i => i.Class == FolderClass).Select(i => JenkinsPath.Child(folder, i.Name)).ToArray();
        var jobs = valid.Where(i => i.Class != FolderClass && (selected == null || selected.Contains(JenkinsPath.Child(folder, i.Name))));
        var sources = await ReadSourcesAsync(folder, jobs.ToArray(), cancellationToken);
        return OperationResult<JenkinsSvnFolder>.Ok(new(folders, sources));
    }

    public async Task<OperationResult<JenkinsFolder>> GetFolderAsync(string folder, JenkinsFolderMode mode,
        SvnRepositoryUrls repository, CancellationToken cancellationToken)
    {
        var fields = mode switch
        {
            JenkinsFolderMode.Link or JenkinsFolderMode.Setup => "name," + SourceFields + ",jobs[name]{0,1}",
            JenkinsFolderMode.Copy => "name," + BranchSources,
            _ => "name"
        };
        var contents = await ReadItemsAsync(folder, fields, cancellationToken);
        if (contents.Value == null) return OperationResult<JenkinsFolder>.Fail(contents.Error!);

        var items = contents.Value.Where(j => JenkinsPath.IsName(j.Name)).OrderBy(j => j.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var folders = items.Where(j => j.Class == FolderClass).Select(j => j.Name).ToArray();
        var jobs = items.Where(j => j.Class != FolderClass).ToArray();
        var empty = jobs.Where(j => j is { Sources.Length: 0, Jobs.Length: 0, Scm: null }).Select(j => j.Name).ToArray();
        if (mode == JenkinsFolderMode.Link)
        {
            var sources = await ReadSourcesAsync(folder, jobs, cancellationToken);
            var projects = jobs.Where((_, i) => repository.MatchPaths(sources[i].Sources).Length > 0).Select(j => j.Name).ToArray();
            return OperationResult<JenkinsFolder>.Ok(new(folders, projects, null, sources.Any(m => m.Error != null)) { EmptyPipelines = empty });
        }
        if (mode == JenkinsFolderMode.Copy)
        {
            var templates = jobs.Where(j => j.Sources is [{ Source.Class: JenkinsProjectXml.Subversion }]).Select(j => j.Name);
            return OperationResult<JenkinsFolder>.Ok(new(folders, templates.ToArray(), null));
        }

        // Some accounts can create jobs but cannot list plugins. Let Jenkins validate those requests.
        var plugins = await GetAsync<PluginList, string[]>(baseUrl, "pluginManager/api/json?tree=plugins[shortName,active]", (list, _) =>
        {
            if (list.Plugins is not { Length: > 0 }) throw new JsonException();
            var required = new[] { "subversion", "workflow-multibranch" };
            return OperationResult<string[]>.Ok(required.Except(list.Plugins.Where(p => p.Active).Select(p => p.ShortName)).ToArray());
        }, cancellationToken);
        return OperationResult<JenkinsFolder>.Ok(new(folders, jobs.Select(j => j.Name).ToArray(), plugins.Value) { EmptyPipelines = empty });
    }

    public Task<OperationResult<JenkinsCredential[]>> GetSvnCredentialsAsync(string context, string repositoryUrl,
        CancellationToken cancellationToken)
    {
        // Use the Subversion source's own picker so Jenkins applies folder and URL restrictions.
        var path = $"descriptorByName/{JenkinsProjectXml.Subversion}/fillCredentialsIdItems?remoteBase={Uri.EscapeDataString(repositoryUrl)}";
        return GetAsync<CredentialList, JenkinsCredential[]>(JenkinsPath.Item(baseUrl, context), path, (list, _) =>
        {
            if (list.Values == null) throw new JsonException();
            // With permission the plugin includes an empty "none" option, even when there are no matches.
            if (list.Values.Length == 0)
                return OperationResult<JenkinsCredential[]>.Fail("Jenkins did not provide credential choices for this location.");
            var credentials = list.Values
                .Where(option => !string.IsNullOrWhiteSpace(option?.Value))
                .DistinctBy(option => option.Value)
                .Select(option => new JenkinsCredential(option.Value, string.IsNullOrWhiteSpace(option.Name) ? option.Value : option.Name))
                .ToArray();
            return OperationResult<JenkinsCredential[]>.Ok(credentials);
        }, cancellationToken);
    }

    private Task<OperationResult<string?[]>> SourceUrlsAsync(string name, Item item, CancellationToken ct)
    {
        // Freestyle exports its URLs directly. Pipeline and Multibranch require the actual SCM configuration.
        if (item.Scm is { } scm)
            return Task.FromResult(OperationResult<string?[]>.Ok(item.Sources == null && scm.Class == JenkinsProjectXml.SubversionScm &&
                scm.Locations is { } locations ? locations.Select(l => l.Remote).ToArray() : []));
        if (item.Sources is { } sources && (sources.Length == 0 || sources.Any(s => s.Source?.Class != JenkinsProjectXml.Subversion)))
            return Task.FromResult(OperationResult<string?[]>.Ok([]));
        if (item.Class == FolderClass) return Task.FromResult(OperationResult<string?[]>.Ok([]));
        return ReadConfigAsync(name, bytes => JenkinsProjectXml.SourceUrls(bytes, item.Sources != null), ct);
    }

    private Task<OperationResult<T>> ReadConfigAsync<T>(string fullName, Func<byte[], OperationResult<T>> read, CancellationToken ct)
    {
        var uri = new Uri(JenkinsPath.Item(baseUrl, fullName), "config.xml");
        return SendAsync(new HttpRequestMessage(HttpMethod.Get, uri), async response =>
        {
            if (response.StatusCode == HttpStatusCode.Forbidden)
                return OperationResult<T>.Fail("The Jenkins account needs access to the project's configuration.");
            if (!response.IsSuccessStatusCode) return Failure<T>(response.StatusCode);
            try
            {
                return read(await response.Content.ReadAsByteArrayAsync(ct));
            }
            catch (XmlException ex)
            {
                return OperationResult<T>.Fail($"Invalid Jenkins XML at line {ex.LineNumber}, column {ex.LinePosition}.");
            }
        }, ct);
    }

    public async Task<OperationResult<JenkinsTemplate>> GetTemplateAsync(string fullName, CancellationToken cancellationToken,
        bool configureExisting = false)
    {
        var config = await ReadConfigAsync(fullName, bytes => JenkinsProjectXml.Read(bytes, configureExisting), cancellationToken);
        return config.Value == null ? OperationResult<JenkinsTemplate>.Fail(config.Error!)
            : OperationResult<JenkinsTemplate>.Ok(config.Value.Preview());
    }

    public async Task<OperationResult<JenkinsCreation>> CreateAsync(JenkinsPipeline pipeline, CancellationToken cancellationToken)
    {
        JenkinsProjectXml config;
        var setup = pipeline.ConfigureExisting;
        if ((setup ? pipeline.FullName : pipeline.Template) is { } name)
        {
            var result = await ReadConfigAsync(name, bytes => JenkinsProjectXml.Read(bytes, setup), cancellationToken);
            if (result.Value == null) return OperationResult<JenkinsCreation>.Fail(result.Error!);
            config = result.Value;
            if (config.Preview().Fingerprint != pipeline.Fingerprint)
                return OperationResult<JenkinsCreation>.Fail("The Jenkins project changed. Review its settings and try again.");
        }
        else
            config = JenkinsProjectXml.Standard();

        var uri = setup
            ? new Uri(JenkinsPath.Item(baseUrl, pipeline.FullName), "config.xml")
            : new Uri(JenkinsPath.Item(baseUrl, pipeline.Folder), "createItem?name=" + Uri.EscapeDataString(pipeline.Name));
        var content = new StringContent(config.Configure(pipeline), Encoding.UTF8, "application/xml");
        // Finish this mutation even if the browser disconnects. The HTTP client still applies its timeout.
        cancellationToken.ThrowIfCancellationRequested();
        var created = await PostAsync(uri, content, null, CancellationToken.None);
        if (!created.Success) return OperationResult<JenkinsCreation>.Fail(created.Error + " Check Jenkins before retrying.");
        return OperationResult<JenkinsCreation>.Ok(new(config.Disabled));
    }

    public Task<OperationResult<string>> ScanAsync(string fullName, CancellationToken cancellationToken)
    {
        var project = JenkinsPath.Item(baseUrl, fullName);
        return PostAsync(new Uri(project, "build"), new FormUrlEncodedContent([]), project, cancellationToken);
    }

    public Task<OperationResult<CiBuilds>> GetBuildsAsync(string fullName, SvnRepositoryUrls repository, CancellationToken cancellationToken,
        bool statusOnly = false)
    {
        var project = JenkinsPath.Item(baseUrl, fullName);
        // Request at most one entry with no fields. Jenkins returns [] or [{}].
        const string summary = "number,result,building,timestamp";
        var fields = statusOnly ? $"lastBuild[{summary}]" :
            $"displayName,lastBuild[{summary},artifacts{{0,1}},changeSet[revisions[module,revision]],changeSets[revisions[module,revision]]]";
        return GetAsync<Item, CiBuilds>(project, $"api/json?tree=buildable,{SourceFields},{fields},jobs[name,{fields}]",
            async (data, _) =>
            {
                var match = await SourceUrlsAsync(fullName, data, cancellationToken);
                var paths = repository.MatchPaths(match.Value ?? []);
                if (paths.Length == 0)
                    return OperationResult<CiBuilds>.Fail(match.Error ?? "The Jenkins project's SVN source does not match this repository.");
                // With several distinct sources the job name alone cannot identify the checkout.
                var source = paths.Length == 1 ? paths[0] : null;

                // Plugin-defined Multibranch projects also expose sources and child jobs.
                if (data.Jobs != null && data.Sources != null && data.LastBuild.ValueKind == JsonValueKind.Undefined)
                {
                    var builds = data.Jobs.Select(job =>
                    {
                        if (!IsSegment(job.Name) || job.LastBuild.ValueKind == JsonValueKind.Undefined) throw new JsonException();
                        // Jenkins already encodes slashes in a branch name. Escape it once more as a URL segment.
                        var uri = new Uri(project, "job/" + Uri.EscapeDataString(job.Name) + "/");
                        var path = source == null ? null : source.TrimEnd('/') + "/" + Uri.UnescapeDataString(job.Name);
                        return ToBuild(uri, job.DisplayName ?? job.Name, job.LastBuild.Deserialize<Build>(JsonSerializerOptions.Web), path);
                    });
                    return OperationResult<CiBuilds>.Ok(new(true, data.Buildable, builds.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToArray()));
                }
                // Freestyle, Pipeline and other jobs expose lastBuild, including null before their first build.
                if (data.Class != FolderClass && data.LastBuild.ValueKind is JsonValueKind.Object or JsonValueKind.Null)
                {
                    var last = data.LastBuild.Deserialize<Build>(JsonSerializerOptions.Web);
                    return OperationResult<CiBuilds>.Ok(new(false, false, [ToBuild(project, data.DisplayName ?? fullName, last, source)]));
                }
                return OperationResult<CiBuilds>.Fail("Choose a Jenkins job with build results or a Multibranch Pipeline.");
            }, cancellationToken);
    }

    private static CiBuild ToBuild(Uri item, string name, Build? build, string? svnPath)
    {
        var url = build == null ? item : new Uri(item, $"{build.Number}/");
        var artifacts = build?.Artifacts is { Length: > 0 }
            ? new CiArtifacts(new Uri(url, "artifact/*zip*/archive.zip"), new Uri(url, "artifact/"))
            : null;

        var status = build?.Building == true ? CiStatus.Running : build?.Result switch
        {
            null => CiStatus.Pending, "SUCCESS" => CiStatus.Success, "FAILURE" => CiStatus.Failure,
            "UNSTABLE" => CiStatus.Unstable, "ABORTED" => CiStatus.Aborted, "NOT_BUILT" => CiStatus.Skipped,
            _ => CiStatus.Unknown
        };
        var revisions = (build?.ChangeSets ?? []).SelectMany(c => c.Revisions ?? [])
            .Concat(build?.ChangeSet?.Revisions ?? []).Where(r => r.Revision > 0 && !string.IsNullOrEmpty(r.Module))
            .Distinct().ToArray();
        DateTimeOffset? scheduledAt = build?.Timestamp is long ms && ms > 0 && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        return new(name, url, build?.Number, status, artifacts, revisions, svnPath, scheduledAt);
    }

    private static bool IsSegment(string value) => !string.IsNullOrEmpty(value) && value is not (".." or ".") &&
        !value.Contains('/') && !value.Contains('\\') && !value.Any(char.IsControl);

    private Task<OperationResult<T>> GetAsync<TResponse, T>(Uri parent, string path,
        Func<TResponse, HttpResponseHeaders, OperationResult<T>> convert, CancellationToken cancellationToken)
        where TResponse : class =>
        GetAsync<TResponse, T>(parent, path, (data, headers) => Task.FromResult(convert(data, headers)), cancellationToken);

    private Task<OperationResult<T>> GetAsync<TResponse, T>(Uri parent, string path,
        Func<TResponse, HttpResponseHeaders, Task<OperationResult<T>>> convert, CancellationToken cancellationToken)
        where TResponse : class
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(parent, path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return SendAsync(request, async response =>
        {
            if (!response.IsSuccessStatusCode) return Failure<T>(response.StatusCode);
            var data = JsonSerializer.Deserialize<TResponse>(await response.Content.ReadAsByteArrayAsync(cancellationToken),
                JsonSerializerOptions.Web) ?? throw new JsonException();
            return await convert(data, response.Headers);
        }, cancellationToken);
    }

    private Task<OperationResult<string>> PostAsync(Uri uri, HttpContent content, Uri? referer, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
        request.Headers.Referrer = referer;
        return SendAsync(request, response =>
        {
            // ComputedFolder.doBuild returns to the referring project after scheduling a scan.
            var returned = referer != null && response.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther &&
                response.Headers.Location is { } location && new Uri(uri, location) == referer;
            var success = returned || response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType != "text/html";
            return Task.FromResult(success ? OperationResult<string>.Ok("Accepted") : Failure<string>(response.StatusCode));
        }, cancellationToken);
    }

    private async Task<OperationResult<T>> SendAsync<T>(HttpRequestMessage request,
        Func<HttpResponseMessage, Task<OperationResult<T>>> read, CancellationToken cancellationToken)
    {
        using var message = request;
        try
        {
            message.Headers.Authorization = authorization;
            using var response = await http.SendAsync(message, cancellationToken);
            return await read(response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return OperationResult<T>.Fail("Jenkins did not respond in time. Check the server URL and network.");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return OperationResult<T>.Fail("Could not establish a secure connection. Check the Jenkins TLS certificate.");
        }
        catch (HttpRequestException)
        {
            return OperationResult<T>.Fail("Could not reach the Jenkins API. Check the URL and connectivity from SvnHub.");
        }
        catch (JsonException)
        {
            return OperationResult<T>.Fail("Unexpected Jenkins API response. Check the base URL and any sign-in proxy.");
        }
    }

    private static OperationResult<T> Failure<T>(HttpStatusCode status) =>
        OperationResult<T>.Fail(status switch
        {
            HttpStatusCode.Unauthorized => "Authentication failed. Check the Jenkins username and API token.",
            HttpStatusCode.Forbidden => "Jenkins denied access. Check Overall/Read and the account's permissions on this folder or project.",
            HttpStatusCode.NotFound => "Jenkins API or item not found. Check the base URL, folder and item permissions.",
            HttpStatusCode.BadRequest => "Jenkins rejected the request. Check the project name and installed plugins.",
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest =>
                "The server redirected the request. Enter the final Jenkins base URL.",
            _ => $"Jenkins API returned HTTP {(int)status}."
        });

    private sealed record Identity(string? Name, bool Authenticated, bool? Anonymous);
    private sealed record Root(string? Mode);
    private sealed record PluginList(Plugin[]? Plugins);
    private sealed record Plugin(string ShortName, bool Active);
    private sealed record CredentialList(CredentialOption[]? Values);
    private sealed record CredentialOption(string Value, string? Name);
    private sealed record Item([property: JsonPropertyName("_class")] string? Class, string Name, Item[]? Jobs,
        string? DisplayName, JsonElement LastBuild, BranchSource[]? Sources, bool Buildable, Scm? Scm);
    private sealed record BranchSource(Scm? Source);
    private sealed record Scm([property: JsonPropertyName("_class")] string? Class, Location[]? Locations);
    private sealed record Location(string? Remote);
    private sealed record Build(int Number, string? Result, bool Building, long? Timestamp,
        JsonElement[]? Artifacts, ChangeSet? ChangeSet, ChangeSet[]? ChangeSets);
    private sealed record ChangeSet(CiRevision[]? Revisions);
}
