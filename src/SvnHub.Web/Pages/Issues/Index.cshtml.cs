using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.App.Storage;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Issues;

[Authorize]
public sealed class IndexModel(IPortalStore portal, IRepositoryIssueStore issues) : PageModel, IIssueListView
{
    private Dictionary<Guid, string> _users = [];
    public Dictionary<Guid, string> Repositories { get; private set; } = [];
    public IssueList Results { get; private set; } = null!;
    public bool Closed { get; private set; }
    public string Query { get; private set; } = "";
    public string Scope { get; private set; } = "all";
    public Guid? Repo { get; private set; }
    public bool ShowRepositoryName => true;
    public bool IsFiltered => Query.Length > 0 || Scope != "all" || Repo.HasValue;
    public string RepositoryName(Guid id) => Repositories[id];
    public string UserName(Guid id) => _users.GetValueOrDefault(id, "Former user");

    public IActionResult OnGet(bool closed, string? q, string? scope, Guid? repo, int p = 1)
    {
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        var state = portal.Read();
        var user = state.Users.FirstOrDefault(u => u.Id == actor && u.IsActive);
        if (user is null) return Forbid();
        var access = RepositoryAccessEvaluator.CreateContext(state, actor);
        Repositories = state.Repositories.Where(r => access.GetAccess(r.Id, "/") >= AccessLevel.Read)
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(r => r.Id, r => r.Name);
        if (repo.HasValue && !Repositories.ContainsKey(repo.Value)) return NotFound();

        Repo = repo;
        Closed = closed;
        Query = q?.Trim() ?? "";
        Scope = scope is "assigned" or "created" or "mentioned" ? scope : "all";
        var filter = new IssueListFilter(closed, Query,
            Assignee: Scope == "assigned" ? actor : null,
            Author: Scope == "created" ? actor : null,
            MentionedUser: Scope == "mentioned" ? user.UserName : null);
        Results = issues.List(repo.HasValue ? [repo.Value] : Repositories.Keys, filter, p);
        _users = state.Users.ToDictionary(u => u.Id, u => u.UserName);
        return Page();
    }

    public object Filters(bool closed, int p = 1) => new { closed, q = Query, scope = Scope, repo = Repo, p };
}
