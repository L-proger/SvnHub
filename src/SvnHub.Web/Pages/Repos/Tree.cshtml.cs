using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.App.Configuration;
using SvnHub.Domain;
using SvnHub.Web.Support;
using Microsoft.AspNetCore.Http;

namespace SvnHub.Web.Pages.Repos;

[Authorize]
public sealed class TreeModel : PageModel
{
    private static readonly string[] ReadmeFileNames =
    [
        "README",
        "README.md",
        "README.mkd",
        "README.markdown",
        "README.txt",
        "README.rst",
        "README.adoc",
        "README.asciidoc",
    ];

    private readonly RepositoryService _repos;
    private readonly RepositoryManagementService _management;
    private readonly AccessService _access;
    private readonly ISvnLookClient _svnlook;
    private readonly ISvnRepositoryWriter _svnWriter;
    private readonly SettingsService _settings;
    private readonly SvnHubOptions _options;
    private readonly RepositoryExternalReferenceService _externalReferences;

    public TreeModel(
        RepositoryService repos,
        RepositoryManagementService management,
        AccessService access,
        ISvnLookClient svnlook,
        ISvnRepositoryWriter svnWriter,
        SettingsService settings,
        SvnHubOptions options,
        RepositoryExternalReferenceService externalReferences)
    {
        _repos = repos;
        _management = management;
        _access = access;
        _svnlook = svnlook;
        _svnWriter = svnWriter;
        _settings = settings;
        _options = options;
        _externalReferences = externalReferences;
    }

    public string RepoName { get; private set; } = "";
    public string Path { get; private set; } = "/";
    public string ParentPath { get; private set; } = "/";
    public long HeadRevision { get; private set; }
    public long Revision { get; private set; }
    public long? ViewRevision { get; private set; }
    public IReadOnlyList<string> Labels { get; private set; } = [];
    public IReadOnlyList<SvnTreeEntry> Entries { get; private set; } = [];
    public IReadOnlyList<TreeRow> Rows { get; private set; } = [];
    public ISet<string> DeletablePaths { get; private set; } = new HashSet<string>(StringComparer.Ordinal);
    public ISet<string> ZipPaths { get; private set; } = new HashSet<string>(StringComparer.Ordinal);
    public bool CanWriteHere { get; private set; }
    public bool CanDownloadZip { get; private set; }
    public bool CanWriteActions { get; private set; }
    public bool CanOpenSettings { get; private set; }
    public int DirectoryCount { get; private set; }
    public int FileCount { get; private set; }
    public int ExternalCount { get; private set; }
    public int IncomingRepositoryCount { get; private set; }
    public int IncomingReferenceCount { get; private set; }
    public string? Error { get; private set; }
    public bool HasReadme { get; private set; }
    public string ReadmeHtml { get; private set; } = "";
    public string ReadmePath { get; private set; } = "";
    public bool CanEditReadme { get; private set; }
    public string SvnBaseUrl { get; private set; } = "";

    public string? GetCheckoutUrl(string entryPath) => SvnCheckoutUrl.Build(SvnBaseUrl, RepoName, entryPath);

    [TempData]
    public string? Message { get; set; }

    [TempData]
    public string? FlashError { get; set; }

