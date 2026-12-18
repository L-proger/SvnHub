using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[Authorize]
public sealed class FileModel : PageModel
{
    private const int MaxChars = 1_000_000;

    private readonly RepositoryService _repos;
    private readonly RepositoryManagementService _management;
    private readonly AccessService _access;
    private readonly ISvnLookClient _svnlook;
    private readonly ISvnRepositoryWriter _svnWriter;
    private readonly SettingsService _settings;
    private readonly SvnHubOptions _options;
    private readonly AltiumPreviewRenderer _altiumPreview;
    private readonly AltiumBoardCache _altiumBoards;
    private readonly AltiumProjectBomLoader _altiumProjects;
    private readonly InteractiveBomHtmlBuilder _interactiveBomHtml;
    private readonly RepositoryExternalReferenceService _externalReferences;

    public FileModel(
        RepositoryService repos,
        RepositoryManagementService management,
        AccessService access,
        ISvnLookClient svnlook,
        ISvnRepositoryWriter svnWriter,
        SettingsService settings,
        SvnHubOptions options,
        AltiumPreviewRenderer altiumPreview,
        AltiumBoardCache altiumBoards,
        AltiumProjectBomLoader altiumProjects,
        InteractiveBomHtmlBuilder interactiveBomHtml,
        RepositoryExternalReferenceService externalReferences)
    {
        _repos = repos;
        _management = management;
        _access = access;
        _svnlook = svnlook;
        _svnWriter = svnWriter;
        _settings = settings;
        _options = options;
        _altiumPreview = altiumPreview;
        _altiumBoards = altiumBoards;
        _altiumProjects = altiumProjects;
        _interactiveBomHtml = interactiveBomHtml;
        _externalReferences = externalReferences;
    }

    [TempData]
    public string? FlashMessage { get; set; }

    [TempData]
    public string? FlashError { get; set; }

    public string RepoName { get; private set; } = "";
    public string Path { get; private set; } = "/";
    public string ParentPath { get; private set; } = "/";
    public long HeadRevision { get; private set; }
    public long Revision { get; private set; }
    public long? ViewRevision { get; private set; }
    public BranchNavigation? Branches { get; private set; }
    public IReadOnlyList<string> Labels { get; private set; } = [];
    public string Contents { get; private set; } = "";
    public bool IsTruncated { get; private set; }
    public string? Error { get; private set; }
    public string HighlightedHtml { get; private set; } = "";
    public bool IsMarkdown { get; private set; }
    public string MarkdownHtml { get; private set; } = "";
    public bool IsImage { get; private set; }
    public bool IsPdf { get; private set; }
    public bool IsHtmlPreview { get; private set; }
    public bool IsSource { get; private set; }
    public bool IsGerberPreview { get; private set; }
    public bool IsModelPreview { get; private set; }
    public bool IsAltiumPreview { get; private set; }
    public bool IsDxfPreview { get; private set; }
    public bool IsSpreadsheetPreview { get; private set; }
    public bool IsInteractiveBomPreview { get; private set; }
    public bool IsAltiumPcbDocument { get; private set; }
    public bool IsAltiumProjectDocument { get; private set; }
    public IReadOnlyList<AltiumProjectFile> ProjectDocuments { get; private set; } = [];
    public AltiumProjectFile? ActiveProjectDocument { get; private set; }
    public bool LinkedView { get; private set; }
    public bool CanLinkDocuments => ProjectDocuments.Any(d => d.CanPreview && AltiumPreviewFileClassifier.GetKind(d.DocumentPath) == AltiumPreviewKind.SchematicDocument)
        && ProjectDocuments.Any(d => d.CanPreview && AltiumPreviewFileClassifier.GetKind(d.DocumentPath) == AltiumPreviewKind.PcbDocument);
    public string AltiumDocumentPath => ActiveProjectDocument?.RepositoryFile ?? Path;
    public string AltiumPreviewLabel { get; private set; } = "";
    public string ImageContentType { get; private set; } = "application/octet-stream";
    public string Language { get; private set; } = "plaintext";
    public string LineNumbers { get; private set; } = "";
    public long FileSizeBytes { get; private set; }
    public string FileSizeLabel { get; private set; } = "";
    public IReadOnlyList<GerberPreviewFile> GerberPreviewFiles { get; private set; } = [];
    public IReadOnlyList<ModelPreviewFile> ModelPreviewFiles { get; private set; } = [];
    public int? LineCount { get; private set; }
    public bool CanWrite { get; private set; }
    public bool CanOpenSettings { get; private set; }
    public int IncomingRepositoryCount { get; private set; }
    public int IncomingReferenceCount { get; private set; }
    public string? CheckoutUrl { get; private set; }
    public bool CanEdit { get; private set; }
    public bool CanServeFile { get; private set; }
    public string MaxPreviewSizeLabel { get; private set; } = "";
    public string? PreviewUnavailableMessage { get; private set; }
    public bool CanCopyContent =>
        Error is null &&
        PreviewUnavailableMessage is null &&
        (IsMarkdown || LineCount is not null);

