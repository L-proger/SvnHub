using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.App.Indexing;

public interface IRepositoryIndexStore
{
    string DatabasePath { get; }

    Task<RepositoryIndexStoreStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<RepositoryIndexPage> QueryPageAsync(string source, RepositoryIndexQueryRequest query,
        IReadOnlyList<Repository> repositories, IReadOnlyList<Repository> readableRepositories,
        RepositoryAccessEvaluator.EvaluationContext access, int offset, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<RepositoryIndexExternal>> ListHeadExternalsAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RepositoryIndexExternal>> ListHeadExternalsByTargetAsync(
        Guid targetRepositoryId,
        CancellationToken cancellationToken = default);

    Task<string?> GetExternalTargetIndexSignatureAsync(
        CancellationToken cancellationToken = default);

    Task RebuildExternalTargetsAsync(
        string signature,
        IReadOnlyList<RepositoryIndexExternalTargetUpdate> targets,
        CancellationToken cancellationToken = default);

    Task<RepositoryIndexRepositoryState?> GetRepositoryAsync(
        Guid repositoryId,
        CancellationToken cancellationToken = default);

    Task DeleteRepositoryAsync(
        Guid repositoryId,
        CancellationToken cancellationToken = default);

    Task MarkActiveRepositoriesAsync(
        IReadOnlyCollection<Guid> activeRepositoryIds,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task MarkScanStartedAsync(
        Repository repository,
        long youngestRevision,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task SaveRevisionAsync(
        Guid repositoryId,
        RepositoryIndexedRevision revision,
        IReadOnlyList<SvnChangedPath> changedPaths,
        CancellationToken cancellationToken = default);

    Task SaveHeadSnapshotAsync(
        Guid repositoryId,
        long revision,
        IReadOnlyList<SvnTreeEntry> treeEntries,
        IReadOnlyList<RepositoryIndexPropertyDefinition> properties,
        IReadOnlyList<RepositoryIndexExternalDefinition> externals,
        CancellationToken cancellationToken = default);

    Task MarkScanSucceededAsync(
        Guid repositoryId,
        long indexedRevision,
        long youngestRevision,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task MarkScanFailedAsync(
        Guid repositoryId,
        string error,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

public sealed record RepositoryIndexedRevision(
    long Revision,
    DateTimeOffset Date,
    string? Author,
    string? Message);

public sealed record RepositoryIndexRepositoryState(
    Guid RepositoryId,
    string RepositoryName,
    string LocalPath,
    long YoungestRevision,
    long IndexedRevision,
    long HeadTreeRevision,
    long PropertiesRevision,
    long ExternalsRevision,
    DateTimeOffset? LastScanStartedAt,
    DateTimeOffset? LastScanCompletedAt,
    DateTimeOffset? LastSuccessAt,
    string? LastError,
    bool IsMissing,
    DateTimeOffset UpdatedAt);

public sealed record RepositoryIndexStoreStatus(
    string DatabasePath,
    int RepositoryCount,
    long RevisionCount,
    long ChangedPathCount,
    long HeadTreeEntryCount,
    long HeadPropertyCount,
    long HeadExternalCount,
    DateTimeOffset? LastSuccessAt,
    IReadOnlyList<RepositoryIndexRepositoryState> Repositories);

public sealed record RepositoryIndexPage(int Total, IReadOnlyList<Dictionary<string, object?>> Rows);

public sealed record RepositoryIndexPropertyDefinition(
    string Path,
    string NodeKind,
    string Name,
    string Value);

public sealed record RepositoryIndexExternalDefinition(
    string ParentPath,
    string? TargetPath,
    string? ResolvedPath,
    string? Url,
    string? Revision,
    string? PegRevision,
    bool IsPinned,
    string RawDefinition,
    Guid? TargetRepositoryId,
    string? TargetRepositoryPath);

public sealed record RepositoryIndexExternal(
    Guid RepositoryId,
    string RepositoryName,
    long YoungestRevision,
    long IndexedRevision,
    long ExternalsRevision,
    string ParentPath,
    string? TargetPath,
    string? ResolvedPath,
    string? Url,
    string? Revision,
    string? PegRevision,
    bool IsPinned,
    string RawDefinition,
    int Ordinal,
    Guid? TargetRepositoryId,
    string? TargetRepositoryPath);

public sealed record RepositoryIndexExternalTargetUpdate(
    Guid RepositoryId,
    int Ordinal,
    Guid TargetRepositoryId,
    string TargetRepositoryPath);
