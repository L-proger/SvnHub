using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[AllowAnonymous]
public sealed class RawModel : PageModel
{
    private readonly RepositoryFileResponseService _files;

    public RawModel(RepositoryFileResponseService files)
    {
        _files = files;
    }

    public Task<IActionResult> OnGetAsync(string repoName, string? path, long? rev, CancellationToken cancellationToken,
        bool solidWorksPreview = false)
    {
        if (Request.Query.TryGetValue("ticket", out var ticket))
            return _files.ServeDownloadAsync(Response, repoName, path, rev, ticket.ToString(), cancellationToken);
        if (User.Identity?.IsAuthenticated != true)
            return Task.FromResult<IActionResult>(Challenge());
        return _files.ServeRawAsync(User, Response, repoName, path, rev, cancellationToken, solidWorksPreview);
    }
}