    public async Task<IActionResult> OnGetAsync(string repoName, string? path, long? rev, CancellationToken cancellationToken,
        string? document = null, bool linked = false, bool source = false)
    {
        RepoName = repoName;
        if (string.IsNullOrWhiteSpace(path))
        {
            return NotFound();
        }

        Path = Normalize(path);
        ParentPath = GetParent(Path);
        CheckoutUrl = SvnCheckoutUrl.Build(_settings.GetEffectiveSvnBaseUrl(), repoName, Path);
        var language = RepositoryFileClassifier.GuessLanguage(Path);
        Language = language;
        IsAltiumProjectDocument = AltiumPreviewFileClassifier.IsProjectPath(Path);
        IsImage = RepositoryFileClassifier.IsImagePath(Path);
        var isPdfPath = RepositoryFileClassifier.IsPdfPath(Path);
        var isHtmlPath = RepositoryFileClassifier.IsHtmlPath(Path);
        IsSource = isHtmlPath && source;
        ImageContentType = RepositoryFileClassifier.GetContentTypeOrDefault(Path);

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
        if (permissions.GetAccess(repo.Id, Path) < AccessLevel.Read)
        {
            return Forbid();
        }

        CanOpenSettings = _management.CanAdminRepository(userId.Value, repo.Id);
        CanWrite = permissions.GetAccess(repo.Id, Path) >= AccessLevel.Write;
        ViewRevision = rev;
        await LoadIncomingSummaryAsync(repo.Id, userId.Value, cancellationToken);

        try
        {
            using (var reader = _svnlook.OpenRevision(repo.LocalPath, rev, cancellationToken))
            {
                HeadRevision = reader.YoungestRevision;
                Revision = ResolveRevision(rev, HeadRevision);
                Branches = BranchNavigation.Load(reader, repo, permissions, Path, rev);
            }
            CanEdit = CanWrite && rev is null;
            var maxPreviewBytes = _options.GetEffectiveMaxPreviewBytes();
            MaxPreviewSizeLabel = FormatByteSize(maxPreviewBytes);
            try
            {
                FileSizeBytes = await _svnlook.GetFileSizeAsync(repo.LocalPath, Path, Revision, cancellationToken);
                FileSizeLabel = FormatByteSize(FileSizeBytes);
                CanServeFile = FileSizeBytes <= maxPreviewBytes;
            }
            catch (Exception ex)
            {
                FileSizeBytes = 0;
                FileSizeLabel = "";
                CanServeFile = false;
                PreviewUnavailableMessage = $"Preview is disabled because file size could not be determined: {ex.Message}";
                return Page();
            }

            if (!CanServeFile)
            {
                PreviewUnavailableMessage =
                    $"Preview is disabled for files larger than {MaxPreviewSizeLabel}. This file is {FileSizeLabel}.";
                return Page();
            }

            if (IsAltiumProjectDocument)
            {
                ProjectDocuments = await _altiumProjects.ListDocumentsAsync(repo.LocalPath, repo.Id, userId.Value,
                    Path, Revision, maxPreviewBytes, cancellationToken);
                ActiveProjectDocument = document is null
                    ? ProjectDocuments.FirstOrDefault(d => d.CanPreview)
                    : ProjectDocuments.FirstOrDefault(d => d.CanPreview && d.DocumentPath == document);
                if (document is not null && ActiveProjectDocument is null) return NotFound();
                LinkedView = linked && CanLinkDocuments;
                if (LinkedView && AltiumPreviewFileClassifier.GetKind(AltiumDocumentPath) != AltiumPreviewKind.PcbDocument)
                    ActiveProjectDocument = ProjectDocuments.First(d => d.CanPreview && AltiumPreviewFileClassifier.GetKind(d.DocumentPath) == AltiumPreviewKind.PcbDocument);
                if (ActiveProjectDocument is not null) SetAltiumPreview(AltiumDocumentPath);
                return Page();
            }

            if (RepositoryFileClassifier.IsDxfPath(Path))
            {
                ClearTextPreviewState();
                IsDxfPreview = true;
                return Page();
            }

            if (RepositoryFileClassifier.IsSpreadsheetPath(Path))
            {
                ClearTextPreviewState();
                IsSpreadsheetPreview = true;
                return Page();
            }

            if (RepositoryFileClassifier.IsInteractiveBomInputPath(Path))
            {
                ClearTextPreviewState();
                IsInteractiveBomPreview = true;
                return Page();
            }

            if (GerberDrillFileClassifier.IsBoardFileCandidate(Path))
            {
                GerberPreviewFiles = await BuildGerberPreviewFilesAsync(
                    repo.Id,
                    repo.LocalPath,
                    userId.Value,
                    Revision,
                    maxPreviewBytes,
                    cancellationToken);

                if (GerberPreviewFiles.Count != 0)
                {
                    ClearTextPreviewState();
                    IsGerberPreview = true;
                    return Page();
                }

                if (!string.IsNullOrWhiteSpace(PreviewUnavailableMessage))
                {
                    ClearTextPreviewState();
                    return Page();
                }
            }

            if (ModelPreviewFileClassifier.IsImportableModelPath(Path))
            {
                ModelPreviewFiles = await BuildModelPreviewFilesAsync(
                    repo.Id,
                    repo.LocalPath,
                    userId.Value,
                    Revision,
                    maxPreviewBytes,
                    cancellationToken);

                if (ModelPreviewFiles.Count != 0)
                {
                    ClearTextPreviewState();
                    IsModelPreview = true;
                    return Page();
                }

                if (!string.IsNullOrWhiteSpace(PreviewUnavailableMessage))
                {
                    ClearTextPreviewState();
                    return Page();
                }
            }

            if (AltiumPreviewFileClassifier.IsPreviewablePath(Path))
            {
                SetAltiumPreview(Path);
                return Page();
            }

            if (IsImage)
            {
                // Render via Raw handler (binary); don't try to read it as text.
                ClearTextPreviewState();
                return Page();
            }

            if (isPdfPath)
            {
                var pdfSniffBytes = await _svnlook.CatPrefixBytesAsync(
                    repo.LocalPath,
                    Path,
                    Revision,
                    RepositoryFileClassifier.SniffByteCount,
                    cancellationToken);

                if (RepositoryFileClassifier.LooksPdfContent(pdfSniffBytes))
                {
                    IsPdf = true;
                    ClearTextPreviewState();
                    return Page();
                }
            }

            var sniffBytes = await _svnlook.CatPrefixBytesAsync(
                repo.LocalPath,
                Path,
                Revision,
                RepositoryFileClassifier.SniffByteCount,
                cancellationToken);

            if (RepositoryFileClassifier.LooksBinary(sniffBytes))
            {
                PreviewUnavailableMessage = "No preview is available because this file appears to be binary.";
                return Page();
            }

            if (isHtmlPath && !IsSource)
            {
                IsHtmlPreview = true;
                return Page();
            }

            var bytes = FileSizeBytes <= sniffBytes.Length
                ? sniffBytes
                : await _svnlook.CatBytesAsync(repo.LocalPath, Path, Revision, cancellationToken);

            var content = RepositoryFileClassifier.DecodeText(bytes);
            if (content.Length > MaxChars)
            {
                Contents = content[..MaxChars];
                IsTruncated = true;
            }
            else
            {
                Contents = content;
            }

            // Even if content is truncated, allow opening the editor (rename-only is still useful).

            IsMarkdown = string.Equals(language, "markdown", StringComparison.Ordinal);
            if (IsMarkdown)
            {
                LineNumbers = "";
                LineCount = null;
                MarkdownHtml = MarkdownRenderer.Render(Contents, repoName, Path, rev);
                HighlightedHtml = "";
            }
            else
            {
                HighlightedHtml = "";
                LineNumbers = LineNumberHelper.Build(Contents);
                LineCount = LineNumberHelper.CountLines(Contents);
                MarkdownHtml = "";
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }

        return Page();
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

    private void SetAltiumPreview(string path)
    {
        var kind = AltiumPreviewFileClassifier.GetKind(path);
        IsAltiumPreview = true;
        IsAltiumPcbDocument = kind == AltiumPreviewKind.PcbDocument;
        AltiumPreviewLabel = AltiumPreviewFileClassifier.Describe(kind);
    }

    private void ClearTextPreviewState()
    {
        Contents = "";
        HighlightedHtml = "";
        MarkdownHtml = "";
        IsMarkdown = false;
        IsGerberPreview = false;
        IsModelPreview = false;
        IsAltiumPreview = false;
        IsDxfPreview = false;
        IsSpreadsheetPreview = false;
        IsInteractiveBomPreview = false;
        IsAltiumPcbDocument = false;
        IsAltiumProjectDocument = false;
        AltiumPreviewLabel = "";
        LineNumbers = "";
        LineCount = null;
    }

    private async Task<IReadOnlyList<GerberPreviewFile>> BuildGerberPreviewFilesAsync(
        Guid repoId,
        string repoLocalPath,
        Guid userId,
        long revision,
        long maxPreviewBytes,
        CancellationToken cancellationToken)
    {
        var entries = await _svnlook.ListTreeAsync(repoLocalPath, ParentPath, revision, cancellationToken);
        var candidates = entries
            .Where(e => !e.IsDirectory)
            .Where(e => GerberDrillFileClassifier.IsBoardFileCandidate(e.Path))
            .Where(e => _access.GetAccess(userId, repoId, e.Path) >= AccessLevel.Read)
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToArray();

        if (candidates.Length == 0)
        {
            return [];
        }

        var files = new List<GerberPreviewFile>(candidates.Length);
        long totalBytes = 0;
        foreach (var entry in candidates)
        {
            var size = await _svnlook.GetFileSizeAsync(repoLocalPath, entry.Path, revision, cancellationToken);
            if (size > maxPreviewBytes)
            {
                PreviewUnavailableMessage =
                    $"Gerber preview is disabled because {entry.Name} is larger than {MaxPreviewSizeLabel}.";
                return [];
            }

            totalBytes += size;
            if (totalBytes > maxPreviewBytes)
            {
                PreviewUnavailableMessage =
                    $"Gerber preview is disabled because the CAM file set is larger than {MaxPreviewSizeLabel}.";
                return [];
            }

            files.Add(new GerberPreviewFile(
                entry.Name,
                entry.Path,
                GerberDrillFileClassifier.Describe(entry.Path),
                size,
                FormatByteSize(size),
                GerberDrillFileClassifier.GetStackupFileName(entry.Path)));
        }

        return files;
    }

    private async Task<IReadOnlyList<ModelPreviewFile>> BuildModelPreviewFilesAsync(
        Guid repoId,
        string repoLocalPath,
        Guid userId,
        long revision,
        long maxPreviewBytes,
        CancellationToken cancellationToken)
    {
        var candidates = await GetModelPreviewCandidatesAsync(
            repoId,
            repoLocalPath,
            userId,
            revision,
            cancellationToken);

        if (candidates.Length == 0)
        {
            return [];
        }

        var files = new List<ModelPreviewFile>(candidates.Length);
        long totalBytes = 0;
        foreach (var entry in candidates)
        {
            var size = await _svnlook.GetFileSizeAsync(repoLocalPath, entry.Path, revision, cancellationToken);
            if (size > maxPreviewBytes)
            {
                PreviewUnavailableMessage =
                    $"3D preview is disabled because {entry.Name} is larger than {MaxPreviewSizeLabel}.";
                return [];
            }

            totalBytes += size;
            if (totalBytes > maxPreviewBytes)
            {
                PreviewUnavailableMessage =
                    $"3D preview is disabled because the model file set is larger than {MaxPreviewSizeLabel}.";
                return [];
            }

            files.Add(new ModelPreviewFile(
                entry.Name,
                entry.Path,
                ModelPreviewFileClassifier.Describe(entry.Path),
                size,
                FormatByteSize(size)));
        }

        return files;
    }

    private async Task<SvnTreeEntry[]> GetModelPreviewCandidatesAsync(
        Guid repoId,
        string repoLocalPath,
        Guid userId,
        long revision,
        CancellationToken cancellationToken)
    {
        if (ModelPreviewFileClassifier.IsStandaloneModelPath(Path))
        {
            if (_access.GetAccess(userId, repoId, Path) < AccessLevel.Read)
            {
                return [];
            }

            return
            [
                new SvnTreeEntry(
                    System.IO.Path.GetFileName(Path),
                    Path,
                    IsDirectory: false),
            ];
        }

        var entries = await _svnlook.ListTreeAsync(repoLocalPath, ParentPath, revision, cancellationToken);
        return entries
            .Where(e => !e.IsDirectory)
            .Where(e => ModelPreviewFileClassifier.ShouldIncludeInPreviewSet(Path, e.Path))
            .Where(e => _access.GetAccess(userId, repoId, e.Path) >= AccessLevel.Read)
            .OrderByDescending(e => string.Equals(e.Path, Path, StringComparison.Ordinal))
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(96)
            .ToArray();
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes < 0)
        {
            bytes = 0;
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        if (unit == 0)
        {
            return $"{bytes} {units[unit]}";
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", size, units[unit]);
    }

    public async Task<IActionResult> OnPostDeleteAsync(
        string repoName,
        string? path,
        string commitMessage,
        CancellationToken cancellationToken)
    {
        RepoName = repoName;
        if (string.IsNullOrWhiteSpace(path))
        {
            return NotFound();
        }

        Path = Normalize(path);
        ParentPath = GetParent(Path);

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

        var message = (commitMessage ?? "").Trim();
        if (string.IsNullOrWhiteSpace(message))
        {
            FlashError = "Commit message is required.";
            return RedirectToPage("/Repos/File", new { repoName, path = RepositoryPath.ToRouteValue(Path) });
        }

        try
        {
            await _svnWriter.DeleteAsync(repo.LocalPath, Path, message, User?.Identity?.Name, cancellationToken);
        }
        catch (Exception ex)
        {
            FlashError = ex.Message;
            return RedirectToPage("/Repos/File", new { repoName, path = RepositoryPath.ToRouteValue(Path) });
        }

        TempData["Message"] = $"Deleted {System.IO.Path.GetFileName(Path)}";
        return RedirectToPage("/Repos/Tree", new { repoName, path = RepositoryPath.ToRouteValue(ParentPath) });
    }

    public async Task<IActionResult> OnGetAltiumPreviewAsync(
        string repoName,
        string? path,
        long? rev,
        string? side,
        string? mode,
        CancellationToken cancellationToken,
        string? projectPath = null,
        string? indices = null, int? layer = null, int? hiddenMasks = null)
    {
        RepoName = repoName;
        if (string.IsNullOrWhiteSpace(path))
        {
            return NotFound();
        }

        Path = Normalize(path);
        if (!AltiumPreviewFileClassifier.IsPreviewablePath(Path))
        {
            return NotFound();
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

        if (_access.GetAccess(userId.Value, repo.Id, Path) < AccessLevel.Read)
        {
            return Forbid();
        }

        try
        {
            var headRevision = await _svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
            var effectiveRev = ResolveRevision(rev, headRevision);
            var maxServeBytes = _options.GetEffectiveMaxPreviewBytes();
            var fileSize = await _svnlook.GetFileSizeAsync(repo.LocalPath, Path, effectiveRev, cancellationToken);
            if (fileSize > maxServeBytes)
            {
                return StatusCode(
                    StatusCodes.Status413PayloadTooLarge,
                    BuildFileTooLargeMessage(fileSize, maxServeBytes));
            }

            var kind = AltiumPreviewFileClassifier.GetKind(Path);
            var board = kind == AltiumPreviewKind.PcbDocument && mode != "step"
                ? await _altiumBoards.GetAsync(repo, Path, effectiveRev, cancellationToken)
                : null;
            Task<byte[]> ReadFile() => _svnlook.CatBytesAsync(repo.LocalPath, Path, effectiveRev, cancellationToken);
            if (mode == "layers")
            {
                if (board is null) return BadRequest("Layers require a PCB document.");
                var catalog = AltiumBoardLayers.For(board);
                Response.Headers["X-Content-Type-Options"] = "nosniff";
                if (hiddenMasks is not null)
                {
                    if (hiddenMasks is < 1 or > 3 || layer is not null) return BadRequest();
                    var drills = new AltiumBoardDrills(board, false, cancellationToken, hiddenMasks.Value);
                    return new JsonResult(drills.Openings());
                }
                if (layer is null)
                {
                    var bounds = board.GetBoardBounds();
                    return new JsonResult(new { revision = effectiveRev, width = bounds.Width.ToMm(), height = bounds.Height.ToMm(), catalog.Layers });
                }
                var entry = catalog.Layers.FirstOrDefault(l => l.Id == layer && l.Available);
                return entry is null ? NotFound() : Content(catalog.Render(board, entry, cancellationToken), "image/svg+xml; charset=utf-8");
            }
            if (mode == "connections")
            {
                object index;
                if (string.IsNullOrWhiteSpace(projectPath))
                    index = board is not null ? AltiumConnectionIndex.BuildBoard(board, cancellationToken)
                        : AltiumConnectionIndex.BuildDocument(Path, await ReadFile(), cancellationToken);
                else
                {
                    if (!AltiumPreviewFileClassifier.IsProjectPath(projectPath) || board is null)
                        return BadRequest("Select a board from an Altium project.");
                    index = await _altiumProjects.LoadConnectionsAsync(repo.LocalPath, repo.Id, userId.Value,
                        Normalize(projectPath), Path, board, fileSize, effectiveRev, maxServeBytes, cancellationToken);
                }
                return new JsonResult(index) { ContentType = AltiumConnectionIndex.ContentType };
            }
            if (mode is "3d" or "step")
            {
                if (kind != AltiumPreviewKind.PcbDocument)
                    return BadRequest("3D preview requires a PCB document.");
                Response.Headers["X-Content-Type-Options"] = "nosniff";
                Response.Headers.CacheControl = "private";
                if (board is not null)
                    return new JsonResult(AltiumBoardScene.Build(board, effectiveRev, cancellationToken))
                    {
                        ContentType = AltiumBoardScene.ContentType
                    };

                HashSet<int>? selected = null;
                if (indices is not null)
                {
                    selected = [];
                    foreach (var value in indices.Split(','))
                    {
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                            return BadRequest("Invalid STEP model index.");
                        selected.Add(index);
                    }
                }
                using var parts = AltiumStepModels.Build(await ReadFile(), selected, cancellationToken);
                if (!parts.Any()) return new NoContentResult();
                Response.ContentType = parts.Headers.ContentType!.ToString();
                Response.ContentLength = parts.Headers.ContentLength;
                await parts.CopyToAsync(Response.Body, cancellationToken);
                return new EmptyResult();
            }
            var previewSide = string.Equals(side, "bottom", StringComparison.OrdinalIgnoreCase)
                ? AltiumPreviewSide.Bottom
                : AltiumPreviewSide.Top;
            var project = kind == AltiumPreviewKind.SchematicDocument
                ? await _altiumProjects.FindProjectForDocumentAsync(repo.LocalPath, repo.Id, userId.Value, Path,
                    effectiveRev, maxServeBytes, cancellationToken, projectPath)
                : null;
            var svg = board is not null ? AltiumPreviewRenderer.RenderBoardSvg(board, previewSide, cancellationToken)
                : await _altiumPreview.RenderSvgAsync(await ReadFile(), Path, previewSide, cancellationToken, project);

            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Content(svg, "image/svg+xml; charset=utf-8");
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !Response.HasStarted)
        {
            return BadRequest($"Altium preview failed: {ex.Message}");
        }
    }

    public async Task<IActionResult> OnGetInteractiveBomPreviewAsync(
        string repoName,
        string? path,
        long? rev,
        CancellationToken cancellationToken)
    {
        RepoName = repoName;
        if (string.IsNullOrWhiteSpace(path))
        {
            return NotFound();
        }

        Path = Normalize(path);
        if (!RepositoryFileClassifier.IsInteractiveBomInputPath(Path))
        {
            return NotFound();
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

        if (_access.GetAccess(userId.Value, repo.Id, Path) < AccessLevel.Read)
        {
            return Forbid();
        }

        try
        {
            var headRevision = await _svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
            var effectiveRev = ResolveRevision(rev, headRevision);
            var maxServeBytes = _options.GetEffectiveMaxPreviewBytes();
            var fileSize = await _svnlook.GetFileSizeAsync(repo.LocalPath, Path, effectiveRev, cancellationToken);
            if (fileSize > maxServeBytes)
            {
                return StatusCode(
                    StatusCodes.Status413PayloadTooLarge,
                    BuildFileTooLargeMessage(fileSize, maxServeBytes));
            }

            var bytes = await _svnlook.CatBytesAsync(repo.LocalPath, Path, effectiveRev, cancellationToken);
            var html = _interactiveBomHtml.Build(RepositoryFileClassifier.DecodeText(bytes));

            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers["X-SvnHub-Preview"] = "interactive-bom";
            Response.Headers["X-SvnHub-Preview-Bytes"] = bytes.Length.ToString(CultureInfo.InvariantCulture);
            Response.Headers["X-SvnHub-Preview-Html-Length"] = html.Length.ToString(CultureInfo.InvariantCulture);
            Response.Headers.CacheControl = "no-store";
            return Content(html, "text/html; charset=utf-8");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BadRequest($"Interactive BOM preview failed: {ex.Message}");
        }
    }

    public async Task<IActionResult> OnGetDownloadAsync(string repoName, string? path, long? rev, CancellationToken cancellationToken)
    {
        RepoName = repoName;
        if (string.IsNullOrWhiteSpace(path))
        {
            return NotFound();
        }

        Path = Normalize(path);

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

        if (_access.GetAccess(userId.Value, repo.Id, Path) < AccessLevel.Read)
        {
            return Forbid();
        }

        long effectiveRev;
        byte[] content;
        try
        {
            HeadRevision = await _svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
            effectiveRev = ResolveRevision(rev, HeadRevision);
            var maxServeBytes = _options.GetEffectiveMaxPreviewBytes();
            var fileSize = await _svnlook.GetFileSizeAsync(repo.LocalPath, Path, effectiveRev, cancellationToken);
            if (fileSize > maxServeBytes)
            {
                return StatusCode(
                    StatusCodes.Status413PayloadTooLarge,
                    BuildFileTooLargeMessage(fileSize, maxServeBytes));
            }

            content = await _svnlook.CatBytesAsync(repo.LocalPath, Path, effectiveRev, cancellationToken);
        }
        catch (Exception ex)
        {
            return BadRequest(ex.Message);
        }

        var fileName = System.IO.Path.GetFileName(Path);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "download";
        }

        var contentType = RepositoryFileClassifier.GetContentTypeOrDefault(fileName);

        Response.Headers.ETag = HttpEntityTags.WeakRepositoryFileTag(repoName, effectiveRev, Path);
        return File(content, contentType, fileName);
    }

    private static string BuildFileTooLargeMessage(long fileSize, long maxServeBytes) =>
        $"File is too large to serve through the SvnHub browser ({FormatByteSize(fileSize)} > {FormatByteSize(maxServeBytes)}). " +
        "Use SVN checkout or the repository SVN URL instead.";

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
}