    public async Task<IActionResult> OnGetAsync(
        string repoName,
        string? path,
        long? rev,
        bool defaultPath = false,
        CancellationToken cancellationToken = default)
    {
        RepoName = repoName;
        Path = Normalize(path);
        ParentPath = GetParent(Path);
        SvnBaseUrl = _settings.GetEffectiveSvnBaseUrl();
        ViewRevision = rev;

        var userId = AccessService.GetUserIdFromClaimsPrincipal(User);
        if (userId is null)
        {
            return Forbid();
        }

        var repo = _repos.FindByName(repoName);
        if (repo is null || repo.IsArchived)
        {
            return NotFound();
        }

        Labels = RepositoryLabels.Normalize(repo.Labels);

        var permissions = _access.CreateEvaluationContext(userId.Value);
        var folderAccess = permissions.GetAccess(repo.Id, Path);
        if (folderAccess < AccessLevel.Read)
        {
            return Forbid();
        }

        CanOpenSettings = _management.CanAdminRepository(userId.Value, repo.Id);
        CanWriteHere = folderAccess >= AccessLevel.Write;
        CanDownloadZip = permissions.CanReadSubtree(repo.Id, Path);
        CanWriteActions = CanWriteHere && rev is null;

        try
        {
            HeadRevision = await _svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
            Revision = ResolveRevision(rev, HeadRevision);
            var children = await _svnlook.ListTreeAsync(repo.LocalPath, Path, Revision, cancellationToken);
            Entries = children.Where(e => permissions.GetAccess(repo.Id, e.Path) >= AccessLevel.Read).ToArray();
            if (defaultPath && Path == "/")
            {
                var trunkPath = GetDefaultTrunkPath(Entries);
                if (trunkPath is not null)
                {
                    return rev is null
                        ? RedirectToPage(new { repoName, path = RoutePath(trunkPath) })
                        : RedirectToPage(new { repoName, path = RoutePath(trunkPath), rev });
                }
            }

            await LoadIncomingSummaryAsync(repo.Id, userId.Value, cancellationToken);

            DirectoryCount = Entries.Count(e => e.IsDirectory);
            FileCount = Entries.Count(e => !e.IsDirectory);
            var entryRows = LoadRows(repo.LocalPath, Entries, Revision, cancellationToken);
            var externalRows = await LoadExternalRowsAsync(repo, Revision, permissions, cancellationToken);
            ExternalCount = externalRows.Count;
            Rows = MergeRows(entryRows, externalRows);

            DeletablePaths = CanWriteActions
                ? Entries
                    .Where(e => permissions.GetAccess(repo.Id, e.Path) >= AccessLevel.Write)
                    .Select(e => e.Path)
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

            ZipPaths = Entries
                .Where(e => e.IsDirectory && permissions.CanReadSubtree(repo.Id, e.Path))
                .Select(e => e.Path)
                .ToHashSet(StringComparer.Ordinal);

            var readme = Entries
                .Where(e => !e.IsDirectory && IsReadmeFileName(e.Name))
                .OrderBy(e => GetReadmePriority(e.Name))
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (readme is not null)
            {
                var maxPreviewBytes = _options.GetEffectiveMaxPreviewBytes();
                var readmeSize = await _svnlook.GetFileSizeAsync(repo.LocalPath, readme.Path, Revision, cancellationToken);
                if (readmeSize <= maxPreviewBytes)
                {
                    var readmeSniffBytes = await _svnlook.CatPrefixBytesAsync(
                        repo.LocalPath,
                        readme.Path,
                        Revision,
                        RepositoryFileClassifier.SniffByteCount,
                        cancellationToken);

                    if (!RepositoryFileClassifier.LooksBinary(readmeSniffBytes))
                    {
                        var readmeBytes = readmeSize <= readmeSniffBytes.Length
                            ? readmeSniffBytes
                            : await _svnlook.CatBytesAsync(repo.LocalPath, readme.Path, Revision, cancellationToken);

                        var readmeText = RepositoryFileClassifier.DecodeText(readmeBytes);
                        if (readmeText.Length > 200_000)
                        {
                            readmeText = readmeText[..200_000];
                        }

                        ReadmeHtml = MarkdownRenderer.Render(readmeText, repoName, readme.Path, rev);
                        ReadmePath = readme.Path;
                        HasReadme = true;
                        CanEditReadme = CanWriteActions && permissions.GetAccess(repo.Id, readme.Path) >= AccessLevel.Write;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            DirectoryCount = 0;
            FileCount = 0;
            ExternalCount = 0;
        }

        return Page();
    }

    public async Task<IActionResult> OnGetFilePathsAsync(string repoName, string? path, long rev, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid userId)
        {
            return Forbid();
        }

        var repo = _repos.FindByName(repoName);
        if (repo is null || !repo.IsAvailable)
        {
            return NotFound();
        }

        var access = _access.CreateEvaluationContext(userId);
        var folder = Normalize(path);
        if (access.GetAccess(repo.Id, folder) < AccessLevel.Read)
        {
            return Forbid();
        }

        if (!ModelState.IsValid || rev <= 0 || rev > await _svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken))
        {
            return BadRequest();
        }

        var timer = Stopwatch.StartNew();
        var entries = await _svnlook.ListTreeRecursiveAsync(repo.LocalPath, folder, rev, cancellationToken);
        var enumerationMs = timer.ElapsedMilliseconds;
        var paths = new List<string>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.IsDirectory && access.GetAccess(repo.Id, entry.Path) >= AccessLevel.Read)
            {
                paths.Add(entry.Path.TrimStart('/'));
            }
        }

