using System.ComponentModel;
using ModelContextProtocol.Server;
using SvnHub.App.Services;
using SvnHub.App.Storage;
using SvnHub.Domain;

namespace SvnHub.Web.Mcp;

public sealed partial class SvnHubMcpTools
{
    [McpServerTool(Name = "svnhub_list_issues", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("List issues newest first. With no arguments, returns open issues from all readable repositories, regardless of author or assignee. Pages contain up to 25 issues. Open and closed counts respect all other filters.")]
    public static McpIssuePage ListIssues(
        IPortalStore portal, IRepositoryIssueStore issues, IHttpContextAccessor http,
        [Description("Optional repository name. Omit to include all readable repositories.")] string? repoName = null,
        [Description("open, closed, or all. Defaults to open.")] string state = "open",
        [Description("Assignee login, or me for the authenticated user.")] string? assignee = null,
        [Description("Author login, or me for the authenticated user.")] string? author = null,
        [Description("Login mentioned in the title, body, or comments, or me.")] string? mentioned = null,
        [Description("Exact label, case-insensitive.")] string? label = null,
        [Description("Text in the title or description, or an issue number such as #12.")] string? query = null,
        [Description("Page number starting at 1.")] int page = 1)
    {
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
        var result = issues.List(scope.Repositories.Keys, filter, page);
        return new(result.Rows.Select(scope.Describe).ToArray(), result.Open, result.Closed, result.Page, result.Pages);
    }

    [McpServerTool(Name = "svnhub_get_issue", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Read one repository issue, including its Markdown description, attachments, and the latest 25 comments or status changes. Pass nextBeforeActivityId back as beforeActivityId to read older activity.")]
    public static McpIssueDetail GetIssue(
        IPortalStore portal, IRepositoryIssueStore issues, IHttpContextAccessor http,
        [Description("Repository name from the issue listing.")] string repoName,
        [Description("Issue number within that repository.")] int number,
        [Description("Exclusive activity cursor returned by the previous call.")] long? beforeActivityId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        const int activityPageSize = 25;
        var scope = new IssueReadScope(portal, http, repoName);
        var thread = issues.Find(scope.Repositories.Keys.Single(), number, activityPageSize + 1, beforeActivityId)
            ?? throw new InvalidOperationException("Issue not found.");
        var issue = scope.Describe(thread.Issue);
        McpIssueFile[] Files(long? id) => thread.Attachments[id]
            .Select(f => new McpIssueFile(f.FileName, $"{issue.Url}?handler=Attachment&attachmentId={f.Id}")).ToArray();
        var activity = thread.Activity.Take(activityPageSize)
            .Select(a => new McpIssueEvent(a.Id, a.Kind.ToString().ToLowerInvariant(), scope.UserName(a.Author),
                a.Date, a.Body, Files(a.Id))).ToArray();
        return new(issue, thread.Body, Files(null), activity,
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

        public McpIssueInfo Describe(IssueSummary issue)
        {
            var repo = Repositories[issue.RepositoryId];
            return new(repo, issue.Number, issue.Title, issue.Closed ? "closed" : "open", UserName(issue.Author),
                issue.Assignee.HasValue ? UserName(issue.Assignee.Value) : null, issue.Created, issue.Labels,
                issue.Comments, $"{_pathBase}/repos/{Uri.EscapeDataString(repo)}/issues/{issue.Number}");
        }
    }
}

public sealed record McpIssueInfo(string RepoName, int Number, string Title, string State, string Author,
    string? Assignee, DateTimeOffset Created, IReadOnlyList<string> Labels, int Comments, string Url);
public sealed record McpIssuePage(IReadOnlyList<McpIssueInfo> Issues, int Open, int Closed, int Page, int Pages);
public sealed record McpIssueFile(string FileName, string Url);
public sealed record McpIssueEvent(long Id, string Kind, string Author, DateTimeOffset Date, string Body,
    IReadOnlyList<McpIssueFile> Attachments);
public sealed record McpIssueDetail(McpIssueInfo Issue, string Body, IReadOnlyList<McpIssueFile> Attachments,
    IReadOnlyList<McpIssueEvent> Activity, long? NextBeforeActivityId);
