namespace SvnHub.App.System;

public sealed record CiBuilds(bool IsMultibranch, bool CanScan, IReadOnlyList<CiBuild> Builds);
public sealed record CiBuild(string Name, Uri Url, int? Number, CiStatus Status,
    CiArtifacts? Artifacts, IReadOnlyList<CiRevision> Revisions, string? SvnPath = null, DateTimeOffset? ScheduledAt = null);
public sealed record CiArtifacts(Uri ZipUrl, Uri RootUrl);
public sealed record CiRevision(string Module, long Revision);
public enum CiStatus { Pending, Running, Success, Failure, Unstable, Aborted, Skipped, Unknown }
