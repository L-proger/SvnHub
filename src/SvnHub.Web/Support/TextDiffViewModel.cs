namespace SvnHub.Web.Support;

public sealed record ComparedFileVersion(string Path, long Revision);

public sealed record TextDiffViewModel(string? Patch, string RepoName,
    ComparedFileVersion? Before = null, ComparedFileVersion? After = null);
