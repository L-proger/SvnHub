using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.Storage;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Mcp;

[Authorize]
[McpServerToolType]
public sealed partial class SvnHubMcpTools
{
    private const int DefaultMaxFileChars = 200_000;
    private const int MaxFileChars = 1_000_000;
    private const int DefaultMaxDiffChars = 200_000;
    private const int MaxDiffChars = 2 * 1024 * 1024;

    [McpServerTool(
        Name = "svnhub_list_repositories",
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false)]
    [Description("Count or list SVN repositories visible to the authenticated user. To answer how many repositories there are, call with limit=0 and read total. For a list, items contains a page sorted by repository name. Increase offset by the number of items returned to read the next page.")]
    public static McpRepositoryPage ListRepositories(
        IPortalStore portal,
        IHttpContextAccessor httpContextAccessor,
        [Description("Maximum number of items. Defaults to 25. Use 0 for count only. Maximum 100.")] int limit = 25,
        [Description("Number of visible repositories to skip. Defaults to 0.")] int offset = 0,
        [Description("Exact repository label, case-insensitive.")] string? label = null,
        [Description("Substring of the repository name, case-insensitive.")] string? nameContains = null)
    {
        ValidatePage(limit, offset);
        label = NullIfWhiteSpace(label);
        nameContains = NullIfWhiteSpace(nameContains);
        var userId = GetCurrentUserId(httpContextAccessor);
        var snapshot = portal.Read();
        var permissions = RepositoryAccessEvaluator.CreateContext(snapshot, userId);
        var visible = snapshot.Repositories
            .Where(r => nameContains is null || r.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            .Where(r => label is null || RepositoryLabels.Contains(r.Labels, label))
            .Select(r => (Repository: r, RootAccess: permissions.GetAccess(r.Id, "/")))
            .Where(item => item.RootAccess >= AccessLevel.Read);
        if (limit == 0) return new(visible.Count(), []);

        var repositories = visible.ToArray();
        var items = repositories
            .OrderBy(item => item.Repository.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Repository.Id)
            .Skip(offset)
            .Take(limit)
            .Select(item => new McpRepositoryInfo(
                item.Repository.Name,
                item.Repository.CreatedAt,
                RepositoryLabels.Normalize(item.Repository.Labels),
                item.RootAccess.ToString(),
                item.Repository.IncludeInheritedContentGrants,
                item.Repository.IncludeInheritedManagementGrants))
            .ToArray();
        return new(repositories.Length, items);
    }

    [McpServerTool(
        Name = "svnhub_list_tree",
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false)]
    [Description("List immediate readable children of a directory. Use limit=0 for total only. For one known path use svnhub_stat_path.")]
    public static McpTreeResult ListTree(
        [Description("Repository name.")] string repoName,
        RepositoryService repositories,
        AccessService access,
        ISvnLookClient svnlook,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Description("Repository path. Use / for root.")] string? path = null,
        [Description("Optional revision. Omit, null, or 0 means HEAD. Positive values open that exact revision.")] long? revision = null,
        [Description("Page size, 0 to 100.")] int limit = 25,
        [Description("Number of entries to skip.")] int offset = 0)
    {
        ValidatePage(limit, offset);
        var permissions = access.CreateEvaluationContext(GetCurrentUserId(httpContextAccessor));
        var repo = GetRepository(repositories, repoName);
        var normalizedPath = RepositoryPath.Normalize(path);
        RequireRead(permissions, repo, normalizedPath);

        using var reader = svnlook.OpenRevision(repo.LocalPath, revision is 0 ? null : revision, cancellationToken);
        var entries = reader.ListTree(normalizedPath, recursive: false, includeSizes: false);

        var visible = entries.Where(e => permissions.GetAccess(repo.Id, e.Path) >= AccessLevel.Read);
        var (total, page) = TakePage(visible, limit, offset);
        var rows = page.Select(e => new McpTreeEntry(e.Name, e.Path, e.IsDirectory)).ToArray();
        return new(repo.Name, normalizedPath, reader.Revision, total, rows);
    }

