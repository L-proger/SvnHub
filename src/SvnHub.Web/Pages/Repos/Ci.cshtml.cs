using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CiModel(RepositoryCiService ci) : PageModel
{
    private Guid Actor { get; set; }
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

    public override void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid actor)
        {
            context.Result = Forbid();
            return;
        }
        if (RouteData.Values["repoName"] is not string repoName || ci.Get(actor, repoName) is not { } repo)
        {
            context.Result = NotFound();
            return;
        }
        if (HttpMethods.IsPost(Request.Method) && !repo.CanManage)
        {
            context.Result = Forbid();
            return;
        }
        Actor = actor;
        Repository = repo;
    }

    public async Task<IActionResult> OnGetStatusAsync(string root, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(root) || RepositoryBranches.RootOf(root) != root) return BadRequest();
        if (Repository.Projects.Count == 0) return new NoContentResult();
        var rows = await LoadBuildsAsync(cancellationToken, statusOnly: true);
        return new JsonResult(RepositoryCiStatus.For(root, rows));
    }

    private async Task<CiProjectRow[]> LoadBuildsAsync(CancellationToken cancellationToken, bool statusOnly = false)
    {
        var repo = Repository;
        var rows = new CiProjectRow[repo.Projects.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Length), options, async (i, ct) =>
        {
            var project = repo.Projects[i];
            var server = repo.Servers.FirstOrDefault(s => s.Id == project.ServerId);
            var url = server == null ? null : JenkinsPath.Item(new Uri(server.BaseUrl), project.FullName);
            var result = await ci.BuildsAsync(Actor, repo.Name, project.ServerId, project.FullName, ct, statusOnly);
            rows[i] = new(project, url, result.Value, result.Error);
        });
        return rows;
    }

    public async Task<IActionResult> OnGetAsync(string? mode, Guid? serverId, string? folder, string? source,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || mode is not (null or "link" or "copy" or "new") || !JenkinsPath.IsFolder(folder ?? "") ||
            source != null && (mode is not ("copy" or "link") || !JenkinsPath.IsProject(source))) return BadRequest();
        var repo = Repository;
        if (mode != null && !repo.CanManage) return Forbid();
        if (mode == null && (repo.Projects.Count > 0 || !repo.CanManage))
        {
            if (repo.Projects.Count > 0) Rows = await LoadBuildsAsync(cancellationToken);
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
            var preview = await ci.TemplateAsync(Actor, repo.Name, Server.Id, source, cancellationToken, configureExisting: Mode == "link");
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
        var browse = await ci.BrowseAsync(Actor, repo.Name, Server.Id, Folder, cancellationToken, purpose);
        Contents = browse.Value;
        Error ??= browse.Error;
        if (purpose is JenkinsFolderMode.Destination or JenkinsFolderMode.Setup &&
            Contents is { MissingPlugins: not { Length: > 0 } } && repo.CheckoutUrl != null)
        {
            // New and copied projects inherit access from the destination, not the template.
            var context = purpose == JenkinsFolderMode.Setup ? source! : Folder;
            SvnCredentials = await ci.SvnCredentialsAsync(Actor, repo.Name, Server.Id, context, cancellationToken);
        }
        return Page();
    }

    public async Task<IActionResult> OnPostConfigureAsync([FromForm] Guid serverId, [FromForm] string source,
        [FromForm] string checkoutUrl, [FromForm] string fingerprint, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || !JenkinsPath.IsProject(source)) return BadRequest();
        var pipeline = new JenkinsPipeline(JenkinsPath.Parent(source), source.Split('/')[^1], checkoutUrl,
            CredentialsId?.Trim(), Includes?.Trim() ?? "", Fingerprint: fingerprint, ConfigureExisting: true);
        return await SubmitAsync(serverId, pipeline, "link", source, cancellationToken);
    }

    public async Task<IActionResult> OnPostCreateAsync([FromForm] Guid serverId, [FromForm] string? folder,
        [FromForm] string checkoutUrl, [FromForm] string? source, [FromForm] string? fingerprint, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || (source == null) != (fingerprint == null)) return BadRequest();
        var pipeline = new JenkinsPipeline(folder ?? "", ProjectName?.Trim() ?? "", checkoutUrl,
            Anonymous ? "" : CredentialsId?.Trim(), Includes?.Trim() ?? "", source, fingerprint);
        return await SubmitAsync(serverId, pipeline, source == null ? "new" : "copy", source, cancellationToken);
    }

    private async Task<IActionResult> SubmitAsync(Guid serverId, JenkinsPipeline pipeline,
        string mode, string? source, CancellationToken cancellationToken)
    {
        var result = await ci.CreateAsync(Actor, Repository.Name, serverId, pipeline, cancellationToken);
        if (result.Success) return Finish(result);
        if (ci.Get(Actor, Repository.Name) is not { CanManage: true } current) return Forbid();
        Repository = current;
        if (current.Projects.Any(p => p.ServerId == serverId && p.FullName == pipeline.FullName))
            return Finish(result);
        var page = await OnGetAsync(mode, serverId, pipeline.Folder, source, cancellationToken);
        Error = result.Error;
        return page;
    }

    public async Task<IActionResult> OnPostLinkAsync([FromForm] Guid serverId, [FromForm] string fullName,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return BadRequest();
        var result = await ci.LinkAsync(Actor, Repository.Name, serverId, fullName, cancellationToken);
        if (result.Success) return Finish(result);
        Warning = result.Error;
        return RedirectToPage(new { repoName = Repository.Name, mode = "link", serverId, folder = JenkinsPath.Parent(fullName) });
    }

    public async Task<IActionResult> OnPostScanAsync([FromForm] Guid serverId, [FromForm] string fullName,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return BadRequest();
        return Finish(await ci.ScanAsync(Actor, Repository.Name, serverId, fullName, cancellationToken));
    }

    public IActionResult OnPostUnlink([FromForm] Guid serverId, [FromForm] string fullName)
    {
        if (!ModelState.IsValid) return BadRequest();
        var result = ci.Unlink(Actor, Repository.Name, serverId, fullName);
        if (result.Success) Notice = "Project unlinked. Jenkins was left unchanged.";
        else Warning = result.Error;
        return RedirectToPage(new { repoName = Repository.Name });
    }

    private IActionResult Finish(OperationResult<string> result)
    {
        Notice = result.Value;
        Warning = result.Error;
        return RedirectToPage(new { repoName = Repository.Name });
    }
}
