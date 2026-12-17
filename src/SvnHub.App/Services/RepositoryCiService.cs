using SvnHub.App.Storage;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.App.Services;

public sealed record CiServer(Guid Id, string BaseUrl);
public sealed record RepositoryCi(string Name, string? CheckoutUrl, IReadOnlyList<CiProject> Projects, IReadOnlyList<CiServer> Servers);

public sealed partial class RepositoryCiService(IPortalStore store, SettingsService settings, JenkinsService jenkins)
{
    private const string Unavailable = "Repository, project or Jenkins connection unavailable.";
    private static readonly object LinkGate = new();

    private static Repository? Find(PortalState state, Guid actor, string repoName)
    {
        var repo = state.Repositories.FirstOrDefault(r => r.IsAvailable && r.Name.Equals(repoName, StringComparison.OrdinalIgnoreCase));
        return repo != null && RepositoryManagementEvaluator.CanManageRepositoryCi(state, actor, repo.Id) ? repo : null;
    }

    private string? CheckoutUrl(PortalState state, Repository repo)
    {
        var url = SvnCheckoutUrl.Build(settings.GetEffectiveSvnBaseUrl(state), repo.Name, "/");
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? url : null;
    }

    public RepositoryCi? Get(Guid actor, string repoName)
    {
        var state = store.Read();
        var repo = Find(state, actor, repoName);
        return repo == null ? null : new(repo.Name, CheckoutUrl(state, repo), repo.CiProjects,
            state.Settings.JenkinsServers.Select(s => new CiServer(s.Id, s.BaseUrl)).ToArray());
    }

