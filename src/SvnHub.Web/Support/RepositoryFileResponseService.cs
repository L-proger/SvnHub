using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support.Solidworks;
using System.Globalization;
using System.Security.Claims;

namespace SvnHub.Web.Support;

public sealed class RepositoryFileResponseService
{
    private readonly RepositoryService _repos;
    private readonly AccessService _access;
    private readonly ISvnLookClient _svnlook;
    private readonly SvnHubOptions _options;
    private readonly DownloadTickets _tickets;

    public RepositoryFileResponseService(
        RepositoryService repos,
        AccessService access,
        ISvnLookClient svnlook,
        SvnHubOptions options, DownloadTickets tickets)
    {
        _repos = repos;
        _access = access;
        _svnlook = svnlook;
        _options = options;
        _tickets = tickets;
    }

    public async Task<IActionResult> ServeRawAsync(
        ClaimsPrincipal user,
        HttpResponse response,
        string repoName,
        string? path,
        long? revision,
        CancellationToken cancellationToken,
        bool solidWorksPreview = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new NotFoundResult();
        }

        var normalizedPath = RepositoryPath.Normalize(path);
        if (solidWorksPreview && !ModelPreviewFileClassifier.IsSolidWorksPath(normalizedPath))
            return new NotFoundResult();
        var userId = AccessService.GetUserIdFromClaimsPrincipal(user);
        if (userId is null)
        {
            return new ForbidResult();
        }

        var repo = _repos.FindByName(repoName);
        if (repo is null || repo.IsArchived)
        {
            return new NotFoundResult();
        }

        if (_access.GetAccess(userId.Value, repo.Id, normalizedPath) < AccessLevel.Read)
        {
            return new ForbidResult();
        }

        long effectiveRevision;
        byte[] content;
        try
        {
            var headRevision = await _svnlook.GetYoungestRevisionAsync(repo.LocalPath, cancellationToken);
            effectiveRevision = ResolveRevision(revision, headRevision);
            var maxServeBytes = _options.GetEffectiveMaxPreviewBytes();
            var fileSize = await _svnlook.GetFileSizeAsync(repo.LocalPath, normalizedPath, effectiveRevision, cancellationToken);
            if (fileSize > maxServeBytes)
            {
                return new ObjectResult(BuildFileTooLargeMessage(fileSize, maxServeBytes))
                {
                    StatusCode = StatusCodes.Status413PayloadTooLarge,
                };
            }

            content = await _svnlook.CatBytesAsync(repo.LocalPath, normalizedPath, effectiveRevision, cancellationToken);
        }
        catch (Exception ex)
        {
            return new BadRequestObjectResult(ex.Message);
        }

        if (solidWorksPreview)
        {
            response.Headers.CacheControl = "private, no-store";
            response.Headers.XContentTypeOptions = "nosniff";
            var graphics = SolidWorksGraphics.Extract(content,
                normalizedPath.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase));
            return graphics is null
                ? new UnprocessableEntityResult()
                : new FileContentResult(graphics, "application/octet-stream");
        }

        var fileName = Path.GetFileName(normalizedPath);
        var contentType = RepositoryFileClassifier.GetContentTypeOrDefault(fileName);
        if (contentType.Equals("text/html", StringComparison.OrdinalIgnoreCase))
        {
            // Keep repository scripts in an opaque origin even when Raw is opened in its own tab.
            response.Headers.ContentSecurityPolicy =
                "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
                "img-src data: blob:; font-src data:; media-src data: blob:; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
            response.Headers.CacheControl = "private, no-store";
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";
        }
        contentType = RepositoryFileClassifier.NormalizeRawTextContentType(fileName, contentType, content);

        response.Headers.ETag = HttpEntityTags.WeakRepositoryFileTag(repoName, effectiveRevision, normalizedPath);
        return new FileContentResult(content, contentType);
    }

    public async Task<IActionResult> ServeDownloadAsync(HttpResponse response, string repoName, string? path,
        long? revision, string ticket, CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "private, no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (revision is not > 0 || string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(ticket))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        var normalizedPath = RepositoryPath.Normalize(path);
        var repo = _repos.FindByName(repoName);
        if (repo is null || repo.IsArchived ||
            _tickets.Read(ticket, repo.Id, normalizedPath, revision.Value) is not { } grant ||
            _access.GetAccess(grant.UserId, repo.Id, normalizedPath) < AccessLevel.Read)
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        using var reader = _svnlook.OpenRevision(repo.LocalPath, revision.Value, cancellationToken);
        if (reader.GetEntry(normalizedPath)?.SizeBytes is not long length) return new NotFoundResult();
        var fileName = Path.GetFileName(normalizedPath);
        response.ContentType = grant.MimeType;
        response.ContentLength = length;
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(fileName);
        response.GetTypedHeaders().ContentDisposition = disposition;
        response.Headers.XContentTypeOptions = "nosniff";
        if (!HttpMethods.IsHead(response.HttpContext.Request.Method))
            await reader.CopyFileToAsync(normalizedPath, response.Body);
        return new EmptyResult();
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

        return unit == 0
            ? $"{bytes} {units[unit]}"
            : string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", size, units[unit]);
    }
}