    [McpServerTool(Name = "svnhub_stat_path", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Inspect an SVN path and its available actions without fetching contents. Files include size, detected format and MIME type. A folder offers get_archive_link when its entire subtree is readable. Omit revision or pass 0 for HEAD.")]
    public static McpPathStat StatPath(string repoName, string path, RepositoryService repositories, AccessService access,
        ISvnLookClient svnlook, SvnHubOptions options, IHttpContextAccessor http, CancellationToken cancellationToken, long? revision = null)
    {
        var normalizedPath = NormalizeFilePath(path);
        var repo = GetRepository(repositories, repoName);
        var permissions = access.CreateEvaluationContext(GetCurrentUserId(http));
        RequireRead(permissions, repo, normalizedPath);
        using var reader = svnlook.OpenRevision(repo.LocalPath, revision is 0 ? null : revision, cancellationToken);
        var entry = reader.GetEntry(normalizedPath);
        if (entry is null) return new(reader.Revision, false, null, null);
        if (entry.SizeBytes is not long size)
            return new(reader.Revision, true, "directory", null,
                AvailableActions: permissions.CanReadSubtree(repo.Id, normalizedPath) ? ["get_archive_link"] : []);
        var format = RepositoryFileClassifier.Identify(normalizedPath, reader.ReadFile(normalizedPath, RepositoryFileClassifier.SniffByteCount));
        string[] actions = ["download"];
        if (size <= options.GetEffectiveMaxPreviewBytes())
        {
            if (format.IsViewableImage && size <= Array.MaxLength) actions = ["view_image", "download"];
            else if (format.IsText) actions = ["read_file", "download"];
        }
        return new(reader.Revision, true, "file", size, format.Format, format.MimeType, actions);
    }

    [McpServerTool(
        Name = "svnhub_read_file",
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false)]
    [Description("Read a text file from a repository. Binary and oversized files return metadata without contents. Omit revision or pass 0 for HEAD.")]
    public static McpFileReadResult ReadFile(
        [Description("Repository name.")] string repoName,
        [Description("File path inside the repository.")] string path,
        RepositoryService repositories,
        AccessService access,
        ISvnLookClient svnlook,
        SvnHubOptions options,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Description("Optional revision. Omit, null, or 0 means HEAD. Positive values open that exact revision.")] long? revision = null,
        [Description("Maximum characters to return. Defaults to 200000 and caps at 1000000.")] int? maxChars = null)
    {
        var permissions = access.CreateEvaluationContext(GetCurrentUserId(httpContextAccessor));
        var repo = GetRepository(repositories, repoName);
        var normalizedPath = RepositoryPath.Normalize(path);
        if (normalizedPath == "/")
        {
            throw new InvalidOperationException("File path is required.");
        }

        RequireRead(permissions, repo, normalizedPath);

        using var reader = svnlook.OpenRevision(repo.LocalPath, revision is 0 ? null : revision, cancellationToken);
        var fileSize = reader.GetEntry(normalizedPath)?.SizeBytes ?? throw new InvalidOperationException("File not found.");
        var maxPreviewBytes = options.GetEffectiveMaxPreviewBytes();
        var language = RepositoryFileClassifier.GuessLanguage(normalizedPath);

        if (fileSize > maxPreviewBytes)
        {
            return McpFileReadResult.NoPreview(
                repo.Name,
                normalizedPath,
                reader.Revision,
                fileSize,
                language,
                $"File is larger than MaxPreviewBytes ({fileSize} > {maxPreviewBytes}). Use svnhub_get_file_link to download.");
        }

        var charLimit = Math.Clamp(maxChars ?? DefaultMaxFileChars, 1, MaxFileChars);
        // UTF-8 needs at most three bytes per UTF-16 code unit, plus a possible BOM.
        var byteLimit = Math.Max(RepositoryFileClassifier.SniffByteCount, 3 * (charLimit + 1) + 3);
        RepositoryFileFormat? detected = fileSize == 0 ? RepositoryFileClassifier.Identify(normalizedPath, []) : null;
        var bytes = reader.ReadFile(normalizedPath, byteLimit,
            new BinaryPrefixFilter(RepositoryFileClassifier.SniffByteCount, prefix =>
                (detected = RepositoryFileClassifier.Identify(normalizedPath, prefix.Span)).IsText));

        if (detected is { IsText: false })
        {
            return McpFileReadResult.NoPreview(
                repo.Name,
                normalizedPath,
                reader.Revision,
                fileSize,
                language,
                detected.IsViewableImage
                    ? $"Image ({detected.MimeType}). Use svnhub_view_image to view or svnhub_get_file_link to download."
                    : $"Binary file ({detected.Format}). Use svnhub_get_file_link to download.");
        }

        var content = RepositoryFileClassifier.DecodeText(bytes);
        var truncated = content.Length > charLimit;
        if (truncated)
        {
            content = content[..(char.IsHighSurrogate(content[charLimit - 1]) ? charLimit - 1 : charLimit)];
        }

        return new McpFileReadResult(
            repo.Name,
            normalizedPath,
            reader.Revision,
            fileSize,
            language,
            PreviewAvailable: true,
            Reason: null,
            Content: content,
            Truncated: truncated);
    }

    [McpServerTool(
        Name = "svnhub_get_history",
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false)]
    [Description("Get recent SVN history for a repository path.")]
    public static IReadOnlyList<McpHistoryEntry> GetHistory(
        [Description("Repository name.")] string repoName,
        RepositoryService repositories,
        AccessService access,
        ISvnLookClient svnlook,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Description("Repository path. Use / for root.")] string? path = null,
        [Description("Maximum history entries. Defaults to 50 and caps at 100.")] int? limit = null)
    {
        var permissions = access.CreateEvaluationContext(GetCurrentUserId(httpContextAccessor));
        var repo = GetRepository(repositories, repoName);
        var normalizedPath = RepositoryPath.Normalize(path);
        RequireRead(permissions, repo, normalizedPath);

        using var reader = svnlook.OpenRevision(repo.LocalPath, null, cancellationToken);
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var history = reader.VisibleHistory(normalizedPath, take, repo.Id, permissions);

        var rows = new List<McpHistoryEntry>(history.Count);
        foreach (var entry in history)
        {
            DateTimeOffset? date = null;
            string? author = null;
            string? message = null;

            try
            {
                var info = reader.Info(entry.Revision);
                date = info.Date;
                author = NullIfWhiteSpace(info.Author);
                message = FirstLineOrNull(info.Log);
            }
            catch (InvalidOperationException)
            {
                // Keep the history row even when extra revision metadata is unavailable.
            }

            rows.Add(new McpHistoryEntry(entry.Revision, entry.Path, date, author, message));
        }

        return rows;
    }

