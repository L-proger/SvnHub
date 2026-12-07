using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SvnHub.App.Services;
using SvnHub.Web.Mcp;

namespace SvnHub.Mcp.Tests;

public sealed class IndexQueryTests : RepositoryFixture
{
    private async Task Seed()
    {
        var now = DateTimeOffset.UtcNow;
        await Index.MarkScanStartedAsync(Repo, 2, now);
        await Index.SaveRevisionAsync(Repo.Id, new(1, now, "writer", "public"), [new("A", "/public"), new("A", "/private/file")]);
        await Index.SaveRevisionAsync(Repo.Id, new(2, now.AddMinutes(1), "other", "private"), [new("M", "/private/file")]);
        await Index.SaveHeadSnapshotAsync(Repo.Id, 2,
            [new("a.txt", "/a.txt", false), new("b.txt", "/b.txt", false), new("hidden.txt", "/private/hidden.txt", false)],
            [new("/", "dir", "key", "value")], [new("/", "lib", "/lib", "^/lib", null, null, false, "^/lib lib", Repo.Id, "/lib")]);
        await Index.MarkScanSucceededAsync(Repo.Id, 2, 2, now);
    }

    [Fact]
    public async Task PublishedExamplesExecuteAndKeepTheirDocumentedInput()
    {
        await Seed();
        var now = DateTimeOffset.UtcNow;
        await Index.SaveRevisionAsync(Repo.Id, new(3, now, "sergey.serb", "latest match"), [new("M", "/public")]);
        var schema = SvnHubMcpTools.GetIndexQuerySchema();
        var before = JsonSerializer.Serialize(schema.Examples);
        foreach (var example in schema.Examples)
        {
            var result = await Queries.QueryAsync(example.Query, UserId);
            if (example.Query.From == "commits" && example.Query.GroupBy.Count > 0)
            {
                var row = Assert.Single(result.Rows);
                Assert.Equal(Repo.Name, row["repository.name"]);
                Assert.Equal(1L, row["count"]);
                Assert.Equal(3L, row["latest.commit.revision"]);
                Assert.NotNull(row["latest.commit.date"]);
                Assert.Equal("latest match", row["latest.commit.message"]);
            }
        }
        Assert.Equal(before, JsonSerializer.Serialize(schema.Examples));
    }

