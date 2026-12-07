using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Infrastructure.System;
using SvnHub.Web.Mcp;

namespace SvnHub.Mcp.Tests;

public sealed class RepositoryToolTests : RepositoryFixture
{
    [Theory]
    [InlineData("ListRepositories", "")]
    [InlineData("ListTree", "repoName")]
    [InlineData("StatPath", "repoName,path")]
    [InlineData("ViewImage", "repoName,path")]
    [InlineData("GetArchiveLink", "repoName")]
    [InlineData("GetFileLink", "repoName,path")]
    [InlineData("ReadFile", "repoName,path")]
    [InlineData("GetHistory", "repoName")]
    [InlineData("GetDiffAsync", "repoName,revision")]
    public void SchemaRequiresOnlyMandatoryArguments(string method, string required)
    {
        using var di = new ServiceCollection().AddRouting().AddSingleton<SvnHub.Web.Support.DownloadTickets>().AddSingleton(Portal).AddSingleton(Access).AddSingleton(Repositories).AddSingleton(Options)
            .AddSingleton<ISvnLookClient>(Svn).AddSingleton<IHttpContextAccessor>(Http).BuildServiceProvider();
        var tool = McpServerTool.Create(typeof(SvnHubMcpTools).GetMethod(method)!, (object?)null, new() { Services = di });
        var schema = tool.ProtocolTool.InputSchema;
        var actual = schema.TryGetProperty("required", out var names) ? names.EnumerateArray().Select(p => p.GetString()).ToArray() : [];
        Assert.Equal(required.Split(',', StringSplitOptions.RemoveEmptyEntries), actual);
    }

    [Fact]
    public void RepositoryCountAndPagesUseTheSameVisibleSet()
    {
        for (int i = 30; i >= 1; i--)
        {
            var repo = Repo with { Id = Guid.NewGuid(), Name = $"Project{i:D2}", IsArchived = i == 30 };
            State.Repositories.Add(repo);
            State.PermissionRules.Add(new(Guid.NewGuid(), repo.Id, i == 29 ? "/trunk" : "/",
                SubjectType.User, UserId, AccessLevel.Read, repo.CreatedAt));
        }

        var count = SvnHubMcpTools.ListRepositories(Portal, Http, limit: 0);
        Assert.Equal(29, count.Total);
        Assert.Empty(count.Items);
        var first = SvnHubMcpTools.ListRepositories(Portal, Http);
        Assert.Equal(count.Total, first.Total);
        Assert.Equal(25, first.Items.Count);
        var last = SvnHubMcpTools.ListRepositories(Portal, Http, offset: first.Items.Count);
        Assert.Equal(count.Total, last.Total);
        var expectedNames = Enumerable.Range(1, 28).Select(i => $"Project{i:D2}").Prepend(Repo.Name);
        Assert.Equal(expectedNames, first.Items.Concat(last.Items).Select(r => r.Name));
        var end = SvnHubMcpTools.ListRepositories(Portal, Http, offset: count.Total);
        Assert.Equal(count.Total, end.Total);
        Assert.Empty(end.Items);
    }

    [Fact]
    public void RepositoryCountsHonorBothFilters()
    {
        var hidden = Repo with { Id = Guid.NewGuid(), Name = "Example hidden" };
        State.Repositories.Add(hidden);
        Assert.Equal(1, SvnHubMcpTools.ListRepositories(Portal, Http, 0, label: "BOARDS", nameContains: "XAM").Total);
        Assert.Equal(0, SvnHubMcpTools.ListRepositories(Portal, Http, 0, label: "board").Total);
        Assert.Empty(SvnHubMcpTools.ListRepositories(Portal, Http, nameContains: "other").Items);
    }

