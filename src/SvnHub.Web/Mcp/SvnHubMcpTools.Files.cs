using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Web.Support;

namespace SvnHub.Web.Mcp;

public sealed partial class SvnHubMcpTools
{
    [McpServerTool(Name = "svnhub_get_file_link", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Download any original SVN file outside model context. Returns a ten-minute RAW resource link pinned to the resolved revision. Fetch it with HTTP GET; no additional credentials are needed. Omit revision or use 0 for HEAD.")]
    public static CallToolResult GetFileLink(string repoName, string path, RepositoryService repositories, AccessService access,
        ISvnLookClient svnlook, DownloadTickets tickets, LinkGenerator links, IHttpContextAccessor http,
        CancellationToken cancellationToken, long? revision = null)
    {
        var normalized = NormalizeFilePath(path);
        var userId = GetCurrentUserId(http);
        var repo = GetRepository(repositories, repoName);
        RequireRead(access.CreateEvaluationContext(userId), repo, normalized);
        using var reader = svnlook.OpenRevision(repo.LocalPath, revision is 0 ? null : revision, cancellationToken);
        var size = reader.GetEntry(normalized)?.SizeBytes ?? throw new McpException("File not found.");
        var format = RepositoryFileClassifier.Identify(normalized, reader.ReadFile(normalized, RepositoryFileClassifier.SniffByteCount));
        var (ticket, expiresAt) = tickets.Issue(userId, repo.Id, normalized, reader.Revision, format.MimeType);
        var uri = links.GetUriByPage(http.HttpContext!, "/Repos/Raw", values: new { repoName = repo.Name,
            path = normalized.TrimStart('/'), rev = reader.Revision, ticket })
            ?? throw new InvalidOperationException("RAW file route is unavailable.");
        return new() { Content = [new ResourceLinkBlock
        {
            Uri = uri, Name = Path.GetFileName(normalized), Size = size,
            MimeType = format.MimeType,
            Description = $"Original file at r{reader.Revision}. URL expires at {expiresAt:O}."
        }] };
    }

    [McpServerTool(Name = "svnhub_get_archive_link", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Download a folder or an entire repository as one ZIP using the same export as Download ZIP in Files. Returns a ten-minute resource link. Fetch it with HTTP GET without additional credentials. Requires read access to the entire subtree. Omit revision or use 0 to pin the current HEAD. Unpinned svn:externals resolve at download time.")]
    public static CallToolResult GetArchiveLink(string repoName, RepositoryService repositories, AccessService access,
        ISvnLookClient svnlook, DownloadTickets tickets, LinkGenerator links, IHttpContextAccessor http,
        CancellationToken cancellationToken, [Description("Folder path. Omit or use / for the repository root.")] string path = "/",
        long? revision = null)
    {
        var folder = NormalizeFilePath(path);
        var userId = GetCurrentUserId(http);
        var repo = GetRepository(repositories, repoName);
        if (!access.CreateEvaluationContext(userId).CanReadSubtree(repo.Id, folder))
            throw new McpException("Read access to the entire folder is required.");
        using var reader = svnlook.OpenRevision(repo.LocalPath, revision is 0 ? null : revision, cancellationToken);
        if (reader.GetEntry(folder)?.IsDirectory != true)
            throw new McpException("Folder not found. For a single file use svnhub_get_file_link.");

        const string mimeType = "application/zip";
        var (ticket, expiresAt) = tickets.Issue(userId, repo.Id, folder, reader.Revision, mimeType, DownloadKind.FolderArchive);
        var uri = links.GetUriByPage(http.HttpContext!, "/Repos/Archive", values: new { repoName = repo.Name,
            path = RepositoryPath.ToRouteValue(folder), rev = reader.Revision, ticket })
            ?? throw new InvalidOperationException("Archive route is unavailable.");
        return new() { Content = [new ResourceLinkBlock
        {
            Uri = uri, Name = (folder == "/" ? repo.Name : Path.GetFileName(folder)) + ".zip", MimeType = mimeType,
            Description = $"ZIP of {repo.Name}{folder} at r{reader.Revision}. URL expires at {expiresAt:O}."
        }] };
    }

    [McpServerTool(Name = "svnhub_view_image", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("View an original PNG, JPEG, GIF, WebP or BMP as image content. Use only for visual inspection. For downloading or processing a file use svnhub_get_file_link. Omit revision or use 0 for HEAD.")]
    public static CallToolResult ViewImage(string repoName, string path, RepositoryService repositories, AccessService access,
        ISvnLookClient svnlook, SvnHubOptions options, IHttpContextAccessor http, CancellationToken cancellationToken, long? revision = null)
    {
        var normalized = NormalizeFilePath(path);
        var repo = GetRepository(repositories, repoName);
        RequireRead(access.CreateEvaluationContext(GetCurrentUserId(http)), repo, normalized);
        using var reader = svnlook.OpenRevision(repo.LocalPath, revision is 0 ? null : revision, cancellationToken);
        var size = reader.GetEntry(normalized)?.SizeBytes ?? throw new McpException("File not found.");
        if (size > Math.Min(options.GetEffectiveMaxPreviewBytes(), Array.MaxLength))
            throw new McpException("Image exceeds MaxPreviewBytes. Use svnhub_get_file_link for the original.");
        RepositoryFileFormat? format = null;
        var bytes = reader.ReadFile(normalized, checked((int)size), new BinaryPrefixFilter(RepositoryFileClassifier.SniffByteCount,
            prefix => (format = RepositoryFileClassifier.Identify(normalized, prefix.Span)).IsViewableImage));
        if (format?.IsViewableImage != true)
            throw new McpException("Unrecognized image format. Use svnhub_get_file_link for the original.");
        return new() { Content = [ImageContentBlock.FromBytes(bytes, format.MimeType)] };
    }

    private static string NormalizeFilePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Split('/').Any(segment => segment is "." or ".."))
            throw new McpException("Use a repository path without dot segments.");
        return RepositoryPath.Normalize(path);
    }
}
