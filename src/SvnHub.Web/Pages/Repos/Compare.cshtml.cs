using System.Text.Unicode;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using OriginalCircuit.Altium.Models.Pcb;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[Authorize]
public sealed class CompareModel(RepositoryService repositories, RepositoryManagementService management, AccessService access,
    ISvnLookClient svn, ITextDiff diff, SvnHubOptions options, ILogger<CompareModel> logger) : PageModel
{
    public string RepoName { get; private set; } = "";
    public string BeforePath { get; private set; } = "";
    public string AfterPath { get; private set; } = "";
    public long BeforeRev { get; private set; }
    public long AfterRev { get; private set; }
    public long Head { get; private set; }
    public bool CanOpenSettings { get; private set; }
    public string? Notice { get; private set; }
    public string? Patch { get; private set; }
    public PcbBoardComparison? BoardComparison { get; private set; }
    public ComparedFileVersion? BeforeFile { get; private set; }
    public ComparedFileVersion? AfterFile { get; private set; }
    public bool IsFolderCompare { get; private set; }
    public IReadOnlyList<SvnTreeDifference> FolderChanges { get; private set; } = [];
    public int ChangePage { get; private set; }
    public int ChangePages { get; private set; }
    public bool ExactPaths { get; private set; }

    public IActionResult OnGet(string repoName, string? afterPath, long? afterRev, string? beforePath, long? beforeRev,
        bool exactPaths, int changePage, string? precision, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid userId) return Forbid();
        var repo = repositories.FindByName(repoName);
        if (repo is null || !repo.IsAvailable) return NotFound();
        if (!ModelState.IsValid || afterRev < 0 || beforeRev < 0) return BadRequest("Invalid revision.");
        if (!ValidPath(beforePath) || !ValidPath(afterPath))
            return BadRequest("Invalid file path.");

        RepoName = repo.Name;
        var pcbPrecision = precision switch { "high" => PcbPrecision.High, "full" => PcbPrecision.Full, _ => PcbPrecision.Normal };
        ExactPaths = exactPaths;
        AfterPath = RepositoryPath.Normalize(afterPath);
        BeforePath = string.IsNullOrWhiteSpace(beforePath) ? AfterPath : RepositoryPath.Normalize(beforePath);
        var permissions = access.CreateEvaluationContext(userId);
        bool CanRead(string path) => permissions.GetAccess(repo.Id, path) >= AccessLevel.Read;
        if (!CanRead(AfterPath) || !CanRead(BeforePath)) return Forbid();
        CanOpenSettings = management.CanAdminRepository(userId, repo.Id);
        try
        {
            using var after = svn.OpenRevision(repo.LocalPath, afterRev, cancellationToken);
            Head = after.YoungestRevision;
            AfterRev = after.Revision;
            if (AfterRev > Head || beforeRev > Head) return BadRequest("Revision exceeds HEAD.");
            BeforeRev = beforeRev ?? Math.Max(0, AfterRev - 1);
            if (afterPath == null) return Page();
            var right = after.GetEntry(AfterPath);
            IsFolderCompare = right?.IsDirectory == true;
            var rightHistory = beforeRev == null && right != null ? after.History(AfterPath, 2) : [];
            if (rightHistory.Count > 0)
            {
                var previous = rightHistory.ElementAtOrDefault(1);
                BeforeRev = previous?.Revision ?? Math.Max(0, rightHistory[0].Revision - 1);
                if (beforePath == null && previous != null)
                {
                    if (!CanRead(previous.Path))
                    {
                        BeforeRev = AfterRev;
                        Notice = "Choose a path and revision for Before to compare.";
                        return Page();
                    }
                    BeforePath = previous.Path;
                }
            }
            if (!CanRead(BeforePath)) return Forbid();
            using var before = svn.OpenRevision(repo.LocalPath, BeforeRev, cancellationToken);
            var left = before.GetEntry(BeforePath);
            if (!exactPaths && left == null && right != null && BeforeRev < AfterRev && BeforePath == AfterPath)
            {
                var historicalPath = after.PathAtRevision(AfterPath, BeforeRev);
                if (historicalPath != null)
                {
                    if (!CanRead(historicalPath)) return Forbid();
                    BeforePath = historicalPath;
                    left = before.GetEntry(BeforePath);
                }
            }
            if (beforeRev == null || afterRev == null || beforePath != BeforePath)
                return RedirectToPage(new { repoName = RepoName, beforePath = BeforePath, beforeRev = BeforeRev, afterPath = AfterPath, afterRev = AfterRev, exactPaths = exactPaths ? (bool?)true : null, precision = pcbPrecision == PcbPrecision.Normal ? null : precision });

            IsFolderCompare |= left?.IsDirectory == true;
            if (!IsFolderCompare)
            {
                if (left != null) BeforeFile = new(BeforePath, BeforeRev);
                if (right != null) AfterFile = new(AfterPath, AfterRev);
                if (IsPcb(left) || IsPcb(right)) CompareBoards(before, left, after, right, pcbPrecision, cancellationToken);
                else CompareContents(before, left, after, right, cancellationToken);
            }
            else if (left is { IsDirectory: false } || right is { IsDirectory: false })
                Notice = "Choose two folders or two files to compare.";
            else
            {
                var changes = after.CompareFolders(BeforePath, BeforeRev, AfterPath, CanRead);
                if (changes.Count == 0) Notice = "No folder changes.";
                else
                {
                    const int pageSize = 100;
                    ChangePages = 1 + (changes.Count - 1) / pageSize;
                    ChangePage = Math.Clamp(changePage, 1, ChangePages);
                    FolderChanges = changes.Skip((ChangePage - 1) * pageSize).Take(pageSize).ToArray();
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Could not compare files in {Repository} at r{Before} and r{After}", RepoName, BeforeRev, AfterRev);
            Notice = "SVN could not compare these files at the selected revisions.";
        }
        return Page();
    }

    public IActionResult OnGetRevisions(string repoName, string? path, long revision, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid userId) return Forbid();
        var repo = repositories.FindByName(repoName);
        if (repo is null || !repo.IsAvailable) return NotFound();
        if (!ModelState.IsValid || revision < 0 || !ValidPath(path)) return BadRequest();
        var file = RepositoryPath.Normalize(path);
        var permissions = access.CreateEvaluationContext(userId);
        bool CanRead(string p) => permissions.GetAccess(repo.Id, p) >= AccessLevel.Read;
        if (!CanRead(file)) return Forbid();

        using var latest = svn.OpenRevision(repo.LocalPath, null, cancellationToken);
        if (revision > latest.Revision) return BadRequest();
        using var selected = revision == latest.Revision ? null : svn.OpenRevision(repo.LocalPath, revision, cancellationToken);
        var history = latest;
        var latestEntry = latest.GetEntry(file);
        var existsAtHead = latestEntry != null;
        // A path can be deleted and later reused for an unrelated file.
        if (selected != null && selected.GetEntry(file) != null &&
            (!existsAtHead || latest.PathAtRevision(file, revision) != file))
            history = selected;
        var directory = (history == latest ? latestEntry : history.GetEntry(file))?.IsDirectory == true;
        bool Visible(SvnHistoryEntry entry)
        {
            if (!CanRead(entry.Path)) return false;
            if (!directory || permissions.CanReadSubtree(repo.Id, entry.Path)) return true;
            using var changed = svn.OpenRevision(repo.LocalPath, entry.Revision, cancellationToken);
            return changed.ChangedPaths().Any(p => (p.Path == entry.Path ||
                p.Path.StartsWith(entry.Path.TrimEnd('/') + "/", StringComparison.Ordinal)) && CanRead(p.Path));
        }
        var changes = history == latest && !existsAtHead ? [] : history.History(file, 50)
            .Where(Visible)
            .Select(entry =>
            {
                var info = history.Info(entry.Revision);
                return new { entry.Revision, entry.Path, label = $"{info.Date:yyyy-MM-dd} · {info.Author} · {CommitMessageFormatter.FirstLine(info.Log, 70)}" };
            }).ToArray();
        return new JsonResult(changes);
    }

    public IActionResult OnGetBrowse(string repoName, string? folder, string? sourcePath, long revision,
        bool locations, bool foldersOnly, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid userId) return Forbid();
        var repo = repositories.FindByName(repoName);
        if (repo is null || !repo.IsAvailable) return NotFound();
        if (!ModelState.IsValid || revision < 0 || !ValidPath(sourcePath) || !ValidPath(folder)) return BadRequest();
        var permissions = access.CreateEvaluationContext(userId);
        bool CanRead(string path) => permissions.GetAccess(repo.Id, path) >= AccessLevel.Read;
        var source = RepositoryPath.Normalize(sourcePath);
        var directory = folder == null && !CanRead("/") ? (foldersOnly ? source : RepositoryPath.GetParent(source)) : RepositoryPath.Normalize(folder);
        if (!CanRead(directory)) return Forbid();

        using var reader = svn.OpenRevision(repo.LocalPath, revision, cancellationToken);
        if (revision > reader.YoungestRevision) return BadRequest();
        if (reader.GetEntry(directory)?.IsDirectory != true) return NotFound();
        var entries = reader.ListTree(directory, recursive: false, includeSizes: false)
            .Where(e => (!foldersOnly || e.IsDirectory) && CanRead(e.Path)).Select(e => new { e.Name, e.Path, e.IsDirectory }).ToArray();
        var parent = RepositoryPath.GetParent(directory);
        return new JsonResult(new
        {
            folder = directory,
            parent = directory != "/" && CanRead(parent) ? parent : null,
            entries,
            locations = locations && CanRead(source) ? FindLocations(reader, source, CanRead) : null
        });
    }

    private static bool ValidPath(string? path) => path == null ||
        (!path.Contains('\\') && !path.Any(char.IsControl) && !path.Split('/').Any(part => part is "." or ".."));

    private sealed record FileLocation(string Group, string Name, string Path);

    private static List<FileLocation> FindLocations(ISvnRevisionReader reader, string source, Func<string, bool> canRead)
    {
        var result = new List<FileLocation>();
        var segments = source.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var marker = Array.FindIndex(segments, part => part is "trunk" or "branches" or "tags");
        if (marker < 0) return result;
        var start = marker + (segments[marker] == "trunk" ? 1 : 2);
        if (start > segments.Length) return result;
        var suffix = start == segments.Length ? "" : "/" + string.Join('/', segments[start..]);
        var project = "/" + string.Join('/', segments[..marker]);

        void Add(string group, string name, string root)
        {
            var target = root + suffix;
            if (canRead(target)) result.Add(new(group, name, target));
        }

        foreach (var kind in new[] { "trunk", "branches", "tags" })
        {
            var root = project.TrimEnd('/') + "/" + kind;
            if (!canRead(root) || reader.GetEntry(root)?.IsDirectory != true) continue;
            if (kind == "trunk") Add("Trunk", "trunk", root);
            else
            {
                foreach (var entry in reader.ListTree(root, recursive: false, includeSizes: false))
                    if (entry.IsDirectory && canRead(entry.Path))
                        Add(kind == "tags" ? "Tags" : "Branches", entry.Name, entry.Path);
            }
        }
        return result;
    }

    private static bool IsPcb(SvnTreeEntry? entry) => entry != null &&
        AltiumPreviewFileClassifier.GetKind(entry.Path) == AltiumPreviewKind.PcbDocument;

    private void CompareBoards(ISvnRevisionReader before, SvnTreeEntry? left, ISvnRevisionReader after,
        SvnTreeEntry? right, PcbPrecision precision, CancellationToken ct)
    {
        if ((left != null && !IsPcb(left)) || (right != null && !IsPcb(right)))
        {
            Notice = "Choose a PCB document on each side to compare placement and routing.";
            return;
        }
        var limit = options.GetEffectiveMaxPreviewBytes();
        if (left?.SizeBytes > limit || right?.SizeBytes > limit)
        {
            Notice = $"PCB comparison is limited to {limit:N0} bytes per board.";
            return;
        }
        PcbDocument? Load(ISvnRevisionReader reader, SvnTreeEntry? entry)
        {
            if (entry == null) return null;
            try
            {
                var bytes = reader.ReadFile(entry.Path, checked((int)entry.SizeBytes!.Value));
                return PcbBoardSnapshot.Decode(bytes, ct);
            }
            catch (Exception ex) when (ex is OriginalCircuit.Altium.AltiumFileException or InvalidDataException)
            {
                logger.LogWarning(ex, "Could not read PCB {Path} at r{Revision}", entry.Path, reader.Revision);
                Notice = $"Could not read {entry.Path} at r{reader.Revision} as an Altium PCB document.";
                return null;
            }
        }
        var oldBoard = Load(before, left);
        if (Notice != null) return;
        var newBoard = BeforePath == AfterPath && BeforeRev == AfterRev ? oldBoard : Load(after, right);
        if (Notice != null) return;
        try
        {
            BoardComparison = PcbBoardComparison.Compare(oldBoard, newBoard, precision, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException)
        {
            logger.LogWarning(ex, "Invalid PCB geometry comparing {Before} to {After}", BeforePath, AfterPath);
            Notice = "Could not compare the geometry in these PCB documents.";
        }
    }

    private void CompareContents(ISvnRevisionReader before, SvnTreeEntry? left, ISvnRevisionReader after,
        SvnTreeEntry? right, CancellationToken cancellationToken)
    {
        var limit = Math.Min(2 * 1024 * 1024L, options.GetEffectiveMaxPreviewBytes());
        if (left == null && right == null) Notice = "Neither file exists at the selected revisions.";
        else if (new[] { left, right }.Any(e => e != null && RepositoryFileClassifier.IsKnownBinarySearchPath(e.Path)))
            Notice = "Text comparison is unavailable for this file type.";
        else if (left?.SizeBytes > limit || right?.SizeBytes > limit)
            Notice = $"Text comparison is limited to {limit:N0} bytes per file.";
        if (Notice != null) return;

        var oldText = ReadText(before, left);
        var newText = ReadText(after, right);
        if (oldText == null || newText == null)
        {
            Notice ??= "Text comparison is unavailable for binary contents.";
            return;
        }

        // Bound native line tables even for small files consisting mostly of newlines.
        if (LineNumberHelper.CountLines(oldText) > 100_000 || LineNumberHelper.CountLines(newText) > 100_000)
        {
            Notice = "Text comparison is limited to 100,000 lines per file.";
            return;
        }

        var patch = diff.Unified(oldText, newText, cancellationToken);
        if (patch.Length > 2 * 1024 * 1024 || LineNumberHelper.CountLines(patch) > 6_000)
        {
            Notice = "The changes are too large to display. Choose closer revisions or download the files.";
            return;
        }
        Patch = patch;
        Notice = left == null ? $"File added. The left path does not exist at r{BeforeRev}."
            : right == null ? $"File deleted. The right path does not exist at r{AfterRev}."
            : patch.Length == 0 ? "No text changes." : null;
    }

    private string? ReadText(ISvnRevisionReader reader, SvnTreeEntry? entry)
    {
        if (entry == null || entry.SizeBytes == 0) return "";
        var bytes = reader.ReadFile(entry.Path, checked((int)entry.SizeBytes!.Value),
            new(RepositoryFileClassifier.SniffByteCount, prefix => RepositoryFileClassifier.LooksTextContent(prefix.Span) &&
                !RepositoryFileClassifier.LooksPdfContent(prefix.Span)));
        if (bytes.Length == 0) return null;
        if (bytes is not ([0xff, 0xfe, ..] or [0xfe, 0xff, ..]) && !Utf8.IsValid(bytes))
        {
            Notice = "Text comparison supports UTF-8 and UTF-16 with a byte order mark.";
            return null;
        }
        var text = RepositoryFileClassifier.DecodeText(bytes);
        return text.Contains('\0') ? null : text.Replace("\r\n", "\n").Replace('\r', '\n');
    }
}
