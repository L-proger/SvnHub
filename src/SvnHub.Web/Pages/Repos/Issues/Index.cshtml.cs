using SvnHub.App.Storage;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos.Issues;

public sealed class IndexModel(IPortalStore portal, IRepositoryIssueStore issues) : IssuePageModel(portal, issues), IIssueListView
{
    public IssueList Results { get; private set; } = null!;
    public bool Closed { get; private set; }
    public string Query { get; private set; } = "";
    public string Label { get; private set; } = "";
    public Guid? Assignee { get; private set; }
    public bool ShowRepositoryName => false;
    public bool IsFiltered => Query.Length > 0 || Label.Length > 0 || Assignee.HasValue;
    public string RepositoryName(Guid id) => RepoName;

    public void OnGet(bool closed, string? q, string? label, Guid? assignee, int p = 1)
    {
        Closed = closed;
        Query = q?.Trim() ?? "";
        Label = label?.Trim() ?? "";
        Assignee = assignee;
        Results = Issues.List([Repository.Id], new(closed, Query, Label, assignee), p);
    }

    public object Filters(bool closed, int p = 1) => new { repoName = RepoName, q = Query, label = Label, Assignee, closed, p };
}
