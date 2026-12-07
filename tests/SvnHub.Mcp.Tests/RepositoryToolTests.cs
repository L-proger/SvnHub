using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using SvnHub.App.System;
using SvnHub.Infrastructure.System;
using SvnHub.Web.Mcp;

namespace SvnHub.Mcp.Tests;

public sealed class RepositoryToolTests : RepositoryFixture
{
    [Theory]
    [InlineData("ListTree", "repoName")]
    [InlineData("ReadFile", "repoName,path")]
    [InlineData("GetHistory", "repoName")]
    [InlineData("GetDiffAsync", "repoName,revision")]
    public void SchemaRequiresOnlyMandatoryArguments(string method, string required)
    {
        using var di = new ServiceCollection().AddSingleton(Access).AddSingleton(Repositories).AddSingleton(Options)
            .AddSingleton<ISvnLookClient>(Svn).AddSingleton<IHttpContextAccessor>(Http).BuildServiceProvider();
        var tool = McpServerTool.Create(typeof(SvnHubMcpTools).GetMethod(method)!, (object?)null, new() { Services = di });
        Assert.Equal(required.Split(','), tool.ProtocolTool.InputSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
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
