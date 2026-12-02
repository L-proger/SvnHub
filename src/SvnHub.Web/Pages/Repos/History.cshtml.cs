using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[Authorize]
public sealed class HistoryModel : PageModel
{
    private readonly RepositoryService _repos;
    private readonly RepositoryManagementService _management;
    private readonly AccessService _access;
    private readonly ISvnLookClient _svnlook;

    public HistoryModel(RepositoryService repos, AccessService access, ISvnLookClient svnlook, RepositoryManagementService management)
    {
        _repos = repos;
        _management = management;
        _access = access;
        _svnlook = svnlook;
    }

    public bool CanOpenSettings { get; private set; }
    public string RepoName { get; private set; } = "";
    public string Path { get; private set; } = "/";
    public string ParentPath { get; private set; } = "/";
    public long HeadRevision { get; private set; }
    public long Revision { get; private set; }
    public long? ViewRevision { get; private set; }
    public bool IsDirectory { get; private set; }
    public int Limit { get; private set; } = 50;
    public string? Error { get; private set; }

    public IReadOnlyList<HistoryRow> Rows { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(string repoName, string? path, long? rev, int limit = 50, CancellationToken cancellationToken = default)
    {
        RepoName = repoName;
        Path = Normalize(path);
        ParentPath = GetParent(Path);
        ViewRevision = rev;
        Limit = Math.Clamp(limit, 1, 500);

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

        var permissions = _access.CreateEvaluationContext(userId.Value);
        if (permissions.GetAccess(repo.Id, Path) < AccessLevel.Read)
        {
            return Forbid();
        }

        CanOpenSettings = _management.CanAdminRepository(userId.Value, repo.Id);
        try
        {
            HeadRevision = await _svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
            Revision = ResolveRevision(rev, HeadRevision);
            IsDirectory = await DetectIsDirectoryAsync(repo.LocalPath, Path, Revision, cancellationToken);
            using var reader = _svnlook.OpenRevision(repo.LocalPath, Revision, cancellationToken);
            var history = reader.History(Path, Limit);

            if (history.Count == 0)
            {
                Rows = [];
                return Page();
            }

            var now = DateTimeOffset.UtcNow;

            HistoryRow LoadOne(SvnHistoryEntry entry)
            {
                try
                {
                    var (dt, log, author) = reader.Info(entry.Revision);
                    return new HistoryRow(
                        Revision: entry.Revision,
                        Author: string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
                        Age: IndexModel.FormatUpdatedAgo(dt, now),
                        Date: dt,
                        Message: CommitMessageFormatter.FirstLine(log, 80),
                        ChangedPath: entry.Path
                    );
                }
                catch (InvalidOperationException)
                {
                    return new HistoryRow(
                        Revision: entry.Revision,
                        Author: null,
                        Age: null,
                        Date: null,
                        Message: null,
                        ChangedPath: entry.Path
                    );
                }
            }

            Rows = history.Where(e => permissions.GetAccess(repo.Id, e.Path) >= AccessLevel.Read).Select(LoadOne).ToArray();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }

        return Page();
    }

    public sealed record HistoryRow(long Revision, string? Author, string? Age, DateTimeOffset? Date, string? Message, string? ChangedPath);

    private static string Normalize(string? path) => RepositoryPath.Normalize(path);

    private static string GetParent(string path) => RepositoryPath.GetParent(path);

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

    private async Task<bool> DetectIsDirectoryAsync(string repoLocalPath, string path, long revision, CancellationToken cancellationToken)
    {
        if (path == "/")
        {
            return true;
        }

        try
        {
            _ = await _svnlook.GetFileSizeAsync(repoLocalPath, path, revision, cancellationToken);
            return false;
        }
        catch
        {
            try
            {
                _ = await _svnlook.ListTreeAsync(repoLocalPath, path, revision, cancellationToken);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