        Response.Headers["Server-Timing"] = $"svn_tree;dur={enumerationMs}, permissions;dur={timer.ElapsedMilliseconds - enumerationMs}";
        return new JsonResult(paths);
    }

    private async Task LoadIncomingSummaryAsync(
        Guid repositoryId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        try
        {
            var summary = await _externalReferences.GetIncomingSummaryAsync(
                userId,
                repositoryId,
                cancellationToken);
            IncomingRepositoryCount = summary.RepositoryCount;
            IncomingReferenceCount = summary.ReferenceCount;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            IncomingRepositoryCount = 0;
            IncomingReferenceCount = 0;
        }
    }

    private static bool IsReadmeFileName(string name) =>
        ReadmeFileNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));

    private static int GetReadmePriority(string name)
    {
        // Prefer Markdown first (common default), then plain README, then others.
        if (string.Equals(name, "README.md", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "README.markdown", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "README.mkd", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(name, "README", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 2;
    }

    private static string? GetDefaultTrunkPath(IReadOnlyList<SvnTreeEntry> entries)
    {
        if (entries.Count == 0 || entries.Any(e => !e.IsDirectory))
        {
            return null;
        }

        var allowedRootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "trunk",
            "branches",
            "tags",
        };

        if (entries.Any(e => !allowedRootNames.Contains(e.Name)))
        {
            return null;
        }

        var trunk = entries.FirstOrDefault(e => string.Equals(e.Name, "trunk", StringComparison.OrdinalIgnoreCase));
        if (trunk is null)
        {
            return null;
        }

        var normalizedPath = Normalize(trunk.Path);
        return normalizedPath == "/" ? "/trunk" : normalizedPath;
    }

    private IReadOnlyList<TreeRow> LoadRows(
        string repoLocalPath,
        IReadOnlyList<SvnTreeEntry> entries,
        long headRevision,
        CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return Array.Empty<TreeRow>();
        }

        using var reader = _svnlook.OpenRevision(repoLocalPath, headRevision, cancellationToken);
        var metadata = new Dictionary<long, SvnRevisionInfo>();
        var now = DateTimeOffset.UtcNow;
        return entries.Select(entry =>
        {
            long? lastRev = null;
            try
            {
                lastRev = reader.LastChangedRevision(entry.Path);
                if (!metadata.TryGetValue(lastRev.Value, out var info))
                    metadata[lastRev.Value] = info = reader.Info(lastRev.Value);
                return new TreeRow(entry, CommitMessageFormatter.FirstLine(info.Log),
                    string.IsNullOrWhiteSpace(info.Author) ? null : info.Author,
                    IndexModel.FormatUpdatedAgo(info.Date, now), info.Date, lastRev.Value);
            }
            catch (InvalidOperationException)
            {
                return new TreeRow(entry, null, null, null, null, lastRev);
            }
        }).ToArray();
    }

    private async Task<IReadOnlyList<TreeRow>> LoadExternalRowsAsync(
        Repository repo,
        long revision,
        RepositoryAccessEvaluator.EvaluationContext permissions,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SvnProperty> properties;
        try
        {
            properties = await _svnlook.GetPropertiesAsync(repo.LocalPath, Path, revision, cancellationToken);
        }
        catch
        {
            return Array.Empty<TreeRow>();
        }

        var externalsProperty = properties.FirstOrDefault(p =>
            string.Equals(p.Name, "svn:externals", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(externalsProperty?.Value))
        {
            return Array.Empty<TreeRow>();
        }

        var knownRepositories = _repos.List();
        var rows = new List<TreeRow>();
        foreach (var external in SvnExternalDefinitionParser.Parse(Path, externalsProperty.Value))
        {
            var link = TryBuildExternalLink(repo.Name, Path, knownRepositories, external, SvnBaseUrl);
            if (link is null)
            {
                continue;
            }

            var virtualPath = external.ResolvedPath ?? CombineRepoPath(Path, link.DisplayName);
            if (permissions.GetAccess(repo.Id, virtualPath) < AccessLevel.Read) continue;
            if (link.IsInternal)
            {
                var target = knownRepositories.FirstOrDefault(r => string.Equals(r.Name, link.TargetRepoName, StringComparison.OrdinalIgnoreCase));
                if (target == null || permissions.GetAccess(target.Id, link.TargetPath!) < AccessLevel.Read) continue;
            }
            var virtualEntry = new SvnTreeEntry("@" + link.DisplayName, virtualPath, true);
            var targetLabel = link.IsInternal
                ? $"{link.TargetRepoName}{(link.TargetPath == "/" ? "" : link.TargetPath)}"
                : link.ExternalHref ?? external.Url ?? external.RawDefinition;
            rows.Add(new TreeRow(
                virtualEntry,
                targetLabel,
                "svn:externals",
                null,
                null,
                link.Revision,
                link));
        }

        return rows
            .OrderBy(r => r.ExternalLink?.DisplayName ?? r.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static TreeExternalLink? TryBuildExternalLink(
        string currentRepoName,
        string currentPath,
        IReadOnlyList<Repository> repositories,
        SvnExternalDefinition external,
        string? svnBaseUrl)
    {
        var displayName = GetExternalDisplayName(external);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return null;
        }

        var revision = RepositoryExternalUrls.TryParseRevision(external.Revision) ?? RepositoryExternalUrls.TryParseRevision(external.PegRevision);
        if (!string.IsNullOrWhiteSpace(external.Url))
        {
            var target = RepositoryExternalUrls.ResolveExternalTarget(currentRepoName, repositories, external.Url);
            if (target is not null)
            {
                return new TreeExternalLink(
                    displayName,
                    target.Value.RepoName,
                    target.Value.Path,
                    null,
                    revision,
                    external.RawDefinition);
            }
        }

        return new TreeExternalLink(
            displayName,
            null,
            null,
            RepositoryExternalUrls.BuildExternalHref(svnBaseUrl, currentRepoName, currentPath, external.Url),
            revision,
            external.RawDefinition);
    }

    private static IReadOnlyList<TreeRow> MergeRows(
        IReadOnlyList<TreeRow> entryRows,
        IReadOnlyList<TreeRow> externalRows)
    {
        if (externalRows.Count == 0)
        {
            return entryRows;
        }

        if (entryRows.Count == 0)
        {
            return externalRows;
        }

        var rows = new List<TreeRow>(externalRows.Count + entryRows.Count);
        rows.AddRange(externalRows);
        rows.AddRange(entryRows);
        return rows;
    }

    private static string GetLastPathSegment(string path)
    {
        var normalized = path.Trim().Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0)
        {
            return "";
        }

        var slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized[(slash + 1)..] : normalized;
    }

    private static string GetExternalDisplayName(SvnExternalDefinition external)
    {
        if (!string.IsNullOrWhiteSpace(external.TargetPath))
        {
            return GetLastPathSegment(external.TargetPath);
        }

        if (!string.IsNullOrWhiteSpace(external.Url))
        {
            return GetLastPathSegment(external.Url);
        }

        return GetLastPathSegment(external.RawDefinition);
    }

    private static string CombineRepoPath(string baseDir, string rel)
    {
        if (baseDir == "/")
        {
            return "/" + rel.TrimStart('/');
        }

        return baseDir.TrimEnd('/') + "/" + rel.TrimStart('/');
    }

    public async Task<IActionResult> OnPostDeleteEntryAsync(
        string repoName,
        string? path,
        string targetPath,
        string commitMessage,
        CancellationToken cancellationToken)
    {
        RepoName = repoName;
        Path = Normalize(path);
        ParentPath = GetParent(Path);

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            FlashError = "Invalid path.";
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        var normalizedTarget = Normalize(targetPath);
        if (normalizedTarget == "/")
        {
            FlashError = "Refusing to delete repository root.";
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        var userId = AccessService.GetUserIdFromClaimsPrincipal(User);
        if (userId is null)
        {
            return Forbid();
        }

        var repo = _repos.FindByName(repoName);
        if (repo is null || repo.IsArchived)
        {
            return NotFound();
        }

        if (_access.GetAccess(userId.Value, repo.Id, normalizedTarget) < AccessLevel.Write)
        {
            return Forbid();
        }

        var message = (commitMessage ?? "").Trim();
        if (string.IsNullOrWhiteSpace(message))
        {
            FlashError = "Commit message is required.";
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        try
        {
            await _svnWriter.DeleteAsync(repo.LocalPath, normalizedTarget, message, User?.Identity?.Name, cancellationToken);
        }
        catch (Exception ex)
        {
            FlashError = ex.Message;
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        Message = $"Deleted {System.IO.Path.GetFileName(normalizedTarget)}";
        return RedirectToPage(new { repoName, path = RoutePath(Path) });
    }

    public async Task<IActionResult> OnPostUploadAsync(
        string repoName,
        string? path,
        string mode,
        List<IFormFile> files,
        string commitMessage,
        CancellationToken cancellationToken)
    {
        RepoName = repoName;
        Path = Normalize(path);
        ParentPath = GetParent(Path);
        SvnBaseUrl = _settings.GetEffectiveSvnBaseUrl();

        if (files is null || files.Count == 0)
        {
            FlashError = "Select at least one file to upload.";
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        if (string.IsNullOrWhiteSpace(commitMessage))
        {
            FlashError = "Commit message is required.";
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        var userId = AccessService.GetUserIdFromClaimsPrincipal(User);
        if (userId is null)
        {
            return Forbid();
        }

        var repo = _repos.FindByName(repoName);
        if (repo is null || repo.IsArchived)
        {
            return NotFound();
        }

        if (_access.GetAccess(userId.Value, repo.Id, Path) < AccessLevel.Write)
        {
            return Forbid();
        }

        long rev;
        try
        {
            rev = await _svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
        }
        catch (Exception ex)
        {
            FlashError = ex.Message;
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        var maxUploadBytes = _settings.GetEffectiveMaxUploadBytes();

        var totalBytes = files.Sum(f => (long)f.Length);
        if (totalBytes > maxUploadBytes)
        {
            FlashError = $"Upload is too large (>{maxUploadBytes} bytes).";
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        foreach (var f in files)
        {
            if (f.Length > maxUploadBytes)
            {
                FlashError = $"File '{System.IO.Path.GetFileName(f.FileName)}' is too large (>{maxUploadBytes} bytes).";
                return RedirectToPage(new { repoName, path = RoutePath(Path) });
            }
        }

        var normalizedMode = (mode ?? "").Trim().ToLowerInvariant();
        if (normalizedMode is not ("files" or "folder"))
        {
            FlashError = "Invalid upload mode.";
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        static string NormalizeUploadPath(string raw, bool allowSubdirs)
        {
            var p = (raw ?? "").Replace('\\', '/').Trim();
            p = p.TrimStart('/');

            if (!allowSubdirs)
            {
                return System.IO.Path.GetFileName(p);
            }

            while (p.Contains("//", StringComparison.Ordinal))
            {
                p = p.Replace("//", "/", StringComparison.Ordinal);
            }

            if (p.Contains("../", StringComparison.Ordinal) || p.Contains("/..", StringComparison.Ordinal) || p.StartsWith("..", StringComparison.Ordinal))
            {
                return "";
            }

            if (p.Contains(':'))
            {
                return "";
            }

            return p;
        }

        static bool IsSafeSegment(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return false;
            }

            if (s.Contains('/') || s.Contains('\\'))
            {
                return false;
            }

            return !s.Contains("..", StringComparison.Ordinal);
        }

        static string CombineRepoPath(string baseDir, string rel)
        {
            if (string.IsNullOrWhiteSpace(rel))
            {
                return "";
            }

            if (baseDir == "/")
            {
                return "/" + rel.TrimStart('/');
            }

            return baseDir.TrimEnd('/') + "/" + rel.TrimStart('/');
        }

        var allowSubdirs = normalizedMode == "folder";
        var puts = new List<SvnPutFile>(files.Count);
        var dirsToCreate = new HashSet<string>(StringComparer.Ordinal);

        foreach (var f in files)
        {
            var relRaw = NormalizeUploadPath(f.FileName, allowSubdirs);
            if (string.IsNullOrWhiteSpace(relRaw))
            {
                FlashError = $"Invalid upload path: {f.FileName}";
                return RedirectToPage(new { repoName, path = RoutePath(Path) });
            }

            var segments = relRaw.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0)
            {
                FlashError = $"Invalid upload path: {f.FileName}";
                return RedirectToPage(new { repoName, path = RoutePath(Path) });
            }

            if (segments.Any(s => !IsSafeSegment(s)))
            {
                FlashError = $"Invalid upload path: {f.FileName}";
                return RedirectToPage(new { repoName, path = RoutePath(Path) });
            }

            // Accumulate directory creation requests for folder uploads.
            if (allowSubdirs && segments.Length > 1)
            {
                var cur = "";
                for (var i = 0; i < segments.Length - 1; i++)
                {
                    cur = cur.Length == 0 ? segments[i] : cur + "/" + segments[i];
                    var fullDir = CombineRepoPath(Path, cur);
                    dirsToCreate.Add(fullDir);
                }
            }

            var rel = string.Join("/", segments);
            var targetPath = CombineRepoPath(Path, rel);
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                FlashError = $"Invalid upload path: {f.FileName}";
                return RedirectToPage(new { repoName, path = RoutePath(Path) });
            }

            if (_access.GetAccess(userId.Value, repo.Id, targetPath) < AccessLevel.Write)
            {
                return Forbid();
            }

            await using var ms = new MemoryStream((int)Math.Min(f.Length, int.MaxValue));
            await f.CopyToAsync(ms, cancellationToken);
            puts.Add(new SvnPutFile(targetPath, ms.ToArray()));
        }

        // Decide which directories actually need creation, by checking existing entries per-parent (cached).
        var mkdirList = new List<string>();
        if (dirsToCreate.Count != 0)
        {
            var cache = new Dictionary<string, IReadOnlyList<SvnTreeEntry>>(StringComparer.Ordinal);

            async Task<IReadOnlyList<SvnTreeEntry>> GetChildrenAsync(string parent)
            {
                if (cache.TryGetValue(parent, out var existing))
                {
                    return existing;
                }

                try
                {
                    var list = await _svnlook.ListTreeAsync(repo.LocalPath, parent, rev, cancellationToken);
                    cache[parent] = list;
                    return list;
                }
                catch (Exception ex)
                {
                    // When uploading folders, we may need to probe children of a directory that does not exist yet.
                    // Treat "path not found" as an empty listing.
                    if (ex.Message.Contains("E160013", StringComparison.OrdinalIgnoreCase) ||
                        ex.Message.Contains("File not found", StringComparison.OrdinalIgnoreCase))
                    {
                        cache[parent] = Array.Empty<SvnTreeEntry>();
                        return cache[parent];
                    }

                    throw;
                }
            }

            foreach (var dir in dirsToCreate.OrderBy(p => p.Count(c => c == '/'), Comparer<int>.Default).ThenBy(p => p, StringComparer.Ordinal))
            {
                var parent = GetParent(dir);
                var name = dir.TrimEnd('/');
                name = name[(name.LastIndexOf('/') + 1)..];

                var children = await GetChildrenAsync(parent);
                var match = children.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
                if (match is not null)
                {
                    if (!match.IsDirectory)
                    {
                        FlashError = $"Cannot create folder '{dir}': a file with the same name already exists.";
                        return RedirectToPage(new { repoName, path = RoutePath(Path) });
                    }

                    continue; // already exists
                }

                mkdirList.Add(dir);

                // Nested directories should treat this new directory as existing (but empty) during planning.
                cache[dir] = Array.Empty<SvnTreeEntry>();

                // Update cache so nested dirs can see their parent as existing without rereading the repository.
                if (cache.TryGetValue(parent, out var cached))
                {
                    cache[parent] = cached.Concat([new SvnTreeEntry(name, dir, true)]).ToArray();
                }
            }
        }

        try
        {
            await _svnWriter.UploadAsync(repo.LocalPath, mkdirList, puts, commitMessage.Trim(), User?.Identity?.Name, cancellationToken);
        }
        catch (Exception ex)
        {
            FlashError = ex.Message;
            return RedirectToPage(new { repoName, path = RoutePath(Path) });
        }

        Message = $"Uploaded {puts.Count} file(s).";
        return RedirectToPage(new { repoName, path = RoutePath(Path) });
    }

    public IActionResult OnGetZip(string repoName, string? path, long? rev) =>
        RedirectToPage("/Repos/Archive", new { repoName, path = RoutePath(path), rev });

    private static long ResolveRevision(long? requested, long head)
    {
        if (requested is null)
        {
            return head;
        }

        if (requested.Value <= 0 || requested.Value > head)
        {
            throw new InvalidOperationException($"Invalid revision: r{requested.Value}.");
        }

        return requested.Value;
    }

    private static string Normalize(string? path) => RepositoryPath.Normalize(path);

    private static string GetParent(string path) => RepositoryPath.GetParent(path);

    private static string? RoutePath(string? path) => RepositoryPath.ToRouteValue(path);

    public sealed record TreeRow(
        SvnTreeEntry Entry,
        string? LastCommitMessage,
        string? LastChangedAuthor,
        string? LastChangedAge,
        DateTimeOffset? LastChangedAt,
        long? LastChangedRevision,
        TreeExternalLink? ExternalLink = null);

    public sealed record TreeExternalLink(
        string DisplayName,
        string? TargetRepoName,
        string? TargetPath,
        string? ExternalHref,
        long? Revision,
        string RawDefinition)
    {
        public bool IsInternal =>
            !string.IsNullOrWhiteSpace(TargetRepoName) &&
            !string.IsNullOrWhiteSpace(TargetPath);
    }
}
