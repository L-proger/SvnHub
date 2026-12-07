using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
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
    [Description("List SVN repositories visible to the authenticated SvnHub user.")]
    public static IReadOnlyList<McpRepositoryInfo> ListRepositories(
        RepositoryService repositories,
        AccessService access,
        IHttpContextAccessor httpContextAccessor)
    {
        var permissions = access.CreateEvaluationContext(GetCurrentUserId(httpContextAccessor));

        return repositories.List()
            .Select(r => (Repository: r, RootAccess: permissions.GetAccess(r.Id, "/")))
            .Where(item => item.RootAccess >= AccessLevel.Read)
            .Select(item => new McpRepositoryInfo(
                item.Repository.Name,
                item.Repository.CreatedAt,
                SvnHub.App.Support.RepositoryLabels.Normalize(item.Repository.Labels),
                item.RootAccess.ToString(),
                item.Repository.IncludeInheritedContentGrants,
                item.Repository.IncludeInheritedManagementGrants))
            .ToArray();
    }

    [McpServerTool(
        Name = "svnhub_list_tree",
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false)]
    [Description("List one repository directory at a revision, filtered by SvnHub read permissions. Omit revision or pass 0 for HEAD.")]
    public static McpTreeResult ListTree(
        [Description("Repository name.")] string repoName,
        RepositoryService repositories,
        AccessService access,
        ISvnLookClient svnlook,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Description("Repository path. Use / for root.")] string? path = null,
        [Description("Optional revision. Omit, null, or 0 means HEAD. Positive values open that exact revision.")] long? revision = null)
    {
        var permissions = access.CreateEvaluationContext(GetCurrentUserId(httpContextAccessor));
        var repo = GetRepository(repositories, repoName);
        var normalizedPath = RepositoryPath.Normalize(path);
        RequireRead(permissions, repo, normalizedPath);

        using var reader = svnlook.OpenRevision(repo.LocalPath, revision is 0 ? null : revision, cancellationToken);
        var entries = reader.ListTree(normalizedPath, recursive: false, includeSizes: false);

        var rows = entries
            .Where(e => permissions.GetAccess(repo.Id, e.Path) >= AccessLevel.Read)
            .Select(e => new McpTreeEntry(e.Name, e.Path, e.IsDirectory))
            .ToArray();

        return new McpTreeResult(repo.Name, normalizedPath, reader.Revision, rows);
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
                $"File is larger than MaxPreviewBytes ({fileSize} > {maxPreviewBytes}).");
        }

        var charLimit = Math.Clamp(maxChars ?? DefaultMaxFileChars, 1, MaxFileChars);
        // UTF-8 needs at most three bytes per UTF-16 code unit, plus a possible BOM.
        var byteLimit = Math.Max(RepositoryFileClassifier.SniffByteCount, 3 * (charLimit + 1) + 3);
        var bytes = reader.ReadFile(normalizedPath, byteLimit,
            new BinaryPrefixFilter(RepositoryFileClassifier.SniffByteCount, prefix => !RepositoryFileClassifier.LooksBinary(prefix.Span)));

        if (bytes.Length == 0 && fileSize > 0)
        {
            return McpFileReadResult.NoPreview(
                repo.Name,
                normalizedPath,
                reader.Revision,
                fileSize,
                language,
                "File appears to be binary.");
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
    [Description("Get an SVN diff for a revision and optional repository path.")]
    public static async Task<McpDiffResult> GetDiffAsync(
        [Description("Repository name.")] string repoName,
        [Description("Revision to diff.")] long revision,
        RepositoryService repositories,
        AccessService access,
        ISvnLookClient svnlook,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Description("Repository path. Use / for the whole revision.")] string? path = null,
        [Description("Maximum characters to return. Defaults to 200000 and caps at 2097152.")] int? maxChars = null)
    {
        if (revision <= 0)
        {
            throw new InvalidOperationException("Revision must be positive.");
        }

        var permissions = access.CreateEvaluationContext(GetCurrentUserId(httpContextAccessor));
        var repo = GetRepository(repositories, repoName);
        var normalizedPath = RepositoryPath.Normalize(path);
        if (!permissions.CanReadSubtree(repo.Id, normalizedPath))
            throw new UnauthorizedAccessException("Read access denied.");

        var head = await svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
        if (revision > head)
        {
            throw new InvalidOperationException($"Revision r{revision} is newer than HEAD r{head}.");
        }

        var charLimit = Math.Clamp(maxChars ?? DefaultMaxDiffChars, 1, MaxDiffChars);
        var diff = await svnlook.GetDiffAsync(repo.LocalPath, normalizedPath, revision, charLimit, cancellationToken);
        return new McpDiffResult(repo.Name, normalizedPath, revision, diff.Text, diff.Truncated);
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
    IReadOnlyList<McpTreeEntry> Entries);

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
    string Diff,
    bool Truncated);
