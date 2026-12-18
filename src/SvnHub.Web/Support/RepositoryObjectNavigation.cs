namespace SvnHub.Web.Support;

public sealed record RepositoryObjectNavigation(string RepositoryName, string Path, bool IsDirectory, long? Revision, bool IsSource = false);
