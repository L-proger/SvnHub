using SvnHub.Domain;

namespace SvnHub.App.System;

public interface ISvnLookClient
{
    ISvnRevisionReader OpenRevision(string repoLocalPath, long? revision, CancellationToken cancellationToken = default);

    Task<string> GetRepositoryUuidAsync(string repoLocalPath, CancellationToken cancellationToken = default);

    Task<long> GetYoungestRevisionAsync(string repoLocalPath, CancellationToken cancellationToken = default);

    Task<DateTimeOffset> GetHeadChangedAtAsync(string repoLocalPath, CancellationToken cancellationToken = default);

    Task<long> GetLastChangedRevisionAsync(
        string repoLocalPath,
        string path,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<DateTimeOffset> GetRevisionDateAsync(
        string repoLocalPath,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<string> GetRevisionLogAsync(
        string repoLocalPath,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<string> GetRevisionAuthorAsync(
        string repoLocalPath,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<long> GetFileSizeAsync(
        string repoLocalPath,
        string filePath,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<IReadOnlyList<SvnTreeEntry>> ListTreeAsync(
        string repoLocalPath,
        string path,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<IReadOnlyList<SvnTreeEntry>> ListTreeRecursiveAsync(
        string repoLocalPath,
        string path,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<IReadOnlyList<SvnTreeEntry>> ListTreeWithSizesAsync(
        string repoLocalPath, long revision, CancellationToken cancellationToken = default);

    Task<string> CatAsync(
        string repoLocalPath,
        string filePath,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<byte[]> CatBytesAsync(
        string repoLocalPath,
        string filePath,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<byte[]> CatPrefixBytesAsync(
        string repoLocalPath,
        string filePath,
        long revision,
        int maxBytes,
        CancellationToken cancellationToken = default,
        BinaryPrefixFilter? filter = null
    );

    Task<IReadOnlyList<SvnProperty>> GetPropertiesAsync(
        string repoLocalPath,
        string path,
        long revision,
        CancellationToken cancellationToken = default
    );

    Task<string?> GetPropertyValueAsync(
        string repoLocalPath,
        string path,
        long revision,
        string propertyName,
        CancellationToken cancellationToken = default
    );

    Task<IReadOnlyList<SvnHistoryEntry>> GetHistoryAsync(
        string repoLocalPath,
        string path,
        long revision,
        int limit,
        CancellationToken cancellationToken = default
    );

    Task<SvnDiff> GetDiffAsync(
        string repoLocalPath,
        string path,
        long revision,
        int maxChars,
        CancellationToken cancellationToken = default
    );

    Task<IReadOnlyList<SvnChangedPath>> GetChangedPathsAsync(
        string repoLocalPath,
        long revision,
        CancellationToken cancellationToken = default
    );
}

public sealed record SvnDiff(string Text, bool Truncated);