    private static bool Linked(Repository repo, Guid serverId, string name) =>
        repo.CiProjects.Any(p => p.ServerId == serverId && p.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));

    private Task<OperationResult<T>> WithServer<T>(Guid actor, string repoName, Guid serverId,
        Func<Repository, JenkinsServer, IJenkinsApi, Task<OperationResult<T>>> action, string? linkedName = null)
    {
        var state = store.Read();
        var repo = Find(state, actor, repoName);
        var server = state.Settings.JenkinsServers.FirstOrDefault(s => s.Id == serverId);
        if (repo == null || server == null || linkedName != null && !Linked(repo, serverId, linkedName))
            return Task.FromResult(OperationResult<T>.Fail(Unavailable));
        return jenkins.UseAsync(server, api => action(repo, server, api));
    }

    private SvnRepositoryUrls Urls(Repository repo) => new(settings.GetEffectiveSvnBaseUrls(), repo.Name);

    public Task<OperationResult<JenkinsFolder>> BrowseAsync(Guid actor, string repoName, Guid serverId,
        string folder, CancellationToken ct, JenkinsFolderMode mode = JenkinsFolderMode.Link) =>
        !JenkinsPath.IsFolder(folder) ? Task.FromResult(OperationResult<JenkinsFolder>.Fail("Invalid folder.")) :
            WithServer(actor, repoName, serverId, (repo, _, api) => api.GetFolderAsync(folder, mode, Urls(repo), ct));

    public Task<OperationResult<JenkinsCredential[]>> SvnCredentialsAsync(Guid actor, string repoName, Guid serverId,
        string context, CancellationToken ct) =>
        WithServer(actor, repoName, serverId, (repo, _, api) =>
            JenkinsPath.IsFolder(context) && CheckoutUrl(store.Read(), repo) is { } url
                ? api.GetSvnCredentialsAsync(context, url, ct)
                : Task.FromResult(OperationResult<JenkinsCredential[]>.Fail(Unavailable)));

    public Task<OperationResult<JenkinsTemplate>> TemplateAsync(Guid actor, string repoName, Guid serverId, string name, CancellationToken ct,
        bool configureExisting = false) =>
        !JenkinsPath.IsProject(name) ? Task.FromResult(OperationResult<JenkinsTemplate>.Fail("Invalid project.")) :
            WithServer(actor, repoName, serverId, (_, _, api) => api.GetTemplateAsync(name, ct, configureExisting));

    public Task<OperationResult<string>> LinkAsync(Guid actor, string repoName, Guid serverId, string name, CancellationToken ct) =>
        WithServer(actor, repoName, serverId, async (repo, server, api) =>
        {
            if (!JenkinsPath.IsProject(name)) return OperationResult<string>.Fail("Choose a valid project.");
            if (Linked(repo, serverId, name)) return OperationResult<string>.Fail("Project already linked.");
            var result = await api.GetBuildsAsync(name, Urls(repo), ct);
            if (!result.Success) return OperationResult<string>.Fail(result.Error!);
            return Save(actor, repo.Id, new(serverId, name), "jenkins.link", server)
                ? OperationResult<string>.Ok("Project linked. Jenkins was left unchanged.")
                : OperationResult<string>.Fail(Unavailable);
        });

    public Task<OperationResult<string>> CreateAsync(Guid actor, string repoName, Guid serverId,
        JenkinsPipeline pipeline, CancellationToken ct) =>
        WithServer(actor, repoName, serverId, async (repo, server, api) =>
        {
            var setup = pipeline.ConfigureExisting;
            if (setup && (pipeline.Template != null || string.IsNullOrEmpty(pipeline.Fingerprint)))
                return OperationResult<string>.Fail("Check the empty Jenkins project before adding an SVN source.");
            if (!JenkinsPath.IsName(pipeline.Name) || !JenkinsPath.IsProject(pipeline.FullName) ||
                pipeline.Template != null && !JenkinsPath.IsProject(pipeline.Template))
                return OperationResult<string>.Fail("Enter a valid Jenkins project name and folder.");
            if (pipeline.CredentialsId is { } id && (id.Length > 256 || id.Any(char.IsControl)))
                return OperationResult<string>.Fail("Enter a valid SVN credential ID.");
            if (pipeline.Template == null && (string.IsNullOrWhiteSpace(pipeline.Includes) ||
                pipeline.Includes.Any(char.IsControl) || pipeline.Includes.All(c => c == ',' || char.IsWhiteSpace(c))))
                return OperationResult<string>.Fail("Enter at least one branch pattern.");
            if (Linked(repo, serverId, pipeline.FullName)) return OperationResult<string>.Fail("Project already linked.");
            if (string.IsNullOrEmpty(pipeline.RepositoryUrl) || pipeline.RepositoryUrl != CheckoutUrl(store.Read(), repo))
                return OperationResult<string>.Fail("Review the SVN checkout URL before continuing.");

            var folder = await api.GetFolderAsync(pipeline.Folder, setup ? JenkinsFolderMode.Setup : JenkinsFolderMode.Destination, Urls(repo), ct);
            if (folder.Value == null) return OperationResult<string>.Fail(folder.Error!);
            if (folder.Value.MissingPlugins is { Length: > 0 } missing)
                return OperationResult<string>.Fail("Install or enable these Jenkins plugins first: " + string.Join(", ", missing));
            if (setup && !folder.Value.EmptyPipelines.Contains(pipeline.Name, StringComparer.Ordinal))
                return OperationResult<string>.Fail("Choose an empty Multibranch Pipeline with no branch sources.");
            if (!setup && folder.Value.Projects.Concat(folder.Value.Folders).Contains(pipeline.Name, StringComparer.OrdinalIgnoreCase))
                return OperationResult<string>.Fail("An item with this name already exists in the selected folder.");

            var current = store.Read();
            if (Find(current, actor, repoName)?.Id != repo.Id || !current.Settings.JenkinsServers.Contains(server) ||
                CheckoutUrl(current, repo) != pipeline.RepositoryUrl) return OperationResult<string>.Fail(Unavailable);
            var created = await api.CreateAsync(pipeline, ct);
            if (created.Value == null) return OperationResult<string>.Fail(created.Error!);
            var project = new CiProject(serverId, pipeline.FullName, pipeline.RepositoryUrl);
            if (setup)
            {
                var check = await api.GetBuildsAsync(project.FullName, Urls(repo), CancellationToken.None);
                if (check.Value?.IsMultibranch != true)
                    return OperationResult<string>.Fail("Could not verify the new SVN source. Check the project in Jenkins before retrying. " + check.Error);
            }
            var message = setup ? "SVN source added." : "Project created.";
            if (!Save(actor, repo.Id, project, setup ? "jenkins.configure" : "jenkins.create", server))
                return OperationResult<string>.Fail(message + " Check the link in SvnHub before retrying.");
            if (created.Value.Disabled) return OperationResult<string>.Ok(message + " The project is linked and remains disabled in Jenkins.");
            var scan = await api.ScanAsync(project.FullName, CancellationToken.None);
            return scan.Success ? OperationResult<string>.Ok(message + " Jenkins accepted the first scan.")
                : OperationResult<string>.Fail(message + " Project linked. Could not confirm the first scan. " + scan.Error);
        });

    public Task<OperationResult<CiBuilds>> BuildsAsync(Guid actor, string repoName, Guid serverId, string name, CancellationToken ct,
        bool statusOnly = false) =>
        WithServer(actor, repoName, serverId, async (repo, _, api) =>
        {
            var urls = Urls(repo);
            var result = await api.GetBuildsAsync(name, urls, ct, statusOnly);
            if (statusOnly || result.Value is not { } data) return result;

            // A checkout can include externals from unrelated repositories with their own revision numbers.
            var builds = data.Builds.Select(build => build with
            {
                Revisions = build.Revisions.Where(r => urls.Contains(r.Module)).DistinctBy(r => r.Revision).ToArray()
            });
            return OperationResult<CiBuilds>.Ok(data with { Builds = builds.ToArray() });
        }, name);

    public Task<OperationResult<string>> ScanAsync(Guid actor, string repoName, Guid serverId, string name, CancellationToken ct) =>
        WithServer(actor, repoName, serverId, async (repo, server, api) =>
        {
            // Never send /build to a regular job, even if someone replaced a linked multibranch project.
            var builds = await api.GetBuildsAsync(name, Urls(repo), ct);
            if (builds.Value?.CanScan != true)
                return OperationResult<string>.Fail(builds.Error ?? "Only active Multibranch Pipelines support scanning.");
            var state = store.Read();
            var current = Find(state, actor, repoName);
            if (current == null || current.Id != repo.Id || !Linked(current, serverId, name) || !state.Settings.JenkinsServers.Contains(server))
                return OperationResult<string>.Fail(Unavailable);
            var result = await api.ScanAsync(name, ct);
            return result.Success ? OperationResult<string>.Ok("Jenkins accepted the scan.") : result;
        }, name);

    public OperationResult Unlink(Guid actor, string repoName, Guid serverId, string name)
    {
        var repo = Find(store.Read(), actor, repoName);
        return repo != null && Save(actor, repo.Id, new(serverId, name), "jenkins.unlink")
            ? OperationResult.Ok() : OperationResult.Fail(Unavailable);
    }

    private bool Save(Guid actor, Guid repoId, CiProject project, string action, JenkinsServer? server = null)
    {
        // Re-read after HTTP calls and serialize only local link changes, never Jenkins requests.
        lock (LinkGate)
        {
            var state = store.Read();
            var repo = state.Repositories.FirstOrDefault(r => r.Id == repoId && r.IsAvailable);
            var remove = action == "jenkins.unlink";
            if (repo == null || !RepositoryManagementEvaluator.CanManageRepositoryCi(state, actor, repoId) ||
                Linked(repo, project.ServerId, project.FullName) != remove ||
                !remove && (server == null || !state.Settings.JenkinsServers.Contains(server))) return false;

            var links = repo.CiProjects.ToList();
            if (remove)
                links.RemoveAll(p => p.ServerId == project.ServerId && p.FullName.Equals(project.FullName, StringComparison.OrdinalIgnoreCase));
            else
                links.Add(project);
            store.Write(state with
            {
                Repositories = state.Repositories.Select(r => r.Id == repo.Id ? r with { CiProjects = links } : r).ToList(),
                AuditEvents = [..state.AuditEvents, new(Guid.NewGuid(), DateTimeOffset.UtcNow, actor, action, repo.Name, true,
                    $"{project.ServerId:D}/{project.FullName}")]
            });
            return true;
        }
    }
}
