using System.Diagnostics;
using SvnHub.App.System;
using SvnHub.Infrastructure.System.Native;

namespace SvnHub.Infrastructure.System;

public sealed class SvnRepositoryWriter : ISvnRepositoryWriter
{
    public Task CopyDirectoryAsync(string repoLocalPath, string source, long sourceRevision, string destination,
        IReadOnlyDictionary<string, string> pinnedExternals, string message, string userName,
        CancellationToken cancellationToken = default)
        => Commit(repoLocalPath, userName, message, cancellationToken, txn =>
        {
            txn.CopyDirectory(source, sourceRevision, destination);
            foreach (var (suffix, value) in pinnedExternals)
                txn.Properties(destination + suffix, [SvnPropertyEdit.Set("svn:externals", value)]);
        });

    private Task Commit(string repo, string? author, string message, CancellationToken ct, Action<SvnTransaction> edit)
    {
        SvnTransaction.Commit(repo, author, message, ct, edit, warning => Trace.TraceWarning(warning));
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string repoLocalPath, string path, string message, string? userName = null, CancellationToken cancellationToken = default)
        => Commit(repoLocalPath, userName, message, cancellationToken, txn => txn.Delete(path));

    public Task CreateDirectoryAsync(string repoLocalPath, string path, IReadOnlyList<SvnPropertyEdit> propertyEdits,
        string message, string? userName = null, CancellationToken cancellationToken = default)
        => Commit(repoLocalPath, userName, message, cancellationToken, txn =>
        {
            txn.MakeDirectory(path);
            txn.Properties(path, propertyEdits, creating: true);
        });

    public Task UploadAsync(string repoLocalPath, IReadOnlyList<string> createDirectories, IReadOnlyList<SvnPutFile> putFiles,
        string message, string? userName = null, CancellationToken cancellationToken = default)
    {
        var directories = createDirectories.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        if (directories.Length == 0 && putFiles.Count == 0) return Task.CompletedTask;
        return Commit(repoLocalPath, userName, message, cancellationToken, txn =>
        {
            foreach (var path in directories) txn.MakeDirectory(path);
            foreach (var file in putFiles) txn.Put(file.Path, file.Contents);
        });
    }

    public Task EditAsync(string repoLocalPath, string oldPath, string newPath, byte[]? newContents,
        IReadOnlyList<SvnPropertyEdit> propertyEdits, string message, string? userName = null, CancellationToken cancellationToken = default)
    {
        var source = SvnPool.RepositoryPath(oldPath);
        var target = SvnPool.RepositoryPath(newPath);
        if (source == target && newContents == null && propertyEdits.Count == 0) return Task.CompletedTask;
        return Commit(repoLocalPath, userName, message, cancellationToken, txn =>
        {
            if (source != target) txn.Move(source, target);
            if (newContents != null) txn.Put(target, newContents);
            txn.Properties(target, propertyEdits);
        });
    }
}
