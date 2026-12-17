using System.Net;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.App.Support;
using SvnHub.Domain;
using SvnHub.Infrastructure.Storage;
using SvnHub.Infrastructure.System;
using SvnHub.Web.Support;

namespace SvnHub.Mcp.Tests;

public sealed class RepositoryCiTests : IDisposable
{
    private const string Base = "https://ci.example.test/context/";
    private const string Repo = "Example";
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ci-tests-");
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();
    private readonly Guid server;
    private readonly SvnHubOptions options;
    private readonly JenkinsPipeline pipeline = new("Team A/Boards", Repo, "https://svn.example.test/svn/Example", "svn<&>");
    private readonly Handler handler = new();
    private readonly HttpClient http;
    private readonly MultiFilePortalStore store;
    private readonly RepositoryCiService ci;
    private readonly JenkinsService connections;
    private string LocalPath => Path.Combine(directory.FullName, Repo);

    public RepositoryCiTests()
    {
        options = new SvnHubOptions { DataDirectory = directory.FullName, SvnBaseUrl = "https://svn.example.test/svn/" };
        store = new(options);
        var state = store.Read();
        state.Users.Add(new(owner, "owner", "", null, true, PortalUserRoles.Owner, DateTimeOffset.UtcNow));
        state.Users.Add(new(other, "admin", "", null, true, PortalUserRoles.AdminSystem, DateTimeOffset.UtcNow));
        state.Repositories.Add(new(Guid.NewGuid(), Repo, LocalPath, DateTimeOffset.UtcNow, false));
        store.Write(state);
        http = new(handler);
        connections = new(store, new JenkinsTokenProtector(new EphemeralDataProtectionProvider()), new JenkinsClient(http));
        server = connections.Save(owner, null, Base, "svc", "test-token").Value;
        ci = new(store, new SettingsService(store, options, null!), connections);
    }

