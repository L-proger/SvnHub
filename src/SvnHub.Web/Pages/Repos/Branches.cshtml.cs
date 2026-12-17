using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BranchesModel(RepositoryService repositories, RepositoryManagementService management,
    AccessService access, SettingsService settings, ISvnLookClient svn, ISvnRepositoryWriter writer,
    RepositoryExternalTargetIndexService externals, ILogger<BranchesModel> logger) : PageModel
{
    private const int PageSize = 40;
    public BranchNavigation Navigation { get; private set; } = null!;
    public bool CanOpenSettings { get; private set; }
    public bool Tags { get; private set; }
    public string Query { get; private set; } = "";
    public int CurrentPage { get; private set; }
    public int Pages { get; private set; }
    public List<Row> Rows { get; } = [];

    public sealed record Row(RepositoryBranch Branch, long LastChanged, SvnRevisionInfo Info,
        SvnCopySource? Origin, string? CheckoutUrl, bool CanDelete);

    public IActionResult OnGet(string repoName, bool tags, long? rev, string? q, bool sourcesOnly, int p = 1,
        CancellationToken cancellationToken = default)
    {
        if (!ModelState.IsValid || rev <= 0) return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid userId) return Forbid();
        var repo = repositories.FindByName(repoName);
        if (repo is not { IsAvailable: true }) return NotFound();
        var permissions = access.CreateEvaluationContext(userId);
        if (!RepositoryBranches.CanBrowse(repo.Id, permissions)) return Forbid();
        using var reader = svn.OpenRevision(repo.LocalPath, rev, cancellationToken);
        if (rev > reader.YoungestRevision) return BadRequest();
        var navigation = BranchNavigation.Load(reader, repo, permissions, "/", rev);
        if (navigation == null) return NotFound();
        if (sourcesOnly)
            return new JsonResult(navigation.Catalog.Items.Where(i => i.CanCopy).Select(i => i.Path));
        Navigation = navigation;
        CanOpenSettings = management.CanAdminRepository(userId, repo.Id);
        Tags = tags;
        Query = q?.Trim() ?? "";
        var matches = navigation.Catalog.Items.Where(i => i.IsTag == tags &&
            i.Name.Contains(Query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Pages = Math.Max(1, (matches.Length + PageSize - 1) / PageSize);
        CurrentPage = Math.Clamp(p, 1, Pages);
        var baseUrl = settings.GetEffectiveSvnBaseUrl();
        var metadata = new Dictionary<long, SvnRevisionInfo>();
        foreach (var item in matches.Skip((CurrentPage - 1) * PageSize).Take(PageSize))
        {
            var last = reader.LastChangedRevision(item.Path);
            if (!metadata.TryGetValue(last, out var info)) metadata[last] = info = reader.Info(last);
            var origin = reader.CopySource(item.Path);
            if (origin != null && permissions.GetAccess(repo.Id, origin.Path) < AccessLevel.Read) origin = null;
            Rows.Add(new(item, last, info, origin, SvnCheckoutUrl.Build(baseUrl, repo.Name, item.Path),
                rev == null && !item.IsTrunk && permissions.CanWriteSubtree(repo.Id, item.Path)));
        }
        return Page();
    }

    public IActionResult OnGetSwitch(string repoName, string target, string? from, long? rev, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || rev <= 0 || string.IsNullOrEmpty(target) || RepositoryBranches.RootOf(target) != target)
            return BadRequest();
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid userId) return Forbid();
        var repo = repositories.FindByName(repoName);
        if (repo is not { IsAvailable: true }) return NotFound();
        var permissions = access.CreateEvaluationContext(userId);
        bool CanRead(string path) => permissions.GetAccess(repo.Id, path) >= AccessLevel.Read;
        if (!CanRead(target)) return Forbid();
        using var reader = svn.OpenRevision(repo.LocalPath, rev, cancellationToken);
        if (rev > reader.YoungestRevision) return BadRequest();
        if (!RepositoryBranches.IsStandard(reader) || reader.GetEntry(target)?.IsDirectory != true) return NotFound();
        var path = target;
        var page = "/Repos/Tree";
        if (from != null && RepositoryBranches.RootOf(from) is string root && from != root)
        {
            var suffix = from[root.Length..];
            if (suffix.Contains('\\') || suffix.Any(char.IsControl) ||
                suffix[1..].Split('/').Any(part => part is "" or "." or "..")) return BadRequest();
            var candidate = target + suffix;
            if (CanRead(candidate) && reader.GetEntry(candidate) is { } entry)
            {
                path = candidate;
                if (!entry.IsDirectory) page = "/Repos/File";
            }
            else
            {
                TempData["BranchNotice"] = "That path is unavailable here. Showing the top folder instead.";
            }
        }
        return RedirectToPage(page, new { repoName, path = RepositoryPath.ToRouteValue(path), rev });
    }

    public async Task<IActionResult> OnPostCreateAsync(string repoName, string source, long? revision,
        string mode, string kind, string name, string message, bool switchToCopy, bool pinExternals, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || string.IsNullOrWhiteSpace(source) || kind is not ("branch" or "tag") ||
            mode != (revision.HasValue ? "specific" : "head") ||
            string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(message))
            return BadRequest("Check the source, revision, name and commit message.");
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid userId ||
            string.IsNullOrWhiteSpace(User.Identity?.Name)) return Forbid();
        var repo = repositories.FindByName(repoName);
        if (repo is not { IsAvailable: true }) return NotFound();
        try
        {
            var target = await RepositoryBranches.CreateAsync(svn, writer, repo, access.CreateEvaluationContext(userId),
                User.Identity.Name, source, revision, kind == "tag", name, message,
                pinExternals && kind == "tag" ? externals.CreateResolutionContext() : null, cancellationToken);
            TempData["BranchNotice"] = $"Created {target}.";
            var url = switchToCopy
                ? Url.Page("/Repos/Tree", new { repoName, path = RepositoryPath.ToRouteValue(target) })
                : Url.Page("/Repos/Branches", new { repoName, tags = kind == "tag" });
            return new JsonResult(new { url });
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, "You need read access to the full source and write access to the destination.");
        }
        catch (ArgumentException ex) { return BadRequest(ex.Message); }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Could not create {Kind} in {Repository}", kind, repo.Name);
            return StatusCode(409, "SVN could not complete the copy. Refresh the repository and check the server log.");
        }
    }
}
