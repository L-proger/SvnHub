using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.App.Support;
using SvnHub.Domain;

namespace SvnHub.Web.Pages.Admin;

[Authorize(Roles = PortalUserRoleExtensions.OwnerClaim)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestFormLimits(ValueCountLimit = 10000)]
public sealed class JenkinsLinksModel(JenkinsService jenkins, RepositoryCiService ci) : PageModel
{
    public JenkinsConnection Server { get; private set; } = null!;
    public JenkinsLinkReport? Report { get; private set; }
    public string? Error { get; private set; }
    public bool Applied { get; private set; }
    [BindProperty] public string? Folder { get; set; }

    private Guid? LoadServer(Guid id)
    {
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor ||
            jenkins.List(actor).FirstOrDefault(s => s.Id == id) is not { } server) return null;
        Server = server;
        return actor;
    }

    public IActionResult OnGet(Guid id) => LoadServer(id) == null ? NotFound() : Page();

    public Task<IActionResult> OnPostPreviewAsync([FromRoute] Guid id, CancellationToken ct) => RunAsync(id, null, ct);

    public Task<IActionResult> OnPostLinkAsync([FromRoute] Guid id, [FromForm] string[] selected, CancellationToken ct) =>
        RunAsync(id, selected, ct);

    private async Task<IActionResult> RunAsync(Guid id, string[]? selected, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest();
        if (LoadServer(id) is not Guid actor) return NotFound();
        var folder = Folder?.Trim().Trim('/') ?? "";
        if (!JenkinsPath.IsFolder(folder))
        {
            Error = "Enter a Jenkins folder path such as Team/Hardware or leave it blank for the root.";
            return Page();
        }

        OperationResult<JenkinsLinkReport> result;
        if (selected == null)
        {
            result = await ci.PreviewLinksAsync(actor, id, folder, ct);
        }
        else
        {
            var projects = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in selected)
            {
                var parts = value.Split('/', 2);
                if (parts.Length != 2 || !Guid.TryParse(parts[0], out var repo) ||
                    folder.Length > 0 && !parts[1].StartsWith(folder + "/", StringComparison.Ordinal) ||
                    !projects.TryAdd(parts[1], repo)) return BadRequest();
            }
            result = await ci.LinkSelectedAsync(actor, id, projects, ct);
            Applied = result.Success;
        }
        Report = result.Value;
        Error = result.Error;
        return Page();
    }
}
