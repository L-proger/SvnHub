using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[Authorize(Roles = PortalUserRoleExtensions.RepoCiClaim)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CiModel(RepositoryCiService ci) : PageModel
{
    public RepositoryCi Repository { get; private set; } = null!;
    public CiProjectRow[] Rows { get; private set; } = [];
    public bool CanManageConnections => User.IsInRole(PortalUserRoleExtensions.OwnerClaim);
    public IReadOnlyList<CiServer> Servers => Repository.Servers;
    public CiServer? Server { get; private set; }
    public string? Mode { get; private set; }
    public string Folder { get; private set; } = "";
    public string? Source { get; private set; }
    public JenkinsTemplate? Template { get; private set; }
    public JenkinsFolder? Contents { get; private set; }
    public OperationResult<JenkinsCredential[]>? SvnCredentials { get; private set; }
    public string? Error { get; private set; }

    [BindProperty] public string? ProjectName { get; set; }
    [BindProperty] public string? CredentialsId { get; set; }
    [BindProperty] public bool Anonymous { get; set; }
    [BindProperty] public string? Includes { get; set; } = JenkinsPipeline.DefaultIncludes;
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Warning { get; set; }

    public async Task<IActionResult> OnGetStatusAsync(string repoName, string root, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(root) || RepositoryBranches.RootOf(root) != root) return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        if (ci.Get(actor, repoName) is not { } repo) return NotFound();
        if (repo.Projects.Count == 0) return new NoContentResult();
        var rows = await LoadBuildsAsync(actor, repo, cancellationToken, statusOnly: true);
        return new JsonResult(RepositoryCiStatus.For(root, rows));
    }

    private async Task<CiProjectRow[]> LoadBuildsAsync(Guid actor, RepositoryCi repo, CancellationToken cancellationToken,
        bool statusOnly = false)
    {
        var rows = new CiProjectRow[repo.Projects.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Length), options, async (i, ct) =>
        {
            var project = repo.Projects[i];
            var server = repo.Servers.FirstOrDefault(s => s.Id == project.ServerId);
            var url = server == null ? null : JenkinsPath.Item(new Uri(server.BaseUrl), project.FullName);
            var result = await ci.BuildsAsync(actor, repo.Name, project.ServerId, project.FullName, ct, statusOnly);
            rows[i] = new(project, url, result.Value, result.Error);
        });
        return rows;
    }

    public async Task<IActionResult> OnGetAsync(string repoName, string? mode, Guid? serverId, string? folder, string? source,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || mode is not (null or "link" or "copy" or "new") || !JenkinsPath.IsFolder(folder ?? "") ||
            source != null && (mode is not ("copy" or "link") || !JenkinsPath.IsProject(source))) return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        if (ci.Get(actor, repoName) is not { } repo) return NotFound();
        Repository = repo;
        if (mode == null && repo.Projects.Count > 0)
        {
            Rows = await LoadBuildsAsync(actor, repo, cancellationToken);
            return Page();
        }

        Mode = mode ?? "link";
        if (Servers.Count == 0) return Page();
        Server = serverId == null ? Servers[0] : Servers.FirstOrDefault(s => s.Id == serverId);
        if (Server == null) return NotFound();
        Folder = folder ?? "";
        Source = source;
        if (source != null)
        {
            if (Mode == "link") Folder = JenkinsPath.Parent(source);
            var preview = await ci.TemplateAsync(actor, repoName, Server.Id, source, cancellationToken, configureExisting: Mode == "link");
            if (preview.Value == null)
            {
                Error = preview.Error;
                Source = null;
            }
            Template = preview.Value;
        }
        ProjectName ??= repo.Name;
        var purpose = Mode == "link" && Template != null ? JenkinsFolderMode.Setup :
            Mode == "new" || Template != null ? JenkinsFolderMode.Destination :
            Mode == "copy" ? JenkinsFolderMode.Copy : JenkinsFolderMode.Link;
        var browse = await ci.BrowseAsync(actor, repoName, Server.Id, Folder, cancellationToken, purpose);
        Contents = browse.Value;
        Error ??= browse.Error;
        if (purpose is JenkinsFolderMode.Destination or JenkinsFolderMode.Setup &&
            Contents is { MissingPlugins: not { Length: > 0 } } && repo.CheckoutUrl != null)
        {
            // New and copied projects inherit access from the destination, not the template.
            var context = purpose == JenkinsFolderMode.Setup ? source! : Folder;
            SvnCredentials = await ci.SvnCredentialsAsync(actor, repoName, Server.Id, context, cancellationToken);
        }
        return Page();
    }

    public async Task<IActionResult> OnPostConfigureAsync(string repoName, [FromForm] Guid serverId, [FromForm] string source,
        [FromForm] string checkoutUrl, [FromForm] string fingerprint, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || !JenkinsPath.IsProject(source)) return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        var pipeline = new JenkinsPipeline(JenkinsPath.Parent(source), source.Split('/')[^1], checkoutUrl,
            CredentialsId?.Trim(), Includes?.Trim() ?? "", Fingerprint: fingerprint, ConfigureExisting: true);
        return await SubmitAsync(actor, repoName, serverId, pipeline, "link", source, cancellationToken);
    }

    public async Task<IActionResult> OnPostCreateAsync(string repoName, [FromForm] Guid serverId, [FromForm] string? folder,
        [FromForm] string checkoutUrl, [FromForm] string? source, [FromForm] string? fingerprint, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || (source == null) != (fingerprint == null)) return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        var pipeline = new JenkinsPipeline(folder ?? "", ProjectName?.Trim() ?? "", checkoutUrl,
            Anonymous ? "" : CredentialsId?.Trim(), Includes?.Trim() ?? "", source, fingerprint);
        return await SubmitAsync(actor, repoName, serverId, pipeline, source == null ? "new" : "copy", source, cancellationToken);
    }

    private async Task<IActionResult> SubmitAsync(Guid actor, string repoName, Guid serverId, JenkinsPipeline pipeline,
        string mode, string? source, CancellationToken cancellationToken)
    {
        var result = await ci.CreateAsync(actor, repoName, serverId, pipeline, cancellationToken);
        if (result.Success || ci.Get(actor, repoName)?.Projects.Any(p => p.ServerId == serverId && p.FullName == pipeline.FullName) == true)
            return Finish(repoName, result);
        var page = await OnGetAsync(repoName, mode, serverId, pipeline.Folder, source, cancellationToken);
        Error = result.Error;
        return page;
    }

    public async Task<IActionResult> OnPostLinkAsync(string repoName, [FromForm] Guid serverId, [FromForm] string fullName,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        var result = await ci.LinkAsync(actor, repoName, serverId, fullName, cancellationToken);
        if (result.Success) return Finish(repoName, result);
        Warning = result.Error;
        return RedirectToPage(new { repoName, mode = "link", serverId, folder = JenkinsPath.Parent(fullName) });
    }

    public async Task<IActionResult> OnPostScanAsync(string repoName, [FromForm] Guid serverId, [FromForm] string fullName,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        return Finish(repoName, await ci.ScanAsync(actor, repoName, serverId, fullName, cancellationToken));
    }

    public IActionResult OnPostUnlink(string repoName, [FromForm] Guid serverId, [FromForm] string fullName)
    {
        if (!ModelState.IsValid) return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor) return Forbid();
        var result = ci.Unlink(actor, repoName, serverId, fullName);
        if (result.Success) Notice = "Project unlinked. Jenkins was left unchanged.";
        else Warning = result.Error;
        return RedirectToPage(new { repoName });
    }

    private IActionResult Finish(string repoName, OperationResult<string> result)
    {
        Notice = result.Value;
        Warning = result.Error;
        return RedirectToPage(new { repoName });
    }
}