    [Theory]
    [InlineData(PortalUserRoles.RepoRead)]
    [InlineData(PortalUserRoles.RepoWrite)]
    [InlineData(PortalUserRoles.RepoRead | PortalUserRoles.RepoCi)]
    [InlineData(PortalUserRoles.RepoWrite | PortalUserRoles.RepoAdmin)]
    public async Task ReadersCanOnlyViewLinkedBuildsAndArtifacts(PortalUserRoles roles)
    {
        var state = store.Read();
        state.Users[1] = state.Users[1] with { Roles = roles };
        store.Write(state);
        var access = new AccessService(store);
        var principal = SvnHubClaims.CreatePrincipal(state.Users[1], "test");
        var navigation = access.GetRepositoryNavigation(principal, Repo);
        Assert.True(navigation.CanViewCi);
        Assert.False(navigation.HasCiProjects);
        Assert.Empty(ci.Get(other, Repo)!.Servers);

        var unrelated = connections.Save(owner, null, "https://other.example.test/", "svc", "token").Value;
        Assert.True((await ci.CreateAsync(owner, Repo, server, pipeline, default)).Success);
        handler.Requests.Clear();
        var repo = ci.Get(other, Repo)!;
        Assert.False(repo.CanManage);
        Assert.Equal(roles.HasFlag(PortalUserRoles.RepoAdmin), repo.CanOpenSettings);
        Assert.Equal(new CiServer(server, Base), Assert.Single(repo.Servers));
        Assert.True(access.GetRepositoryNavigation(principal, Repo).HasCiProjects);
        var status = await ci.BuildsAsync(other, Repo, server, pipeline.FullName, default, statusOnly: true);
        Assert.Equal(CiStatus.Success, Assert.Single(status.Value!.Builds).Status);
        var builds = await ci.BuildsAsync(other, Repo, server, pipeline.FullName, default);
        Assert.NotNull(Assert.Single(builds.Value!.Builds).Artifacts);
        Assert.All(handler.Requests, request => Assert.StartsWith("GET ", request));

        handler.Requests.Clear();
        Assert.False((await ci.BuildsAsync(other, Repo, unrelated, pipeline.FullName, default)).Success);
        Assert.False((await ci.BuildsAsync(other, Repo, server, "Other", default, statusOnly: true)).Success);
        Assert.False((await ci.BrowseAsync(other, Repo, server, "", default)).Success);
        Assert.False((await ci.TemplateAsync(other, Repo, server, "Job", default)).Success);
        Assert.False((await ci.SvnCredentialsAsync(other, Repo, server, "", default)).Success);
        Assert.False((await ci.LinkAsync(other, Repo, server, "Other", default)).Success);
        Assert.False((await ci.CreateAsync(other, Repo, server, pipeline with { Name = "Other" }, default)).Success);
        Assert.False((await ci.ScanAsync(other, Repo, server, pipeline.FullName, default)).Success);
        Assert.False(ci.Unlink(other, Repo, server, pipeline.FullName).Success);
        Assert.Single(ci.Get(owner, Repo)!.Projects);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CiRequiresRootReadAndRechecksGroupGrantsForEachRequest()
    {
        Assert.True((await ci.CreateAsync(owner, Repo, server, pipeline, default)).Success);
        handler.Requests.Clear();
        var state = store.Read();
        var repoId = state.Repositories[0].Id;
        var group = Guid.NewGuid();
        state.GroupMembers.Add(new(group, other));
        state.PermissionRules.Add(new(Guid.NewGuid(), repoId, "/", SubjectType.Group, group, AccessLevel.Read, DateTimeOffset.UtcNow));
        store.Write(state);
        var access = new AccessService(store);
        var principal = SvnHubClaims.CreatePrincipal(state.Users[1], "test");
        Assert.True(access.GetRepositoryNavigation(principal, Repo).HasCiProjects);
        Assert.False(ci.Get(other, Repo)!.CanManage);

        state.PermissionRules[0] = state.PermissionRules[0] with { Path = "/trunk" };
        store.Write(state);
        Assert.Equal(AccessLevel.Read, access.GetAccess(other, repoId, "/trunk"));
        var navigation = access.GetRepositoryNavigation(principal, Repo);
        Assert.False(navigation.CanViewCi);
        Assert.False(navigation.HasCiProjects);
        Assert.Null(ci.Get(other, Repo));
        Assert.False((await ci.BuildsAsync(other, Repo, server, pipeline.FullName, default)).Success);
        Assert.False((await ci.BuildsAsync(other, Repo, server, pipeline.FullName, default, statusOnly: true)).Success);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CiGrantWorksOnlyOnAdministeredRepositoriesAndDoesNotGrantConnectionManagement()
    {
        var state = store.Read();
        state.Users[1] = state.Users[1] with { Roles = PortalUserRoles.RepoCi };
        state.Repositories.Add(new(Guid.NewGuid(), "Other", LocalPath + "-other", DateTimeOffset.UtcNow, false));
        state.RepositoryManagementGrants.Add(new(Guid.NewGuid(), state.Repositories[0].Id, SubjectType.User,
            other, RepositoryManagementRole.Admin, DateTimeOffset.UtcNow));
        store.Write(state);

        Assert.Null(ci.Get(other, "Other"));
        Assert.False((await ci.BrowseAsync(other, "Other", server, "", default)).Success);
        Assert.False((await ci.TemplateAsync(other, "Other", server, "Job", default)).Success);
        Assert.False((await ci.SvnCredentialsAsync(other, "Other", server, "", default)).Success);
        Assert.False((await ci.LinkAsync(other, "Other", server, "Job", default)).Success);
        Assert.False((await ci.CreateAsync(other, "Other", server, pipeline, default)).Success);
        Assert.Empty(connections.List(other));
        Assert.False(connections.Save(other, server, Base, "svc", "new-token").Success);
        Assert.False((await connections.TestAsync(other, server, Base, "svc", null, default)).Success);
        Assert.False(connections.Remove(other, server).Success);
        Assert.Empty(handler.Requests);

        var managed = ci.Get(other, Repo)!;
        Assert.True(managed.CanManage);
        Assert.True(managed.CanOpenSettings);
        Assert.Equal(new CiServer(server, Base), Assert.Single(managed.Servers));
        Assert.True((await ci.CreateAsync(other, Repo, server, pipeline, default)).Success);
        Assert.True((await ci.BuildsAsync(other, Repo, server, pipeline.FullName, default)).Success);
        Assert.True((await ci.ScanAsync(other, Repo, server, pipeline.FullName, default)).Success);
        Assert.True(ci.Unlink(other, Repo, server, pipeline.FullName).Success);
        Assert.True((await ci.LinkAsync(other, Repo, server, pipeline.FullName, default)).Success);

        handler.Requests.Clear();
        state = store.Read();
        state.RepositoryManagementGrants.Clear();
        store.Write(state);
        Assert.Null(ci.Get(other, Repo));
        Assert.False((await ci.BuildsAsync(other, Repo, server, pipeline.FullName, default)).Success);
        Assert.False((await ci.ScanAsync(other, Repo, server, pipeline.FullName, default)).Success);
        Assert.False(ci.Unlink(other, Repo, server, pipeline.FullName).Success);
        Assert.Empty(handler.Requests);
        Assert.Single(ci.Get(owner, Repo)!.Projects);
    }

    [Fact]
    public void CiRespectsInheritedAdminSettingsAndNestedGroups()
    {
        var state = store.Read();
        state.Users[1] = state.Users[1] with { Roles = PortalUserRoles.RepoAdmin | PortalUserRoles.RepoHooks };
        store.Write(state);
        Assert.Null(ci.Get(other, Repo));
        state.Users[1] = state.Users[1] with { Roles = PortalUserRoles.RepoAdmin | PortalUserRoles.RepoCi };
        store.Write(state);
        Assert.NotNull(ci.Get(other, Repo));
        state.Repositories[0] = state.Repositories[0] with { IncludeInheritedManagementGrants = false };
        store.Write(state);
        Assert.Null(ci.Get(other, Repo));
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        state.GroupGroupMembers.Add(new(parent, child));
        state.GroupMembers.Add(new(child, other));
        state.RepositoryManagementGrants.Add(new(Guid.NewGuid(), state.Repositories[0].Id, SubjectType.Group,
            parent, RepositoryManagementRole.Admin, DateTimeOffset.UtcNow));
        store.Write(state);
        Assert.NotNull(ci.Get(other, Repo));
        Assert.False(RepositoryManagementEvaluator.CanManageRepositoryHooks(state, other, state.Repositories[0].Id));
        state.Users[1] = state.Users[1] with { IsActive = false };
        store.Write(state);
        Assert.Null(ci.Get(other, Repo));
    }

    [Fact]
    public async Task OnlyOwnersCanGrantAndRevokeCi()
    {
        var state = store.Read();
        state.Users[1] = state.Users[1] with { Roles = PortalUserRoles.AdminUsers | PortalUserRoles.RepoCi };
        var target = Guid.NewGuid();
        state.Users.Add(new(target, "target", "", null, true, PortalUserRoles.None, DateTimeOffset.UtcNow));
        store.Write(state);
        options.ApacheReloadProgram = "";
        var users = new UserService(store, null!, new AuthFilesWriter(null!, options));
        Assert.False((await users.ChangeRolesAsync(other, target, PortalUserRoles.RepoCi)).Success);
        Assert.False((await users.CreateUserAsync(other, "newuser", "test-password", PortalUserRoles.RepoCi)).Success);
        Assert.Equal(PortalUserRoles.None, store.Read().Users.Single(u => u.Id == target).Roles);
        var granted = await users.ChangeRolesAsync(owner, target, PortalUserRoles.RepoCi);
        Assert.True(granted.Success, granted.Error);
        Assert.True(SvnHubClaims.CreatePrincipal(granted.Value!, "test").IsInRole(PortalUserRoleExtensions.RepoCiClaim));
        Assert.False((await users.ChangeRolesAsync(other, target, PortalUserRoles.None)).Success);
        var revoked = await users.ChangeRolesAsync(owner, target, PortalUserRoles.None);
        Assert.True(revoked.Success, revoked.Error);
        Assert.False(SvnHubClaims.CreatePrincipal(revoked.Value!, "test").IsInRole(PortalUserRoleExtensions.RepoCiClaim));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("Team A/Boards", "job/Team%20A/job/Boards/")]
    [InlineData("Team A/Boards/Empty", "job/Team%20A/job/Boards/job/Empty/")]
    public async Task ListsSubversionChoicesInTheRequestedContext(string context, string path)
    {
        handler.CredentialResponse = """
            {"values":[{"name":"- none -","value":""},
                       {"name":"SVN checkout","value":"svn<&>"},
                       {"name":"Duplicate","value":"svn<&>"},
                       {"name":"","value":"other"}]}
            """;
        var result = await ci.SvnCredentialsAsync(owner, Repo, server, context, default);
        Assert.True(result.Success, result.Error);
        Assert.Equal(new[] { new JenkinsCredential("svn<&>", "SVN checkout"), new JenkinsCredential("other", "other") }, result.Value);
        Assert.Equal("GET " + Base + path + "descriptorByName/jenkins.scm.impl.subversion.SubversionSCMSource/" +
            "fillCredentialsIdItems?remoteBase=" + Uri.EscapeDataString(pipeline.RepositoryUrl), Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task CredentialChoicesRequireCiAccessAndValidRepositoryServerAndContext()
    {
        Assert.False((await ci.SvnCredentialsAsync(other, Repo, server, "", default)).Success);
        Assert.False((await ci.SvnCredentialsAsync(owner, "unknown", server, "", default)).Success);
        Assert.False((await ci.SvnCredentialsAsync(owner, Repo, Guid.NewGuid(), "", default)).Success);
        Assert.False((await ci.SvnCredentialsAsync(owner, Repo, server, "../other", default)).Success);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EmptyPickerAndUnavailablePickerAllowManualSetup()
    {
        handler.CredentialResponse = """{"values":[{"name":"- none -","value":""}]}""";
        Assert.Empty((await ci.SvnCredentialsAsync(owner, Repo, server, pipeline.Folder, default)).Value!);
        foreach (var response in new[] { """{"values":[]}""", "<html>login</html>", null })
        {
            handler.CredentialResponse = response;
            Assert.False((await ci.SvnCredentialsAsync(owner, Repo, server, pipeline.Folder, default)).Success);
        }
        Assert.True((await ci.CreateAsync(owner, Repo, server, pipeline, default)).Success);
        Assert.Equal(pipeline.CredentialsId, XElement.Parse(handler.Xml!).Descendants("credentialsId").Single().Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("main,dev/*,tags/rc-*")]
    public async Task CreatesOnlyInChosenFolderAndLinksArtifacts(string? includes)
    {
        var root = await ci.BrowseAsync(owner, Repo, server, "", default);
        Assert.Equal("Team A", Assert.Single(root.Value!.Folders));
        var input = includes == null ? pipeline : pipeline with { Includes = includes };
        var result = await ci.CreateAsync(owner, Repo, server, input, default);
        Assert.True(result.Success, result.Error);
        const string parent = Base + "job/Team%20A/job/Boards/";
        const string project = parent + "job/Example/";
        Assert.Contains("POST " + parent + "createItem?name=Example", handler.Requests);
        Assert.Contains("POST " + project + "build", handler.Requests);
        var xml = XElement.Parse(handler.Xml!);
        var source = xml.Descendants("source").Single();
        Assert.Equal("jenkins.scm.impl.subversion.SubversionSCMSource", source.Attribute("class")!.Value);
        Assert.Equal(pipeline.RepositoryUrl, source.Element("remoteBase")!.Value);
        Assert.Equal(pipeline.CredentialsId, source.Element("credentialsId")!.Value);
        Assert.Equal(includes ?? "trunk,branches/*,tags/*,sandbox/*", source.Element("includes")!.Value);
        Assert.Equal("Jenkinsfile", xml.Descendants("scriptPath").Single().Value);
        Assert.DoesNotContain("test-token", handler.Xml);
        Assert.Equal(pipeline.FullName, Assert.Single(ci.Get(owner, Repo)!.Projects).FullName);
        var builds = await ci.BuildsAsync(owner, Repo, server, pipeline.FullName, default);
        var branch = Assert.Single(builds.Value!.Builds);
        Assert.Equal("branches/test", branch.Name);
        Assert.Equal(CiStatus.Success, branch.Status);
        const string artifactRoot = project + "job/branches%252Ftest/5/artifact/";
        Assert.Equal(artifactRoot, branch.Artifacts!.RootUrl.AbsoluteUri);
        Assert.Equal(artifactRoot + "*zip*/archive.zip", branch.Artifacts.ZipUrl.AbsoluteUri);
        var query = Uri.UnescapeDataString(handler.Requests.Single(r => r.Contains("lastBuild")));
        Assert.Contains("artifacts{0,1}", query);
        Assert.Contains("timestamp", query);
        Assert.DoesNotContain("relativePath", query);
        Assert.False(connections.Remove(owner, server).Success);
        Assert.False(connections.Save(owner, server, "https://other.example.test", "svc", "new-token").Success);
        Assert.False(ci.Unlink(other, Repo, server, pipeline.FullName).Success);
        Assert.False((await ci.ScanAsync(other, Repo, server, pipeline.FullName, default)).Success);
        Assert.False((await ci.BuildsAsync(other, Repo, server, pipeline.FullName, default)).Success);
        Assert.True(ci.Unlink(owner, Repo, server, pipeline.FullName).Success);
        Assert.True(connections.Remove(owner, server).Success);
        Assert.Empty(ci.Get(owner, Repo)!.Projects);
        Assert.Equal(2, handler.Requests.Count(s => s.StartsWith("POST ")));
    }

    [Fact]
    public async Task BlocksKnownMissingPluginButDoesNotRequirePluginAdministration()
    {
        handler.SubversionDisabled = true;
        var rejected = await ci.CreateAsync(owner, Repo, server, pipeline, default);
        Assert.Contains("subversion", rejected.Error);
        Assert.Null(handler.Xml);
        handler.PluginListForbidden = true;
        Assert.True((await ci.CreateAsync(owner, Repo, server, pipeline, default)).Success);
    }

    [Fact]
    public async Task FailedScanKeepsTheLinkAndCanBeRetriedWithoutRecreating()
    {
        handler.ScanStatus = HttpStatusCode.Forbidden;
        var result = await ci.CreateAsync(owner, Repo, server, pipeline, default);
        Assert.False(result.Success);
        Assert.Contains("linked", result.Error);
        Assert.Equal(pipeline.FullName, Assert.Single(store.Read().Repositories.Single().CiProjects).FullName);
        Assert.False((await ci.CreateAsync(owner, Repo, server, pipeline, default)).Success);
        handler.ScanStatus = HttpStatusCode.Found;
        Assert.True((await ci.ScanAsync(owner, Repo, server, pipeline.FullName, default)).Success);
        Assert.Single(handler.Requests, r => r.Contains("createItem"));
    }

    [Fact]
    public async Task ValidatesActorAndDestinationBeforeSendingRequests()
    {
        Assert.Null(ci.Get(other, Repo));
        Assert.False((await ci.BrowseAsync(other, Repo, server, "", default)).Success);
        Assert.False((await ci.CreateAsync(other, Repo, server, pipeline, default)).Success);
        Assert.False((await ci.LinkAsync(other, Repo, server, "One", default)).Success);
        Assert.False((await ci.TemplateAsync(other, Repo, server, "One", default)).Success);
        foreach (var invalid in new[]
        {
            pipeline with { Includes = " " }, pipeline with { Includes = ", ," }, pipeline with { Includes = "main\ntrunk" },
            pipeline with { Template = "../other" }, pipeline with { Folder = "../other" }, pipeline with { Name = "evil/job" },
            pipeline with { Folder = "a/%2F" }, pipeline with { RepositoryUrl = "https://other.example.test" }
        })
            Assert.False((await ci.CreateAsync(owner, Repo, server, invalid, default)).Success);
        Assert.Empty(handler.Requests);
        var duplicate = await ci.CreateAsync(owner, Repo, server, pipeline with { Name = "existing" }, default);
        Assert.Contains("already exists", duplicate.Error);
        Assert.Null(handler.Xml);
        Assert.Empty(ci.Get(owner, Repo)!.Projects);
    }


    [Fact]
    public void LegacyProjectSurvivesReloadAndIsWrittenOnlyOnce()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(directory.FullName, "repos.json")))!;
        var repo = json[0]!.AsObject();
        repo.Remove("ciProjects");
        repo["jenkinsProject"] = new System.Text.Json.Nodes.JsonObject
        {
            ["serverId"] = server.ToString(), ["fullName"] = "Team/Example", ["repositoryUrl"] = pipeline.RepositoryUrl
        };
        File.WriteAllText(Path.Combine(directory.FullName, "repos.json"), json.ToJsonString());
        var reloaded = new MultiFilePortalStore(options);
        Assert.Equal(new CiProject(server, "Team/Example", pipeline.RepositoryUrl),
            Assert.Single(reloaded.Read().Repositories.Single().CiProjects));
        reloaded.Write(reloaded.Read());
        Assert.DoesNotContain("\"jenkinsProject\"", File.ReadAllText(Path.Combine(directory.FullName, "repos.json")));
        Assert.Single(new MultiFilePortalStore(options).Read().Repositories.Single().CiProjects);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("""{"number":5,"artifacts":[]}""", false)]
    [InlineData("""{"number":5,"artifacts":[{}]}""", true)]
    public async Task OnlyBuildsWithArtifactsOfferTheWholeArchiveAndRoot(string lastBuild, bool hasArtifacts)
    {
        handler.JobResponse = $$"""
            {"_class":"hudson.model.FreeStyleProject","lastBuild":{{lastBuild}},
             "scm":{"_class":"hudson.scm.SubversionSCM","locations":[{"remote":"https://svn.example.test/svn/Example"}]}
            }
            """;
        Assert.True((await ci.LinkAsync(owner, Repo, server, "Team/Task", default)).Success);
        var result = await ci.BuildsAsync(owner, Repo, server, "Team/Task", default);
        var build = Assert.Single(result.Value!.Builds);
        if (!hasArtifacts)
        {
            Assert.Null(build.Artifacts);
            return;
        }
        Assert.Equal(Base + "job/Team/job/Task/5/artifact/*zip*/archive.zip", build.Artifacts!.ZipUrl.AbsoluteUri);
        Assert.Equal(Base + "job/Team/job/Task/5/artifact/", build.Artifacts.RootUrl.AbsoluteUri);
    }

    [Fact]
    public async Task LinksMatchingFreestyleJobsWithoutConfigAccessOrRemoteMutations()
    {
        var second = connections.Save(owner, null, Base + "other", "svc", "second-token").Value;
        handler.JobResponse = """
            {"_class":"hudson.model.FreeStyleProject","displayName":"Task","lastBuild":null,
             "scm":{"_class":"hudson.scm.SubversionSCM","locations":[{"remote":"https://svn.example.test/svn/Example/trunk"}]}}
            """;
        Assert.True((await ci.LinkAsync(owner, Repo, server, "Team/Task", default)).Success);
        Assert.False((await ci.LinkAsync(owner, Repo, server, "Team/Task", default)).Success);
        Assert.True((await ci.LinkAsync(owner, Repo, second, "Team/Task", default)).Success);
        Assert.True((await ci.LinkAsync(owner, Repo, server, "Team/Other", default)).Success);
        Assert.Null(Assert.Single((await ci.BuildsAsync(owner, Repo, server, "Team/Task", default)).Value!.Builds).Number);
        handler.JobResponse = """
            {"_class":"hudson.model.FreeStyleProject","displayName":"Task",
             "scm":{"_class":"hudson.scm.SubversionSCM","locations":[{"remote":"https://svn.example.test/svn/Example/trunk"}]},
             "lastBuild":{"number":23,"building":true,"changeSets":[{"revisions":[
              {"module":"https://svn.example.test/svn/Example/trunk","revision":102},
              {"module":"https://svn.example.test/svn/ExampleXXX","revision":103}]}]}}
            """;
        var builds = await ci.BuildsAsync(owner, Repo, second, "Team/Task", default);
        Assert.False(builds.Value!.CanScan);
        var build = Assert.Single(builds.Value.Builds);
        Assert.Equal(CiStatus.Running, build.Status);
        Assert.Equal(102, Assert.Single(build.Revisions).Revision);
        Assert.False((await ci.ScanAsync(owner, Repo, second, "Team/Task", default)).Success);
        handler.JobResponse = """{"_class":"com.cloudbees.hudson.plugins.folder.Folder","jobs":[]}""";
        Assert.False((await ci.LinkAsync(owner, Repo, server, "Team", default)).Success);
        Assert.False((await ci.BuildsAsync(owner, Repo, server, "unknown", default)).Success);
        Assert.True(ci.Unlink(owner, Repo, second, "Team/Task").Success);
        Assert.True(connections.Remove(owner, second).Success);
        Assert.False(connections.Remove(owner, server).Success);
        Assert.Equal(2, new MultiFilePortalStore(options).Read().Repositories.Single().CiProjects.Count);
        Assert.All(handler.Requests, r => { Assert.StartsWith("GET ", r); Assert.Contains("lastBuild", r); });
    }

    [Fact]
    public async Task LinkPickerIncludesOnlyThisRepositoryAndCopyCanUseOtherRepositories()
    {
        handler.FolderResponse = """
            {"jobs":[{"name":"Projects","_class":"com.cloudbees.hudson.plugins.folder.Folder"},
             {"name":"Other","sources":[{"source":{"_class":"jenkins.scm.impl.subversion.SubversionSCMSource"}}]},
             {"name":"Trunk","scm":{"_class":"hudson.scm.SubversionSCM","locations":[{"remote":"https://svn.example.test/svn/Example/trunk"}]}},
             {"name":"Git","scm":{"_class":"hudson.plugins.git.GitSCM"}},
             {"name":"NoSource","scm":{"_class":"hudson.scm.NullSCM"}},
             {"name":"Mixed","scm":{"_class":"hudson.scm.SubversionSCM","locations":[
              {"remote":"https://svn.example.test/svn/Example"},{"remote":"https://svn.example.test/svn/Another"}]}}]}
            """;
        handler.Template = ExampleConfig;
        var listing = (await ci.BrowseAsync(owner, Repo, server, "", default)).Value!;
        Assert.Equal("Trunk", Assert.Single(listing.Projects));
        Assert.Equal("Projects", Assert.Single(listing.Folders));
        Assert.False(listing.HasUnreadableProjects);
        Assert.Single(handler.Requests, r => r.EndsWith("/config.xml"));

        var templates = (await ci.BrowseAsync(owner, Repo, server, "", default, JenkinsFolderMode.Copy)).Value!;
        Assert.Equal("Other", Assert.Single(templates.Projects));
        handler.Template = null;
        var restricted = (await ci.BrowseAsync(owner, Repo, server, "", default)).Value!;
        Assert.True(restricted.HasUnreadableProjects);
        Assert.Equal("Trunk", Assert.Single(restricted.Projects));
    }

    [Fact]
    public async Task BulkLinkReadsEachFolderAndSvnConfigOnceAndRechecksOnlySelectedJobs()
    {
        var state = store.Read();
        for (var i = 0; i < 1000; i++)
            state.Repositories.Add(new(Guid.NewGuid(), $"Board{i}", LocalPath + i, DateTimeOffset.UtcNow, false));
        store.Write(state);
        options.SvnBaseUrlAliases.Add("https://alias.example/svn/");
        const string folder = "com.cloudbees.hudson.plugins.folder.Folder";
        handler.Read = uri =>
        {
            if (uri.AbsolutePath == "/context/api/json") return $$"""{"jobs":[{"_class":"{{folder}}","name":"Team"}]}""";
            if (uri.AbsolutePath == "/context/job/Team/api/json") return $$"""
                {"_class":"{{folder}}","jobs":[{"_class":"{{folder}}","name":"Boards"}]}
                """;
            if (uri.AbsolutePath.EndsWith("/Boards/api/json"))
                return System.Text.Json.JsonSerializer.Serialize(new
                {
                    _class = folder,
                    jobs = Enumerable.Range(0, 100).Select(i => new { name = $"Job{i}",
                        sources = new[] { new { source = new { _class = "jenkins.scm.impl.subversion.SubversionSCMSource" } } } })
                });
            Assert.EndsWith("/config.xml", uri.AbsolutePath);
            var index = uri.Segments[^2].TrimEnd('/')[3..];
            return ExampleConfig.Replace("https://old.example/Repo", $"https://alias.example/svn/Board{index}");
        };

        var preview = await ci.PreviewLinksAsync(owner, server, "", default);
        Assert.True(preview.Success, preview.Error);
        Assert.Equal(3, preview.Value!.FolderCount);
        Assert.Equal(100, preview.Value.Rows.Count);
        Assert.All(preview.Value.Rows, row =>
        {
            Assert.Equal(JenkinsLinkStatus.Ready, row.Status);
            Assert.Equal(row.Project.Replace("Team/Boards/Job", "Board"), row.RepositoryName);
        });
        Assert.Equal(103, handler.Requests.Count);
        Assert.All(handler.Requests, request => { Assert.StartsWith("GET ", request); Assert.DoesNotContain("lastBuild", request); });
        Assert.All(store.Read().Repositories, r => Assert.Empty(r.CiProjects));

        var selected = preview.Value.Rows.Take(40).ToDictionary(r => r.Project, r => r.RepositoryId!.Value);
        handler.Requests.Clear();
        var linked = await ci.LinkSelectedAsync(owner, server, selected, default);
        Assert.All(linked.Value!.Rows, r => Assert.Equal(JenkinsLinkStatus.Linked, r.Status));
        Assert.Equal(41, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.StartsWith("GET ", request));
        var saved = new MultiFilePortalStore(options).Read();
        Assert.Equal(40, saved.Repositories.Sum(r => r.CiProjects.Count));
        Assert.Equal(40, saved.AuditEvents.Count(e => e.Action == "jenkins.link"));
        var retry = await ci.LinkSelectedAsync(owner, server, selected, default);
        Assert.All(retry.Value!.Rows, r => Assert.Equal(JenkinsLinkStatus.AlreadyLinked, r.Status));
        Assert.Equal(40, store.Read().AuditEvents.Count(e => e.Action == "jenkins.link"));
    }

    [Fact]
    public async Task BulkLinkRequiresOwnerAndDoesNotGuessOrTrustThePreview()
    {
        var state = store.Read();
        state.Users[1] = state.Users[1] with { Roles = PortalUserRoles.RepoAdmin | PortalUserRoles.RepoCi };
        state.Repositories.Add(new(Guid.NewGuid(), "Other", LocalPath + "Other", DateTimeOffset.UtcNow, false));
        store.Write(state);
        var selected = new Dictionary<string, Guid> { ["Team/Example"] = state.Repositories[0].Id };
        Assert.NotNull(ci.Get(other, Repo));
        Assert.False((await ci.PreviewLinksAsync(other, server, "", default)).Success);
        Assert.False((await ci.LinkSelectedAsync(other, server, selected, default)).Success);
        Assert.False((await ci.PreviewLinksAsync(owner, server, "../other", default)).Success);
        Assert.Empty(handler.Requests);
        handler.FolderResponse = """
            {"_class":"com.cloudbees.hudson.plugins.folder.Folder","jobs":[
             {"name":"Example","scm":{"_class":"hudson.scm.SubversionSCM","locations":[{"remote":"https://svn.example.test/svn/Example/trunk"}]}},
             {"name":"Mixed","scm":{"_class":"hudson.scm.SubversionSCM","locations":[{"remote":"https://svn.example.test/svn/Example"},{"remote":"https://svn.example.test/svn/Other"}]}},
             {"name":"Prefix","scm":{"_class":"hudson.scm.SubversionSCM","locations":[{"remote":"https://svn.example.test/svn/Example2/trunk"}]}},
             {"name":"Git","scm":{"_class":"hudson.plugins.git.GitSCM"}},
             {"name":"Empty","sources":[]},
             {"name":"Restricted","_class":"org.jenkinsci.plugins.workflow.job.WorkflowJob"}]}
            """;
        var preview = await ci.PreviewLinksAsync(owner, server, "Team", default);
        var ready = Assert.Single(preview.Value!.Rows, row => row.Status == JenkinsLinkStatus.Ready);
        Assert.Equal("Team/Example", ready.Project);
        Assert.Equal("/trunk", ready.CheckoutPaths);
        Assert.Equal(4, preview.Value.Rows.Count(r => r.Status == JenkinsLinkStatus.Skipped));
        Assert.Equal("Team/Restricted", Assert.Single(preview.Value.Rows, r => r.Status == JenkinsLinkStatus.Unavailable).Project);
        handler.FolderResponse = handler.FolderResponse.Replace("/Example/trunk", "/Other/branches/dev");
        var changed = await ci.LinkSelectedAsync(owner, server, selected, default);
        Assert.Equal(JenkinsLinkStatus.Skipped, Assert.Single(changed.Value!.Rows).Status);
        Assert.All(store.Read().Repositories, r => Assert.Empty(r.CiProjects));
        Assert.All(handler.Requests, request => Assert.StartsWith("GET ", request));
    }

    [Fact]
    public async Task BackgroundStatusesShareSlotsAcrossRequestsAndLeaveInteractiveBuildsAvailable()
    {
        Assert.True((await ci.CreateAsync(owner, Repo, server, pipeline, default)).Success);
        var otherPage = new RepositoryCiService(store, new SettingsService(store, options, null!), connections);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Requests.Clear();
        handler.StatusGate = gate.Task;
        var active = Enumerable.Range(0, 4)
            .Select(_ => ci.BuildsAsync(owner, Repo, server, pipeline.FullName, default, statusOnly: true))
            .ToArray();
        try
        {
            Assert.Equal(4, handler.Requests.Count);
            using var cancellation = new CancellationTokenSource();
            var queued = otherPage.BuildsAsync(owner, Repo, server, pipeline.FullName, cancellation.Token, statusOnly: true);
            Assert.Equal(4, handler.Requests.Count);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            Assert.True((await otherPage.BuildsAsync(owner, Repo, server, pipeline.FullName, default)
                .WaitAsync(TimeSpan.FromSeconds(5))).Success);
        }
        finally
        {
            gate.SetResult();
        }
        Assert.All(await Task.WhenAll(active), result => Assert.True(result.Success));
        Assert.True((await otherPage.BuildsAsync(owner, Repo, server, pipeline.FullName, default, statusOnly: true)).Success);
    }

    [Fact]
    public async Task NavigationChecksTheActualSvnBranchWithoutRequestingArtifactsOrChanges()
    {
        handler.Template = ExampleConfig.Replace("https://old.example/Repo", pipeline.RepositoryUrl);
        handler.JobResponse = """
            {"sources":[{"source":{"_class":"jenkins.scm.impl.subversion.SubversionSCMSource"}}],"jobs":[
              {"name":"trunk","lastBuild":{"number":42,"result":"SUCCESS"}},
              {"name":"branches%2FDev","displayName":"custom name","lastBuild":{"number":21,"result":"FAILURE","timestamp":1797458880000}},
              {"name":"tags%2FDev","lastBuild":{"number":7,"building":true}},
              {"name":"branches%2Fempty","lastBuild":null}
            ]}
            """;
        Assert.True((await ci.LinkAsync(owner, Repo, server, "Job", default)).Success);
        handler.Requests.Clear();
        var result = await ci.BuildsAsync(owner, Repo, server, "Job", default, statusOnly: true);
        Assert.True(result.Success, result.Error);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("lastBuild[number,result,building,timestamp]", Uri.UnescapeDataString(handler.Requests[0]));
        Assert.DoesNotContain("changeSet", handler.Requests[0]);
        Assert.DoesNotContain("artifacts", handler.Requests[0]);
        Assert.EndsWith("/config.xml", handler.Requests[1]);

        CiProjectRow row = new(new(server, "Job"), null, result.Value, null);
        Assert.Equal("Success", RepositoryCiStatus.For("/trunk", [row]).State);
        var failed = RepositoryCiStatus.For("/branches/Dev", [row]);
        Assert.Equal("Failure", failed.State);
        Assert.Contains("Job #21", failed.Description);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 22, 8, 0, TimeSpan.Zero), failed.Lines.Last().ScheduledAt);
        Assert.All(RepositoryCiStatus.For("/trunk", [row]).Lines, line => Assert.Null(line.ScheduledAt));
        Assert.DoesNotContain("#42", failed.Description);
        Assert.Equal("Running", RepositoryCiStatus.For("/tags/Dev", [row]).State);
        Assert.Contains("No builds", RepositoryCiStatus.For("/branches/empty", [row]).Description);
        Assert.Contains("No matching job", RepositoryCiStatus.For("/branches/dev", [row]).Description);

        handler.Template = ExampleConfig;
        var changed = await ci.BuildsAsync(owner, Repo, server, "Job", default, statusOnly: true);
        Assert.False(changed.Success);
        Assert.Null(changed.Value);
    }

    [Fact]
    public async Task StatusUsesTheCheckoutPathOfFixedJobsAndTheBasePathOfMultibranchJobs()
    {
        handler.Template = ExampleConfig.Replace("https://old.example/Repo", pipeline.RepositoryUrl + "/branches");
        handler.JobResponse = """
            {"sources":[{"source":{"_class":"jenkins.scm.impl.subversion.SubversionSCMSource"}}],
             "jobs":[{"name":"feature one","lastBuild":{"number":7,"result":"FAILURE","timestamp":1797458880000}}]}
            """;
        Assert.True((await ci.LinkAsync(owner, Repo, server, "Multi", default)).Success);
        var multi = await ci.BuildsAsync(owner, Repo, server, "Multi", default, statusOnly: true);
        CiProjectRow failure = new(new(server, "Multi"), null, multi.Value, null);
        handler.JobResponse = """
            {"_class":"hudson.model.FreeStyleProject","displayName":"trunk",
             "scm":{"_class":"hudson.scm.SubversionSCM","locations":[
               {"remote":"https://svn.example.test/svn/Example/branches/feature%20one/lib"}]},
             "lastBuild":{"number":8,"result":"SUCCESS","timestamp":1797498754000}}
            """;
        Assert.True((await ci.LinkAsync(owner, Repo, server, "Fixed", default)).Success);
        var single = await ci.BuildsAsync(owner, Repo, server, "Fixed", default, statusOnly: true);
        CiProjectRow success = new(new(server, "Fixed"), null, single.Value, null);
        CiProjectRow offline = new(new(server, "Offline"), null, null, "Unavailable");
        const string branch = "/branches/feature one";
        Assert.Equal("Pending", RepositoryCiStatus.For("/trunk", [failure, success]).State);
        Assert.Equal("Success", RepositoryCiStatus.For(branch, [success]).State);
        Assert.Equal("Unknown", RepositoryCiStatus.For(branch, [success, offline]).State);
        var status = RepositoryCiStatus.For(branch, [success, offline, failure]);
        Assert.Equal("Failure", status.State);
        Assert.Contains("Multi #7", status.Description);
        Assert.Contains("Fixed #8", status.Description);
        Assert.Contains("Offline", status.Description);
        Assert.Equal(1797498754000L, status.Lines.Single(l => l.Text.Contains("Fixed")).ScheduledAt?.ToUnixTimeMilliseconds());
        Assert.Equal(1797458880000L, status.Lines.Single(l => l.Text.Contains("Multi")).ScheduledAt?.ToUnixTimeMilliseconds());
        Assert.Null(status.Lines.Single(l => l.Text.Contains("Offline")).ScheduledAt);
    }

    [Fact]
    public async Task RechecksSourceOnLinkBuildsAndScanWhenProjectChanges()
    {
        handler.Template = ExampleConfig;
        Assert.False((await ci.LinkAsync(owner, Repo, server, "Job", default)).Success);
        Assert.Empty(ci.Get(owner, Repo)!.Projects);
        handler.Template = ExampleConfig.Replace("https://old.example/Repo", pipeline.RepositoryUrl);
        Assert.True((await ci.LinkAsync(owner, Repo, server, "Job", default)).Success);
        handler.Template = ExampleConfig;
        Assert.Null((await ci.BuildsAsync(owner, Repo, server, "Job", default)).Value);
        Assert.False((await ci.ScanAsync(owner, Repo, server, "Job", default)).Success);
        Assert.DoesNotContain(handler.Requests, r => r.StartsWith("POST "));
        Assert.True(ci.Unlink(owner, Repo, server, "Job").Success);
    }

    [Fact]
    public async Task PipelineNeedsExplicitMatchingScmEvenWhenChangeLogOrScriptMentionsRepository()
    {
        handler.JobResponse = """
            {"_class":"org.jenkinsci.plugins.workflow.job.WorkflowJob","lastBuild":{"number":1,"changeSets":[
                {"revisions":[{"module":"https://svn.example.test/svn/Example","revision":3}]}]}}
            """;
        handler.Template = "<flow-definition><definition><script>https://svn.example.test/svn/Example</script></definition></flow-definition>";
        Assert.False((await ci.LinkAsync(owner, Repo, server, "Job", default)).Success);
        handler.Template = """
            <flow-definition><definition><scm class="hudson.scm.SubversionSCM"><locations>
            <hudson.scm.SubversionSCM_-ModuleLocation><remote>https://alias.example/svn/Example/branches/x</remote></hudson.scm.SubversionSCM_-ModuleLocation>
            </locations></scm></definition></flow-definition>
            """;
        Assert.False((await ci.LinkAsync(owner, Repo, server, "Job", default)).Success);
        options.SvnBaseUrlAliases.Add("https://alias.example/svn/");
        Assert.True((await ci.LinkAsync(owner, Repo, server, "Job", default)).Success);
    }

    [Theory]
    [InlineData("https://SVN.example.test:443/svn/Example/", true)]
    [InlineData("https://svn.example.test/svn/Example/tags/release", true)]
    [InlineData("https://svn.example.test/svn/Example2/trunk", false)]
    [InlineData("https://svn.example.test/svn/Example/../Another", false)]
    [InlineData("https://svn.example.test/svn/example", false)]
    [InlineData("https://other.example.test/svn/Example", false)]
    [InlineData("https://svn.example.test/svn/Example/%2f..%2fOther", false)]
    [InlineData("https://svn.example.test:4430/svn/Example", false)]
    public void MatchesOnlyCompleteRepositoryPathSegments(string url, bool match) =>
        Assert.Equal(match, new SvnRepositoryUrls([options.SvnBaseUrl], Repo).Contains(url));

    private const string EmptyFolder = """
        {"_class":"com.cloudbees.hudson.plugins.folder.Folder","jobs":[
          {"name":"Example","jobs":[],"sources":[]},
          {"name":"Old","jobs":[{"name":"trunk"}],"sources":[]},
          {"name":"NoSCM","scm":{"_class":"hudson.scm.NullSCM"}}]}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddsOnlyTheFirstSourceAfterPreviewAndChecksTheResult(bool disabled)
    {
        handler.FolderResponse = EmptyFolder;
        var folder = (await ci.BrowseAsync(owner, Repo, server, pipeline.Folder, default)).Value!;
        Assert.Empty(folder.Projects);
        Assert.Equal(Repo, Assert.Single(folder.EmptyPipelines));
        var empty = XElement.Parse(ExampleConfig.Split('\n', 2)[1]);
        var sources = empty.Element("sources")!;
        if (disabled) sources.Element("data")!.RemoveNodes();
        else sources.ReplaceWith(new XElement("sources"));
        empty.Add(new XElement("disabled", disabled));
        handler.Template = empty.ToString();
        var preview = await ci.TemplateAsync(owner, Repo, server, pipeline.FullName, default, configureExisting: true);
        Assert.True(preview.Success, preview.Error);
        Assert.Null(handler.Xml);
        var input = pipeline with { ConfigureExisting = true, Fingerprint = preview.Value!.Fingerprint };
        var result = await ci.CreateAsync(owner, Repo, server, input, default);
        Assert.True(result.Success, result.Error);
        var saved = XElement.Parse(handler.Xml!);
        Assert.Equal(pipeline.RepositoryUrl, saved.Descendants("remoteBase").Single().Value);
        Assert.Equal("trunk,branches/*,tags/*,sandbox/*", saved.Descendants("includes").Single().Value);
        Assert.True(XNode.DeepEquals(empty.Element("factory"), saved.Element("factory")));
        Assert.True(XNode.DeepEquals(empty.Element("triggers"), saved.Element("triggers")));
        Assert.Equal(pipeline.FullName, Assert.Single(ci.Get(owner, Repo)!.Projects).FullName);
        Assert.Contains("POST " + Base + "job/Team%20A/job/Boards/job/Example/config.xml", handler.Requests);
        Assert.DoesNotContain(handler.Requests, r => r.Contains("createItem"));
        Assert.Equal(!disabled, handler.Requests.Any(r => r.EndsWith("/build")));
    }

    [Fact]
    public async Task CannotConfigureAProjectWithSourcesOrStaleSettings()
    {
        handler.FolderResponse = EmptyFolder;
        handler.Template = ExampleConfig;
        Assert.False((await ci.TemplateAsync(owner, Repo, server, pipeline.FullName, default, true)).Success);
        var empty = XElement.Parse(ExampleConfig.Split('\n', 2)[1]);
        empty.Element("sources")!.Element("data")!.RemoveNodes();
        handler.Template = empty.ToString();
        var preview = (await ci.TemplateAsync(owner, Repo, server, pipeline.FullName, default, true)).Value!;
        var input = pipeline with { ConfigureExisting = true, Fingerprint = preview.Fingerprint };
        Assert.False((await ci.CreateAsync(other, Repo, server, input, default)).Success);
        handler.Template = handler.Template.Replace("daily", "weekly");
        Assert.Contains("changed", (await ci.CreateAsync(owner, Repo, server, input, default)).Error);
        handler.Template = ExampleConfig;
        Assert.False((await ci.CreateAsync(owner, Repo, server, input, default)).Success);
        Assert.DoesNotContain(handler.Requests, r => r.StartsWith("POST "));
        Assert.Empty(ci.Get(owner, Repo)!.Projects);
    }

    private const string ExampleConfig = """
        <?xml version="1.1" encoding="UTF-8"?>
        <org.jenkinsci.plugins.workflow.multibranch.WorkflowMultiBranchProject>
          <sources class="jenkins.branch.MultiBranchProject$BranchSourceList"><data><jenkins.branch.BranchSource>
            <source class="jenkins.scm.impl.subversion.SubversionSCMSource">
              <id>old-id</id><remoteBase>https://old.example/Repo</remoteBase><credentialsId>keep</credentialsId>
              <includes>branches/*</includes><excludes>branches/archive</excludes>
            </source>
          </jenkins.branch.BranchSource></data></sources>
          <factory class="CustomFactory"><credentialsId>other</credentialsId><scriptId>Shared</scriptId></factory>
          <triggers><custom>daily</custom></triggers>
        </org.jenkinsci.plugins.workflow.multibranch.WorkflowMultiBranchProject>
        """;

    [Theory]
    [InlineData(null, "keep")]
    [InlineData("", "")]
    [InlineData("override", "override")]
    public async Task CopiesOnlyTheSvnSourceSettingsAndKeepsTheFactory(string? credentialsId, string expected)
    {
        handler.Template = ExampleConfig;
        const string source = "My Folder/Other";
        var preview = (await ci.TemplateAsync(owner, Repo, server, source, default)).Value!;
        Assert.Equal("branches/*", preview.Includes);
        var input = pipeline with { Template = source, Fingerprint = preview.Fingerprint, CredentialsId = credentialsId };
        var result = await ci.CreateAsync(owner, Repo, server, input, default);
        Assert.True(result.Success, result.Error);
        var copy = XElement.Parse(handler.Xml!);
        var svn = copy.Descendants("source").Single();
        Assert.Equal(pipeline.RepositoryUrl, svn.Element("remoteBase")!.Value);
        Assert.NotEqual("old-id", svn.Element("id")!.Value);
        Assert.Equal(expected, svn.Element("credentialsId")!.Value);
        Assert.Equal("branches/archive", svn.Element("excludes")!.Value);
        Assert.Equal("branches/*", svn.Element("includes")!.Value);
        Assert.Equal("daily", copy.Descendants("custom").Single().Value);
        Assert.Equal("Shared", copy.Descendants("scriptId").Single().Value);
        Assert.Equal("other", copy.Element("factory")!.Element("credentialsId")!.Value);
        Assert.Contains("GET " + Base + "job/My%20Folder/job/Other/config.xml", handler.Requests);
        Assert.DoesNotContain(handler.Requests, r => r.StartsWith("POST ") && r.Contains("Other"));
    }

    [Fact]
    public async Task PreservesDisabledPluginDefinedMultibranchWithoutScanning()
    {
        handler.Template = ExampleConfig.Replace("org.jenkinsci.plugins.workflow.multibranch.WorkflowMultiBranchProject", "custom.Project")
            .Replace("<triggers>", "<disabled>true</disabled><triggers>");
        var preview = (await ci.TemplateAsync(owner, Repo, server, "Original", default)).Value!;
        Assert.True(preview.Disabled);
        var result = await ci.CreateAsync(owner, Repo, server,
            pipeline with { Template = "Original", Fingerprint = preview.Fingerprint }, default);
        Assert.True(result.Success, result.Error);
        Assert.Equal("custom.Project", XElement.Parse(handler.Xml!).Name);
        handler.JobResponse = """{"_class":"custom.Project","jobs":[],"sources":[{"source":{"_class":"jenkins.scm.impl.subversion.SubversionSCMSource"}}],"buildable":false}""";
        var builds = (await ci.BuildsAsync(owner, Repo, server, pipeline.FullName, default)).Value!;
        Assert.True(builds.IsMultibranch);
        Assert.False(builds.CanScan);
        Assert.False((await ci.ScanAsync(owner, Repo, server, pipeline.FullName, default)).Success);
        Assert.DoesNotContain(handler.Requests, r => r.EndsWith("/build"));
    }

    [Fact]
    public async Task RejectsMaskedAmbiguousOrChangedTemplatesBeforeCreating()
    {
        handler.Template = ExampleConfig;
        var preview = await ci.TemplateAsync(owner, Repo, server, "Original", default);
        foreach (var config in new[] { "<project/>", "<!DOCTYPE a><a/>", ExampleConfig.Replace("keep", "********"),
            ExampleConfig.Replace("</data>", "<jenkins.branch.BranchSource/></data>"), ExampleConfig.Replace("subversion", "other"),
            ExampleConfig.Replace("</remoteBase>", "</remoteBase><remoteBase>other</remoteBase>") })
        {
            handler.Template = config;
            Assert.False((await ci.TemplateAsync(owner, Repo, server, "Original", default)).Success);
        }
        handler.Template = ExampleConfig.Replace("daily", "weekly");
        var result = await ci.CreateAsync(owner, Repo, server,
            pipeline with { Template = "Original", Fingerprint = preview.Value!.Fingerprint }, default);
        Assert.Contains("changed", result.Error);
        Assert.Null(handler.Xml);
    }

    public void Dispose()
    {
        http.Dispose();
        if (OperatingSystem.IsWindows())
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.IsReadOnly) file.IsReadOnly = false;
        directory.Delete(recursive: true);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Task? StatusGate { get; set; }
        public Func<Uri, string>? Read { get; set; }
        public string? CredentialResponse { get; set; }
        public string? FolderResponse { get; set; }
        public string? JobResponse { get; set; }
        public string? Template { get; set; }
        public string? Xml { get; private set; }
        public bool SubversionDisabled { get; set; }
        public bool PluginListForbidden { get; set; }
        public HttpStatusCode ScanStatus { get; set; } = HttpStatusCode.Found;
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            var url = request.RequestUri!;
            Assert.StartsWith(Base, url.AbsoluteUri);
            lock (Requests) Requests.Add($"{request.Method} {url.AbsoluteUri}");
            if (StatusGate != null && url.Query.Contains("lastBuild") && !url.Query.Contains("artifacts"))
                await StatusGate.WaitAsync(cancellationToken);
            if (Read != null) return new(HttpStatusCode.OK) { Content = new StringContent(Read(url)) };
            if (url.AbsolutePath.EndsWith("/fillCredentialsIdItems"))
                return CredentialResponse == null ? new(HttpStatusCode.Forbidden) :
                    new(HttpStatusCode.OK) { Content = new StringContent(CredentialResponse) };
            if (url.AbsolutePath.EndsWith("/pluginManager/api/json"))
            {
                if (PluginListForbidden) return new(HttpStatusCode.Forbidden);
                var plugins = System.Text.Json.JsonSerializer.Serialize(new
                {
                    plugins = new[] { new { shortName = "subversion", active = !SubversionDisabled },
                        new { shortName = "workflow-multibranch", active = true } }
                });
                return new(HttpStatusCode.OK) { Content = new StringContent(plugins) };
            }
            if (request.Method == HttpMethod.Post)
            {
                if (url.AbsolutePath.EndsWith("/build"))
                    return new(ScanStatus) { Headers = { Location = new Uri(url, ".") } };
                Assert.True(url.AbsolutePath.EndsWith("/createItem") || url.AbsolutePath.EndsWith("/config.xml"));
                Assert.Equal("application/xml", request.Content!.Headers.ContentType!.MediaType);
                Xml = await request.Content.ReadAsStringAsync(cancellationToken);
                return new(HttpStatusCode.OK);
            }

            if (url.AbsolutePath.EndsWith("/config.xml"))
            {
                var config = Xml ?? Template;
                return config == null ? new(HttpStatusCode.Forbidden) :
                    new(HttpStatusCode.OK) { Content = new StringContent(config, System.Text.Encoding.UTF8, "application/xml") };
            }
            var body = url.Query.Contains("lastBuild") ? JobResponse ?? """
                {"_class":"org.jenkinsci.plugins.workflow.multibranch.WorkflowMultiBranchProject","buildable":true,"sources":[{"source":{"_class":"jenkins.scm.impl.subversion.SubversionSCMSource"}}],"jobs":[
                 {"name":"branches%2Ftest","displayName":"branches/test","lastBuild":{"number":5,"result":"SUCCESS",
                 "artifacts":[{}]}}]}
                """ : FolderResponse ?? """
                {"_class":"com.cloudbees.hudson.plugins.folder.Folder","jobs":[
                 {"name":"Team A","_class":"com.cloudbees.hudson.plugins.folder.Folder"},
                 {"name":"Existing","_class":"hudson.model.FreeStyleProject"}]}
                """;
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
