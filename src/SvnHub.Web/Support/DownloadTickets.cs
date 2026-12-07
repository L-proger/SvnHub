using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace SvnHub.Web.Support;

public sealed class DownloadTickets(IDataProtectionProvider protection)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private ITimeLimitedDataProtector ForDownload(Guid repositoryId, string path, long revision, DownloadKind kind) =>
        protection.CreateProtector(kind == DownloadKind.FolderArchive ? "SvnHub.FolderArchive.v1" : "SvnHub.RawFile.v1", repositoryId.ToString("N"), path,
            revision.ToString(CultureInfo.InvariantCulture)).ToTimeLimitedDataProtector();

    public (string Ticket, DateTimeOffset ExpiresAt) Issue(Guid userId, Guid repositoryId, string path, long revision, string mimeType, DownloadKind kind = DownloadKind.RawFile)
    {
        var expiresAt = DateTimeOffset.UtcNow + Lifetime;
        var payload = JsonSerializer.Serialize(new DownloadGrant(userId, mimeType));
        return (ForDownload(repositoryId, path, revision, kind).Protect(payload, expiresAt), expiresAt);
    }

    public DownloadGrant? Read(string ticket, Guid repositoryId, string path, long revision, DownloadKind kind = DownloadKind.RawFile)
    {
        try
        {
            var payload = ForDownload(repositoryId, path, revision, kind).Unprotect(ticket);
            return JsonSerializer.Deserialize<DownloadGrant>(payload);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

public sealed record DownloadGrant(Guid UserId, string MimeType);

public enum DownloadKind { RawFile, FolderArchive }
