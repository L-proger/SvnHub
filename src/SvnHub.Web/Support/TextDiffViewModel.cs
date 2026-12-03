namespace SvnHub.Web.Support;

public sealed record ComparedFileVersion(string Path, long Revision);

public sealed record ComparedFileVersions(string RepoName, ComparedFileVersion? Before, ComparedFileVersion? After);

public sealed record TextDiffViewModel(string Patch, ComparedFileVersions? Versions = null);
