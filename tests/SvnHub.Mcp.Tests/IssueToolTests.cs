using System.Text.Json;
using SvnHub.Infrastructure.Storage;
using SvnHub.Web.Mcp;

namespace SvnHub.Mcp.Tests;

public sealed class IssueToolTests : RepositoryFixture
{
    [Fact]
    public void ActivityCursorReadsOlderCommentsWithTheirOwnAttachments()
    {
        var store = new SqliteRepositoryIssueStore(Options);
        var number = store.Create(Repo.Id, UserId, new("Thread", "", [], null), []);
        for (var i = 1; i <= 27; i++)
            store.Reply(Repo.Id, number, UserId, $"comment {i}", null, [new($"{i}.txt", [1])]);

        McpIssueDetail Page(long? before = null) =>
            SvnHubMcpTools.GetIssue(Portal, store, Http, Repo.Name, number, before, ["activity", "attachments"]);
        var first = Page();
        Assert.Equal(25, first.Activity!.Count);
        Assert.Equal(first.Activity[^1].Id, first.NextBeforeActivityId);
        var last = Page(first.NextBeforeActivityId);
        Assert.Equal(["comment 2", "comment 1"], last.Activity!.Select(a => a.Body));
        Assert.Equal("1.txt", Assert.Single(last.Activity![1].Attachments!).FileName);
        Assert.Null(last.NextBeforeActivityId);
    }

    [Fact]
    public void CountsAndDetailSectionsReflectOnlyTheRequestedScope()
    {
        var store = new SqliteRepositoryIssueStore(Options);
        var issue = store.Create(Repo.Id, UserId, new("First", "Full description", [], UserId), [new("issue.txt", [1])]);
        store.Create(Repo.Id, UserId, new("Open", "", [], UserId), []);
        store.Create(Guid.NewGuid(), UserId, new("Hidden", "", [], UserId), []);
        store.Create(Repo.Id, UserId, new("Unassigned", "", [], null), []);
        store.Reply(Repo.Id, issue, UserId, "A comment", true, [new("comment.txt", [2])]);
        var counts = SvnHubMcpTools.ListIssues(Portal, store, Http, assignee: "me", limit: 0);
        Assert.Empty(counts.Issues);
        Assert.Equal(1, counts.Open);
        Assert.Equal(1, counts.Closed);
        var page = SvnHubMcpTools.ListIssues(Portal, store, Http, state: "all", assignee: "me", limit: 1);
        Assert.Equal(2, page.Pages);
        Assert.Single(page.Issues);

        McpIssueDetail Get(params string[] sections) => SvnHubMcpTools.GetIssue(Portal, store, Http, Repo.Name, issue, include: sections);
        var card = Get();
        Assert.Equal("closed", card.Issue.State);
        Assert.Single(JsonSerializer.SerializeToElement(card).EnumerateObject());
        Assert.Equal("Full description", Get("description").Body);
        Assert.Equal("issue.txt", Assert.Single(Get("attachments").Attachments!).FileName);
        Assert.All(Get("activity").Activity!, a => Assert.Null(a.Attachments));
        var discussion = Get("activity", "attachments");
        Assert.Contains(discussion.Activity!, a => a.Body == "A comment" && a.Attachments!.Single().FileName == "comment.txt");
        Assert.Throws<ArgumentException>(() => Get("invalid"));
        Assert.Equal("Full description", store.Find(Repo.Id, issue)!.Body);
    }
}
