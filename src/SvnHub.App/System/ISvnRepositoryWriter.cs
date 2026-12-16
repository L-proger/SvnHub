namespace SvnHub.App.System;

public interface ISvnRepositoryWriter
{
    Task CopyDirectoryAsync(string repoLocalPath, string source, long sourceRevision, string destination,
        IReadOnlyDictionary<string, string> pinnedExternals, string message, string userName,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(
        string repoLocalPath,
        string path,
        string message,
        string? userName = null,
        CancellationToken cancellationToken = default);

    Task CreateDirectoryAsync(
        string repoLocalPath,
        string path,
        IReadOnlyList<SvnPropertyEdit> propertyEdits,
        string message,
        string? userName = null,
        CancellationToken cancellationToken = default);

    Task UploadAsync(
        string repoLocalPath,
        IReadOnlyList<string> createDirectories,
        IReadOnlyList<SvnPutFile> putFiles,
        string message,
        string? userName = null,
        CancellationToken cancellationToken = default);

    Task EditAsync(
        string repoLocalPath,
        string oldPath,
        string newPath,
        byte[]? newContents,
        IReadOnlyList<SvnPropertyEdit> propertyEdits,
        string message,
        string? userName = null,
        CancellationToken cancellationToken = default);
}
