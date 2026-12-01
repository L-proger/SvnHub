using SvnHub.App.Storage;

namespace SvnHub.Web.Support;

public interface IIssueListView
{
    IssueList Results { get; }
    bool Closed { get; }
    bool IsFiltered { get; }
    bool ShowRepositoryName { get; }
    string RepositoryName(Guid id);
    string UserName(Guid id);
    object Filters(bool closed, int p = 1);
}
