using System.Text;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Infrastructure.System.Native;

namespace SvnHub.Infrastructure.System;

public sealed class SvnLookClient : ISvnLookClient
{
    public ISvnRevisionReader OpenRevision(string repoLocalPath, long? revision, CancellationToken cancellationToken = default)
        => new SvnRepository(repoLocalPath, revision, cancellationToken);

    private static Task<T> Read<T>(string path, long? revision, CancellationToken ct, Func<SvnRepository, T> read)
    {
        using var repository = new SvnRepository(path, revision, ct);
        return Task.FromResult(read(repository));
    }

    public Task<string> GetRepositoryUuidAsync(string repoLocalPath, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, 0, cancellationToken, r => r.Uuid());

    public Task<long> GetYoungestRevisionAsync(string repoLocalPath, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, null, cancellationToken, r => r.Revision);

    public Task<DateTimeOffset> GetHeadChangedAtAsync(string repoLocalPath, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, null, cancellationToken, r => r.Date());

    public Task<long> GetLastChangedRevisionAsync(string repoLocalPath, string path, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.LastChangedRevision(path));

    public Task<DateTimeOffset> GetRevisionDateAsync(string repoLocalPath, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.Date());

    public Task<string> GetRevisionLogAsync(string repoLocalPath, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.RevisionProperty("svn:log").TrimEnd());

    public Task<string> GetRevisionAuthorAsync(string repoLocalPath, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.RevisionProperty("svn:author").Trim());

    public Task<long> GetFileSizeAsync(string repoLocalPath, string filePath, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.FileSize(filePath));

    public Task<IReadOnlyList<SvnTreeEntry>> ListTreeAsync(string repoLocalPath, string path, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.ListTree(path, false, false));

    public Task<IReadOnlyList<SvnTreeEntry>> ListTreeRecursiveAsync(string repoLocalPath, string path, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.ListTree(path, true, false));

    public Task<IReadOnlyList<SvnTreeEntry>> ListTreeWithSizesAsync(string repoLocalPath, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.ListTree("/", true, true));

    public async Task<string> CatAsync(string repoLocalPath, string filePath, long revision, CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream(await CatBytesAsync(repoLocalPath, filePath, revision, cancellationToken));
        using var text = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return text.ReadToEnd();
    }

    public Task<byte[]> CatBytesAsync(string repoLocalPath, string filePath, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.ReadAll(filePath));

    public Task<byte[]> CatPrefixBytesAsync(string repoLocalPath, string filePath, long revision, int maxBytes,
        CancellationToken cancellationToken = default, BinaryPrefixFilter? filter = null)
        => Read(repoLocalPath, revision, cancellationToken, r => r.ReadFile(filePath, maxBytes, filter));

    public Task<IReadOnlyList<SvnProperty>> GetPropertiesAsync(string repoLocalPath, string path, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.Properties(path));

    public Task<string?> GetPropertyValueAsync(string repoLocalPath, string path, long revision, string propertyName, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.Property(path, propertyName));

    public Task<IReadOnlyList<SvnHistoryEntry>> GetHistoryAsync(string repoLocalPath, string path, long revision, int limit, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.History(path, limit));

    public Task<SvnDiff> GetDiffAsync(string repoLocalPath, string path, long revision, int maxChars, CancellationToken cancellationToken = default)
    {
        using var client = new SvnClient(cancellationToken);
        return Task.FromResult(client.Diff(repoLocalPath, path, revision, maxChars));
    }

    public Task<IReadOnlyList<SvnChangedPath>> GetChangedPathsAsync(string repoLocalPath, long revision, CancellationToken cancellationToken = default)
        => Read(repoLocalPath, revision, cancellationToken, r => r.ChangedPaths());
}
