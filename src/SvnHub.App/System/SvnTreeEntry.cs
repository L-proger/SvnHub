namespace SvnHub.App.System;

public sealed record SvnTreeEntry(string Name, string Path, bool IsDirectory)
{
    public long? SizeBytes { get; init; }
}

