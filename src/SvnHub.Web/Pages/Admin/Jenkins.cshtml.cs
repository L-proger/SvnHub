using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.Domain;

namespace SvnHub.Web.Pages.Admin;

[Authorize(Roles = PortalUserRoleExtensions.OwnerClaim)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class JenkinsModel(JenkinsService jenkins) : PageModel
{
    public IReadOnlyList<JenkinsConnection> Servers { get; private set; } = [];

    [BindProperty]
    public Guid? ServerId { get; set; }

    [BindProperty]
    public string? BaseUrl { get; set; }

    [BindProperty]
    public string? UserName { get; set; }

    [TempData]
    public string? Success { get; set; }

    public string? Error { get; private set; }

    public IActionResult OnGet(Guid? id, bool add = false)
    {
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        if (!ModelState.IsValid) return BadRequest();

        Servers = jenkins.List(actor);
        if (add || (id == null && Servers.Count == 0)) return Page();

        var current = id == null ? Servers[0] : Servers.FirstOrDefault(s => s.Id == id);
        if (current == null) return NotFound();
        ServerId = current.Id;
        BaseUrl = current.BaseUrl;
        UserName = current.UserName;
        return Page();
    }

    public async Task<IActionResult> OnPostTestAsync([FromForm] string? apiToken, CancellationToken cancellationToken)
    {
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        if (!ModelState.IsValid) return BadRequest();

        var result = await jenkins.TestAsync(actor, ServerId, BaseUrl ?? "", UserName ?? "", apiToken, cancellationToken);
        return new JsonResult(result);
    }

    public IActionResult OnPostSave([FromForm] string? apiToken)
    {
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        if (!ModelState.IsValid) return BadRequest();

        var result = jenkins.Save(actor, ServerId, BaseUrl ?? "", UserName ?? "", apiToken);
        if (!result.Success)
        {
            Error = result.Error;
            Servers = jenkins.List(actor);
            return Page();
        }

        Success = "Jenkins connection saved.";
        return RedirectToPage(new { id = result.Value });
    }

    public IActionResult OnPostRemove()
    {
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        if (!ModelState.IsValid || ServerId is not Guid id) return BadRequest();

        var result = jenkins.Remove(actor, id);
        if (!result.Success)
        {
            Error = result.Error;
            return OnGet(id);
        }
        Success = "Jenkins connection removed from SvnHub.";
        return RedirectToPage();
    }
}