    [McpServerTool(
        Name = "svnhub_get_diff",
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false)]
    [Description("List changed paths and actions in one revision. Use view=patch only when you need the actual changed lines.")]
    public static async Task<McpDiffResult> GetDiffAsync(
        [Description("Repository name.")] string repoName,
        [Description("Revision to diff.")] long revision,
        RepositoryService repositories,
        AccessService access,
        ISvnLookClient svnlook,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Description("Repository path. Use / for the whole revision.")] string? path = null,
        [Description("Maximum characters to return. Defaults to 200000 and caps at 2097152. Only for view=patch.")] int? maxChars = null,
        [Description("files (default) or patch.")] string view = "files",
        [Description("Files per page, 0 to 100. Use 0 for total only.")] int limit = 25,
        [Description("Number of changed entries to skip in files view.")] int offset = 0)
    {
        if (revision <= 0)
        {
            throw new InvalidOperationException("Revision must be positive.");
        }

        var permissions = access.CreateEvaluationContext(GetCurrentUserId(httpContextAccessor));
        var repo = GetRepository(repositories, repoName);
        var normalizedPath = RepositoryPath.Normalize(path);
        if (string.Equals(view, "files", StringComparison.OrdinalIgnoreCase))
        {
            ValidatePage(limit, offset);
            RequireRead(permissions, repo, normalizedPath);
            using var reader = svnlook.OpenRevision(repo.LocalPath, revision, cancellationToken);
            var prefix = normalizedPath == "/" ? "/" : normalizedPath + "/";
            var visible = reader.ChangedPaths()
                .Where(c => c.Path == normalizedPath || c.Path.StartsWith(prefix, StringComparison.Ordinal))
                .Where(c => permissions.GetAccess(repo.Id, c.Path) >= AccessLevel.Read);
            var (total, page) = TakePage(visible, limit, offset);
            var files = page
                .Select(c => c.Action is "A" or "D" ? c : c with { Action = "M" }).ToArray();
            return new(repo.Name, normalizedPath, revision, Total: total, Files: files);
        }
        if (!string.Equals(view, "patch", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use files or patch for view.");
        if (!permissions.CanReadSubtree(repo.Id, normalizedPath))
            throw new UnauthorizedAccessException("Read access denied.");

        var head = await svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
        if (revision > head)
        {
            throw new InvalidOperationException($"Revision r{revision} is newer than HEAD r{head}.");
        }

        var charLimit = Math.Clamp(maxChars ?? DefaultMaxDiffChars, 1, MaxDiffChars);
        var diff = await svnlook.GetDiffAsync(repo.LocalPath, normalizedPath, revision, charLimit, cancellationToken);
        return new McpDiffResult(repo.Name, normalizedPath, revision, Diff: diff.Text, Truncated: diff.Truncated);
    }

    private static (int Total, List<T> Items) TakePage<T>(IEnumerable<T> visible, int limit, int offset)
    {
        var page = new List<T>(limit);
        var total = 0;
        foreach (var entry in visible)
        {
            if (total >= offset && page.Count < limit) page.Add(entry);
            total++;
        }
        return (total, page);
    }

    private static void ValidatePage(int limit, int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
    }

    private static Guid GetCurrentUserId(IHttpContextAccessor httpContextAccessor)
    {
        var user = httpContextAccessor.HttpContext?.User;
        var userId = user is null ? null : AccessService.GetUserIdFromClaimsPrincipal(user);
        if (userId is null)
        {
            throw new UnauthorizedAccessException("Authenticated SvnHub user is required.");
        }

        return userId.Value;
    }

    private static Repository GetRepository(RepositoryService repositories, string repoName)
    {
        var repo = repositories.FindByName(repoName);
        if (repo is null || repo.IsArchived)
        {
            throw new InvalidOperationException("Repository not found.");
        }

        return repo;
    }

    private static void RequireRead(RepositoryAccessEvaluator.EvaluationContext permissions, Repository repository, string path)
    {
        if (permissions.GetAccess(repository.Id, path) < AccessLevel.Read)
        {
            throw new UnauthorizedAccessException("Read access denied.");
        }
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? FirstLineOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
    }
}

public sealed record McpRepositoryPage(int Total, IReadOnlyList<McpRepositoryInfo> Items);

public sealed record McpRepositoryInfo(
    string Name,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string> Labels,
    string RootAccess,
    bool InheritedContentGrants,
    bool InheritedManagementGrants);

public sealed record McpTreeResult(
    string Repository,
    string Path,
    long Revision,
    int Total,
    IReadOnlyList<McpTreeEntry> Entries);

public sealed record McpPathStat(long Revision, bool Exists, string? Kind, long? SizeBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Format = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MimeType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? AvailableActions = null);

public sealed record McpTreeEntry(string Name, string Path, bool IsDirectory);

public sealed record McpFileReadResult(
    string Repository,
    string Path,
    long Revision,
    long SizeBytes,
    string Language,
    bool PreviewAvailable,
    string? Reason,
    string? Content,
    bool Truncated)
{
    public static McpFileReadResult NoPreview(
        string repository,
        string path,
        long revision,
        long sizeBytes,
        string language,
        string reason) =>
        new(repository, path, revision, sizeBytes, language, false, reason, null, false);
}

public sealed record McpHistoryEntry(
    long Revision,
    string Path,
    DateTimeOffset? Date,
    string? Author,
    string? Message);

public sealed record McpDiffResult(
    string Repository,
    string Path,
    long Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Total = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SvnChangedPath>? Files = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Diff = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Truncated = null);
