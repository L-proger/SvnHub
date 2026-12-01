using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using SvnHub.App.Services;
using SvnHub.App.Storage;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos.Issues;

[Authorize]
public abstract class IssuePageModel(IPortalStore portal, IRepositoryIssueStore issues) : PageModel
{
    protected IRepositoryIssueStore Issues => issues;
    protected const int MaxBodyLength = 64_000;
    private PortalState _state = null!;
    protected Repository Repository { get; private set; } = null!;
    protected Guid Actor { get; private set; }
    protected virtual bool RequiresWriteAccess => HttpMethods.IsPost(Request.Method);
    public string RepoName => Repository.Name;
    public bool CanWrite { get; private set; }
    public RepositoryBreadcrumbModel Breadcrumb => new(RepoName, "/",
        CanOpenSettings: RepositoryManagementEvaluator.CanAdminRepository(_state, Actor, Repository.Id), Section: RepositorySection.Issues);

    public override void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        _state = portal.Read();
        var repo = _state.Repositories.FirstOrDefault(r => r.IsAvailable &&
            string.Equals(r.Name, RouteData.Values["repoName"] as string, StringComparison.OrdinalIgnoreCase));
        if (repo is null)
        {
            context.Result = NotFound();
            return;
        }
        Repository = repo;
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor)
        {
            context.Result = Forbid();
            return;
        }
        var access = RepositoryAccessEvaluator.GetAccess(_state, actor, repo.Id, "/");
        CanWrite = access == AccessLevel.Write;
        if (access == AccessLevel.None || (!CanWrite && RequiresWriteAccess))
        {
            context.Result = Forbid();
            return;
        }
        Actor = actor;
    }

    public string UserName(Guid id) => _state.Users.FirstOrDefault(u => u.Id == id)?.UserName ?? "Former user";
    public IEnumerable<SelectListItem> Assignees => _state.Users
        .Where(u => u.IsActive && RepositoryAccessEvaluator.GetAccess(_state, u.Id, Repository.Id, "/") >= AccessLevel.Read)
        .OrderBy(u => u.UserName, StringComparer.OrdinalIgnoreCase)
        .Select(u => new SelectListItem(u.UserName, u.Id.ToString()));

    public IActionResult OnPostPreview(string? markdown)
    {
        if (markdown?.Length > MaxBodyLength) return BadRequest();
        return Content(MarkdownRenderer.RenderIssue(markdown ?? "", RepoName), "text/html");
    }

    protected async Task<IReadOnlyList<IssueFile>> ReadAttachmentsAsync(IReadOnlyList<IFormFile> files)
    {
        if (files.Count > 3 || files.Any(f => f.Length is <= 0 or > 5 * 1024 * 1024))
            ModelState.AddModelError("files", "Attach up to three non-empty files, at most 5 MiB each.");
        if (!ModelState.IsValid) return [];

        var attachments = new List<IssueFile>(files.Count);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file.FileName.Replace('\\', '/')).Trim();
            if (name.Length is 0 or > 255 || name.Any(char.IsControl))
            {
                ModelState.AddModelError("files", "The attachment needs a valid file name.");
                return [];
            }
            var content = new byte[(int)file.Length];
            using var stream = file.OpenReadStream();
            await stream.ReadExactlyAsync(content, HttpContext.RequestAborted);
            attachments.Add(new(name, content));
        }
        return attachments;
    }
}
