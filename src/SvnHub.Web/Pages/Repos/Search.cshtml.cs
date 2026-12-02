using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[Authorize]
public sealed class SearchModel(RepositoryService repos, AccessService access, RepositoryManagementService management,
    ISvnLookClient svn, SvnHubOptions options, ILogger<SearchModel> logger) : PageModel
{
    public const int FileResultLimit = 50;
    public const int MatchingLineLimit = 10;
    private static readonly BinaryPrefixFilter TextFilter = new(RepositoryFileClassifier.SniffByteCount,
        bytes => !RepositoryFileClassifier.LooksBinary(bytes.Span) && !RepositoryFileClassifier.LooksPdfContent(bytes.Span));
    public string RepoName { get; private set; } = "";
    public string Folder { get; private set; } = "/";
    public string Query { get; private set; } = "";
    public long Revision { get; private set; }
    public bool CanOpenSettings { get; private set; }
    public int MaxFileBytes => options.MaxSearchFileBytes;
    public List<FileResult> Results { get; } = [];
    public string? Error { get; private set; }

    public sealed record FileResult(string Path, IReadOnlyList<SnippetLine> Lines);
    public sealed record SnippetLine(int Number, string Text);

    public IActionResult OnGet(string repoName, string? path, string? q, long? rev, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (AccessService.GetUserIdFromClaimsPrincipal(User) is not Guid userId) return Forbid();
        var repo = repos.FindByName(repoName);
        if (repo is null) return NotFound();

        Folder = RepositoryPath.Normalize(path);
        var permissions = access.CreateEvaluationContext(userId);
        if (permissions.GetAccess(repo.Id, Folder) < AccessLevel.Read) return Forbid();
        if (!ModelState.IsValid || rev < 0) return BadRequest();
        RepoName = repo.Name;
        CanOpenSettings = management.CanAdminRepository(userId, repo.Id);
        Query = q?.Trim() ?? "";
        try
        {
            using var reader = svn.OpenRevision(repo.LocalPath, rev, cancellationToken);
            Revision = reader.Revision;
            if (Revision > reader.YoungestRevision) return BadRequest();
            if (Query.Length == 0 || Revision == 0) return Page();

            var timer = Stopwatch.StartNew();
            var entries = reader.ListTree(Folder, recursive: true, includeSizes: true);
            var listMs = timer.ElapsedMilliseconds;
            Response.Headers.Append("Server-Timing", $"svn_list;dur={listMs}");
            var candidates = entries.Where(e => !e.IsDirectory && e.SizeBytes is > 0 && e.SizeBytes <= MaxFileBytes &&
                RepositoryPath.Normalize(e.Path) == e.Path &&
                permissions.GetAccess(repo.Id, e.Path) >= AccessLevel.Read && !RepositoryFileClassifier.IsKnownBinarySearchPath(e.Path));
            foreach (var entry in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = SearchFile(reader, entry, cancellationToken);
                if (match != null) Results.Add(match);
                if (Results.Count == FileResultLimit) break;
            }
            Response.Headers.Append("Server-Timing", $"content_scan;dur={timer.ElapsedMilliseconds - listMs}");
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "SVN content search stopped for {Repository} at r{Revision}", repoName, Revision);
            Error = "Search stopped because SVN could not read the repository. Results may be incomplete.";
        }
        return Page();
    }

    private FileResult? SearchFile(ISvnRevisionReader readerSession, SvnTreeEntry entry, CancellationToken cancellationToken)
    {
        var bytes = readerSession.ReadFile(entry.Path, checked((int)entry.SizeBytes!.Value), TextFilter);
        if (bytes.Length == 0) return null;
        var content = RepositoryFileClassifier.DecodeText(bytes);
        if (!content.Contains(Query, StringComparison.OrdinalIgnoreCase) || content.Contains('\0')) return null;

        using var reader = new StringReader(content);
        var lines = new List<SnippetLine>();
        string? previous = null;
        var lastMatch = -1;
        var matches = 0;
        for (var number = 1; reader.ReadLine() is { } line; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hit = line.IndexOf(Query, StringComparison.OrdinalIgnoreCase);
            if (hit >= 0 && matches < MatchingLineLimit)
            {
                if (previous is not null && (lines.Count == 0 || lines[^1].Number < number - 1))
                    lines.Add(Snippet(number - 1, previous, 0));
                lines.Add(Snippet(number, line, hit));
                lastMatch = number;
                matches++;
            }
            else if (number == lastMatch + 1)
            {
                lines.Add(Snippet(number, line, 0));
                if (matches == MatchingLineLimit) break;
            }
            previous = line;
        }
        return matches > 0 ? new FileResult(entry.Path, lines) : null;
    }

    private SnippetLine Snippet(int number, string line, int hit)
    {
        var start = Math.Max(0, hit - 100);
        var end = Math.Min(line.Length, Math.Max(start + 240, hit + Query.Length + 100));
        var text = (start > 0 ? "…" : "") + line[start..end] + (end < line.Length ? "…" : "");
        return new SnippetLine(number, text);
    }
}
