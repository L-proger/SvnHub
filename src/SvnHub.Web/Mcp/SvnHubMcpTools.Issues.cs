using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using SvnHub.App.Services;
using SvnHub.App.Storage;
using SvnHub.Domain;

namespace SvnHub.Web.Mcp;

public sealed partial class SvnHubMcpTools
{
    [McpServerTool(Name = "svnhub_list_issues", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("List issues newest first. With no arguments, returns open issues from all readable repositories, regardless of author or assignee. For counts use limit=0 and read open and closed. Open and closed counts respect all other filters.")]
    public static McpIssuePage ListIssues(
        IPortalStore portal, IRepositoryIssueStore issues, IHttpContextAccessor http,
        [Description("Optional repository name. Omit to include all readable repositories.")] string? repoName = null,
        [Description("open, closed, or all. Defaults to open.")] string state = "open",
        [Description("Assignee login, or me for the authenticated user.")] string? assignee = null,
        [Description("Author login, or me for the authenticated user.")] string? author = null,
        [Description("Login mentioned in the title, body, or comments, or me.")] string? mentioned = null,
        [Description("Exact label, case-insensitive.")] string? label = null,
        [Description("Text in the title or description, or an issue number such as #12.")] string? query = null,
        [Description("Page number starting at 1.")] int page = 1,
        [Description("Issues per page, 0 to 100. Use 0 for counts only.")] int limit = 25)
    {
        ValidatePage(limit, 0);
        bool? closed = state?.Trim().ToLowerInvariant() switch
        {
            "open" => false,
            "closed" => true,
            "all" => null,
            _ => throw new ArgumentException("Use open, closed, or all for state.")
        };
        var scope = new IssueReadScope(portal, http, repoName);
        var filter = new IssueListFilter(closed, query?.Trim() ?? "", label?.Trim() ?? "",
            scope.FilterUser(assignee), scope.FilterUser(author), scope.ResolveMe(mentioned));
        var result = issues.List(scope.Repositories.Keys, filter, page, limit);
        if (limit == 0) return new([], result.Open, result.Closed);
        return new(result.Rows.Select(scope.Describe).ToArray(), result.Open, result.Closed, result.Page, result.Pages);
    }

    [McpServerTool(Name = "svnhub_get_issue", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Get an issue's title, state, assignee and link. Request description, activity or attachments with include only when needed. Activity contains up to 25 recent events.")]
    public static McpIssueDetail GetIssue(
        IPortalStore portal, IRepositoryIssueStore issues, IHttpContextAccessor http,
        [Description("Repository name from the issue listing.")] string repoName,
        [Description("Issue number within that repository.")] int number,
        [Description("Exclusive activity cursor returned by the previous call.")] long? beforeActivityId = null,
        [Description("Optional sections: description, activity, attachments. Include activity with attachments to get files on comments.")] string[]? include = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        const int activityPageSize = 25;
        var scope = new IssueReadScope(portal, http, repoName);
        var parts = IssueParts.None;
        foreach (var section in include ?? [])
            parts |= section?.Trim().ToLowerInvariant() switch
            {
                "description" => IssueParts.Description,
                "activity" => IssueParts.Activity,
                "attachments" => IssueParts.Attachments,
                _ => throw new ArgumentException("Use description, activity, or attachments in include.")
            };
        if (beforeActivityId.HasValue && !parts.HasFlag(IssueParts.Activity))
            throw new ArgumentException("Include activity when using beforeActivityId.");
        var repository = scope.Repositories.Keys.Single();
        if (parts == IssueParts.None)
        {
            var card = issues.FindCard(repository, number) ?? throw new InvalidOperationException("Issue not found.");
            return new(scope.Card(repository, number, card.Title, card.Closed, card.Assignee));
        }
        var thread = issues.Find(repository, number, activityPageSize + 1, beforeActivityId, parts)
            ?? throw new InvalidOperationException("Issue not found.");
        var issue = scope.Card(repository, number, thread.Issue.Title, thread.Issue.Closed, thread.Issue.Assignee);
        McpIssueFile[] Files(long? id) => thread.Attachments[id]
            .Select(f => new McpIssueFile(f.FileName, $"{issue.Url}?handler=Attachment&attachmentId={f.Id}")).ToArray();
        var activity = thread.Activity.Take(activityPageSize)
            .Select(a => new McpIssueEvent(a.Id, a.Kind.ToString().ToLowerInvariant(), scope.UserName(a.Author),
                a.Date, a.Body, parts.HasFlag(IssueParts.Attachments) ? Files(a.Id) : null)).ToArray();
        return new(issue,
            parts.HasFlag(IssueParts.Description) ? thread.Body : null,
            parts.HasFlag(IssueParts.Attachments) ? Files(null) : null,
            parts.HasFlag(IssueParts.Activity) ? activity : null,
            thread.Activity.Count > activityPageSize ? activity[^1].Id : null);
    }

    private sealed class IssueReadScope
    {
        private readonly PortalUser _actor;
        private readonly Dictionary<Guid, string> _users;
        private readonly string _pathBase;
        public Dictionary<Guid, string> Repositories { get; }

        public IssueReadScope(IPortalStore portal, IHttpContextAccessor http, string? repoName)
        {
            var actorId = GetCurrentUserId(http);
            var snapshot = portal.Read();
            _actor = snapshot.Users.FirstOrDefault(u => u.Id == actorId && u.IsActive)
                ?? throw new UnauthorizedAccessException("Active SvnHub user required.");
            _users = snapshot.Users.ToDictionary(u => u.Id, u => u.UserName);
            _pathBase = http.HttpContext!.Request.PathBase.ToUriComponent();
            var access = RepositoryAccessEvaluator.CreateContext(snapshot, actorId);
            var name = NullIfWhiteSpace(repoName);
            Repositories = snapshot.Repositories
                .Where(r => name is null || string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
                .Where(r => access.GetAccess(r.Id, "/") >= AccessLevel.Read)
                .ToDictionary(r => r.Id, r => r.Name);
            if (name is not null && Repositories.Count == 0)
                throw new InvalidOperationException("Repository not found.");
        }

        public string? ResolveMe(string? login)
        {
            var name = NullIfWhiteSpace(login);
            return string.Equals(name, "me", StringComparison.OrdinalIgnoreCase) ? _actor.UserName : name;
        }

        public Guid? FilterUser(string? login)
        {
            if (ResolveMe(login) is not { } name) return null;
            foreach (var (id, userName) in _users)
                if (string.Equals(userName, name, StringComparison.OrdinalIgnoreCase)) return id;
            throw new ArgumentException("Unknown user in issue filter.");
        }

        public string UserName(Guid id) => _users.GetValueOrDefault(id, "Former user");

        public McpIssueCard Card(Guid repository, int number, string title, bool closed, Guid? assignee)
        {
            var repo = Repositories[repository];
            return new(repo, number, title, closed ? "closed" : "open", assignee.HasValue ? UserName(assignee.Value) : null,
                $"{_pathBase}/repos/{Uri.EscapeDataString(repo)}/issues/{number}");
        }

        public McpIssueInfo Describe(IssueSummary issue)
        {
            var card = Card(issue.RepositoryId, issue.Number, issue.Title, issue.Closed, issue.Assignee);
            return new(card.RepoName, issue.Number, issue.Title, card.State, UserName(issue.Author),
                card.Assignee, issue.Created, issue.Labels, issue.Comments, card.Url);
        }
    }
}

public sealed record McpIssueInfo(string RepoName, int Number, string Title, string State, string Author,
    string? Assignee, DateTimeOffset Created, IReadOnlyList<string> Labels, int Comments, string Url);
public sealed record McpIssuePage(IReadOnlyList<McpIssueInfo> Issues, int Open, int Closed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Page = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Pages = null);
public sealed record McpIssueFile(string FileName, string Url);
public sealed record McpIssueEvent(long Id, string Kind, string Author, DateTimeOffset Date, string Body,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<McpIssueFile>? Attachments);
public sealed record McpIssueCard(string RepoName, int Number, string Title, string State, string? Assignee, string Url);
public sealed record McpIssueDetail(McpIssueCard Issue,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Body = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<McpIssueFile>? Attachments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<McpIssueEvent>? Activity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NextBeforeActivityId = null);