    [Fact]
    public async Task McpDistinguishesInvalidGroupSortFromZeroMatches()
    {
        await Seed();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var input = new Pipe();
        var output = new Pipe();
        using var services = new ServiceCollection().AddSingleton(Queries).AddSingleton<IHttpContextAccessor>(Http).BuildServiceProvider();
        var tool = McpServerTool.Create(typeof(SvnHubMcpTools).GetMethod(nameof(SvnHubMcpTools.IndexQueryAsync))!,
            (object?)null, new() { Services = services });
        await using var server = McpServer.Create(new StreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream()),
            new() { ToolCollection = [tool] }, serviceProvider: services);
        var running = server.RunAsync(timeout.Token);
        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(input.Writer.AsStream(), output.Reader.AsStream()),
            cancellationToken: timeout.Token))
        {
            Task<CallToolResult> Call(object query) => client.CallToolAsync("svnhub_index_query",
                new Dictionary<string, object?> { ["query"] = query }, cancellationToken: timeout.Token).AsTask();

            var invalid = await Call(new { from = "commits", groupBy = new[] { "repositoryName" }, orderBy = new[] { new { field = "date" } } });
            Assert.True(invalid.IsError);
            var error = Assert.IsType<TextContentBlock>(Assert.Single(invalid.Content)).Text;
            Assert.Contains("orderBy[0].field 'date'", error);
            Assert.Contains("latest.commit.date", error);
            Assert.DoesNotContain("matchedRows", error);

            var empty = await Call(new { from = "commits", where = new[] { new { field = "author", op = "in", values = new[] { "nobody" } } }, limit = 0 });
            Assert.False(empty.IsError == true);
            using var json = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(empty.Content)).Text);
            Assert.Equal(0, json.RootElement.GetProperty("matchedRows").GetInt32());
        }
        await input.Writer.CompleteAsync();
        await running.WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData("author", "latest.commit.author")]
    [InlineData("latest.commit.invalid", "latest.commit.invalid")]
    public async Task InvalidGroupSelectionNamesTheOriginalField(string field, string expected)
    {
        var error = await Assert.ThrowsAsync<RepositoryIndexQueryException>(() => Queries.QueryAsync(new()
            { From = "commits", GroupBy = ["repositoryName"], Select = [field] }, UserId));
        Assert.Contains($"select[0] '{field}'", error.Message);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task LatestCommitAndChangedPathsRespectVisibility()
    {
        await Seed();
        var summary = await Queries.QueryAsync(new() { From = "repositories", Select = ["*"] }, UserId);
        var head = Assert.Single(summary.Rows);
        Assert.Equal(1L, head["latest.revision"]);
        Assert.Equal("public", head["latest.message"]);
        Assert.Equal("writer", head["latest.author"]);
        var commits = await Queries.QueryAsync(new() { From = "commits", Select = ["*"] }, UserId);
        var commit = Assert.Single(commits.Rows);
        Assert.Equal(1L, commit["commit.changedPathCount"]);
        var paths = Assert.IsType<RepositoryIndexQueryChangedPath[]>(commit["commit.changedPaths"]);
        Assert.Equal("/public", Assert.Single(paths).Path);
    }

    [Fact]
    public async Task CountOnlyReportsVisibleRowsOrGroupsWithoutRequestingAnotherPage()
    {
        await Seed();
        foreach (var grouped in new[] { false, true })
        {
            var result = await Queries.QueryAsync(new() { From = "tree", GroupBy = grouped ? ["extension"] : [], Limit = 0 }, UserId);
            Assert.Equal(grouped ? 1 : 2, result.MatchedRows);
            Assert.Empty(result.Rows);
            Assert.False(result.Truncated);
            Assert.Empty(result.Warnings);
        }
        var schema = SvnHub.Web.Mcp.SvnHubMcpTools.GetIndexQuerySchema("changedpaths");
        Assert.Equal("changedPaths", Assert.Single(schema.Sources).From);
        Assert.NotEmpty(schema.Examples);
        Assert.All(schema.Examples, example => Assert.Equal("changedPaths", example.Query.From));
    }

    [Fact]
    public async Task HiddenOnlyRepositoryHasNoLatestCommit()
    {
        var now = DateTimeOffset.UtcNow;
        await Index.MarkScanStartedAsync(Repo, 1, now);
        await Index.SaveRevisionAsync(Repo.Id, new(1, now, "author", "message"), [new("A", "/private/hidden")]);
        await Index.MarkScanSucceededAsync(Repo.Id, 1, 1, now);
        var result = await Queries.QueryAsync(new() { From = "repositories" }, UserId);
        var row = Assert.Single(result.Rows);
        Assert.Null(row["latest.author"]);
        Assert.Null(row["latest.message"]);
        Assert.Null(row["latest.revision"]);
    }

    [Fact]
    public async Task GroupCountAppliesTypedFiltersBeforeGrouping()
    {
        await Seed();
        var result = await Queries.QueryAsync(new()
        {
            From = "tree", GroupBy = ["extension"], Select = ["extension", "count"],
            Where = [new() { Field = "revision", Op = "in", Values = ["1", "2"] },
                new() { Field = "isDirectory", Value = "false" }, new() { Field = "label", Op = "neq", Value = "archive" }]
        }, UserId);
        var row = Assert.Single(result.Rows);
        Assert.Equal(".txt", row["tree.extension"]);
        Assert.Equal(2L, row["count"]);
    }

    [Fact]
    public async Task PagingAndGroupingUseVisibleRows()
    {
        await Seed();
        var query = new RepositoryIndexQueryRequest
        {
            From = "tree", Where = [new() { Field = "extension", Value = "TXT" }, new() { Field = "label", Value = "Boards" }],
            Limit = 1, OrderBy = [new() { Field = "path", Direction = "desc" }]
        };
        var first = await Queries.QueryAsync(query, UserId);
        Assert.Equal(2, first.MatchedRows);
        Assert.True(first.Truncated);
        Assert.Equal("/b.txt", Assert.Single(first.Rows)["tree.path"]);
        query.Offset = 1;
        Assert.Equal("/a.txt", Assert.Single((await Queries.QueryAsync(query, UserId)).Rows)["tree.path"]);
        query.Offset = 2;
        var end = await Queries.QueryAsync(query, UserId);
        Assert.Empty(end.Rows);
        Assert.Equal(2, end.MatchedRows);
        var grouped = await Queries.QueryAsync(new()
        {
            From = "changedPaths", GroupBy = ["repositoryName"], Select = ["repositoryName", "count", "latest.commit.author"]
        }, UserId);
        var group = Assert.Single(grouped.Rows);
        Assert.Equal(1L, group["count"]);
        Assert.Equal("writer", group["latest.commit.author"]);
        var properties = await Queries.QueryAsync(new() { From = "properties" }, UserId);
        Assert.Equal("value", Assert.Single(properties.Rows)["property.value"]);
        var externals = await Queries.QueryAsync(new() { From = "externals" }, UserId);
        Assert.Equal("lib", Assert.Single(externals.Rows)["external.targetPath"]);
    }
}