    [Fact]
    public async Task StatTreeAndDiffRespectRevisionScopeAndPermissions()
    {
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        await writer.UploadAsync(Repo.LocalPath, ["private"], [new("private/secret", [1]), new("a", [1, 2]), new("ab", [3])], "first");
        await writer.UploadAsync(Repo.LocalPath, [], [new("later", [4])], "second");

        McpPathStat Stat(string path, long? revision = null) =>
            SvnHubMcpTools.StatPath(Repo.Name, path, Repositories, Access, Svn, Options, Http, default, revision);
        var file = Stat("/a", 1);
        Assert.True(file.Exists);
        Assert.Equal((1L, "file", 2L), (file.Revision, file.Kind, file.SizeBytes));
        Assert.Equal(new McpPathStat(1, false, null, null), Stat("/later", 1));
        var root = Stat("/", 0);
        Assert.Equal((2L, true, "directory"), (root.Revision, root.Exists, root.Kind));
        Assert.Empty(root.AvailableActions!);
        Assert.Throws<UnauthorizedAccessException>(() => Stat("/private/missing"));
        var tree = SvnHubMcpTools.ListTree(Repo.Name, Repositories, Access, Svn, Http, default, revision: 1, limit: 1, offset: 1);
        Assert.Equal(2, tree.Total);
        Assert.Equal("ab", Assert.Single(tree.Entries).Name);
        Task<McpDiffResult> Diff(string path = "/", string view = "files", int limit = 25) =>
            SvnHubMcpTools.GetDiffAsync(Repo.Name, 1, Repositories, Access, Svn, Http, default, path, view: view, limit: limit);
        var changed = await Diff();
        Assert.Equal(2, changed.Total);
        Assert.Equal(["/a", "/ab"], changed.Files!.Select(c => c.Path));
        Assert.Null(changed.Diff);
        Assert.Equal("A", Assert.Single((await Diff("/a")).Files!).Action);
        var count = await Diff(limit: 0);
        Assert.Empty(count.Files!);
        Assert.Equal(changed.Total, count.Total);
        Assert.NotEmpty((await Diff("/a", "patch")).Diff!);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Diff("/", "patch"));
    }

    [Fact]
    public async Task HistoryHonorsCopyBoundariesAndHiddenDescendants()
    {
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        await writer.UploadAsync(Repo.LocalPath, ["private"], [new("private/file", "old"u8.ToArray())], "hidden");
        await writer.EditAsync(Repo.LocalPath, "private/file", "public", null, [], "published");
        await writer.UploadAsync(Repo.LocalPath, [], [new("private/another", "value"u8.ToArray())], "hidden again");
        var file = SvnHubMcpTools.GetHistory(Repo.Name, Repositories, Access, Svn, Http, default, "/public");
        Assert.Equal("published", Assert.Single(file).Message);
        var root = SvnHubMcpTools.GetHistory(Repo.Name, Repositories, Access, Svn, Http, default, limit: 1);
        Assert.Equal("published", Assert.Single(root).Message);
    }

    [Fact]
    public async Task FileAndDiffPrefixesPreserveUnicodeAndReportTruncation()
    {
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        string body = "x🌍" + new string('Я', 25000);
        await writer.UploadAsync(Repo.LocalPath, [], [new("file.txt", Encoding.UTF8.GetBytes(body))], "add file");
        var file = SvnHubMcpTools.ReadFile(Repo.Name, "/file.txt", Repositories, Access, Svn, Options, Http, default, maxChars: 2);
        Assert.True(file.Truncated);
        Assert.Equal("x", file.Content);
        var full = await Svn.GetDiffAsync(Repo.LocalPath, "/", 1, 100000, default);
        Assert.False(full.Truncated);
        var cut = full.Text.IndexOf("🌍", StringComparison.Ordinal);
        Assert.True(cut > 0);
        var shortDiff = await Svn.GetDiffAsync(Repo.LocalPath, "/", 1, cut + 1, default);
        Assert.True(shortDiff.Truncated);
        Assert.Equal(full.Text[..cut], shortDiff.Text);
        var exact = await Svn.GetDiffAsync(Repo.LocalPath, "/", 1, full.Text.Length, default);
        Assert.False(exact.Truncated);
        Assert.Equal(full.Text, exact.Text);
    }
}
