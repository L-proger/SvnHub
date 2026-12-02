using SvnHub.Domain;

namespace SvnHub.App.System;

/// <summary>A single, sequential reader pinned to one immutable repository tree.</summary>
public interface ISvnRevisionReader : IDisposable
{
    long Revision { get; }
    long YoungestRevision { get; }
    IReadOnlyList<SvnHistoryEntry> History(string path, int limit);
    long LastChangedRevision(string path);
    SvnRevisionInfo Info(long revision);
    IReadOnlyList<SvnProperty> Properties(string path);
    IReadOnlyList<SvnChangedPath> ChangedPaths();
    IReadOnlyList<SvnTreeEntry> ListTree(string path, bool recursive, bool includeSizes);
    byte[] ReadFile(string path, int maxBytes, BinaryPrefixFilter? filter = null);
}

public sealed record SvnRevisionInfo(DateTimeOffset Date, string Log, string Author);

public sealed record BinaryPrefixFilter(int ByteCount, Func<ReadOnlyMemory<byte>, bool> Accept);
