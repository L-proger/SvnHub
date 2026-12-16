using SvnHub.Domain;

namespace SvnHub.App.System;

/// <summary>A single, sequential reader pinned to one immutable repository tree.</summary>
public interface ISvnRevisionReader : IDisposable
{
    long Revision { get; }
    long YoungestRevision { get; }
    SvnTreeEntry? GetEntry(string path);
    SvnCopySource? CopySource(string path);
    string? PathAtRevision(string path, long revision);
    IReadOnlyList<SvnHistoryEntry> History(string path, int limit, Func<SvnHistoryEntry, HistoryDecision>? filter = null);
    long LastChangedRevision(string path);
    SvnRevisionInfo Info(long revision);
    IReadOnlyList<SvnProperty> Properties(string path);
    IReadOnlyList<SvnChangedPath> ChangedPaths(long? revision = null);
    IReadOnlyList<SvnTreeEntry> ListTree(string path, bool recursive, bool includeSizes);
    IReadOnlyList<SvnTreeDifference> CompareFolders(string beforePath, long beforeRevision, string afterPath, Func<string, bool> canRead);
    Task CopyFileToAsync(string path, Stream destination);
    byte[] ReadFile(string path, int maxBytes, BinaryPrefixFilter? filter = null);
}

public sealed record SvnRevisionInfo(DateTimeOffset Date, string Log, string Author);
public sealed record SvnCopySource(string Path, long Revision);

public enum HistoryDecision { Include, Skip, Stop }

public enum SvnTreeChange { Added, Deleted, Modified, Replaced }

public sealed record SvnTreeDifference(string RelativePath, SvnTreeChange Change, bool IsDirectory, bool PropertiesOnly);

public sealed record BinaryPrefixFilter(int ByteCount, Func<ReadOnlyMemory<byte>, bool> Accept);
