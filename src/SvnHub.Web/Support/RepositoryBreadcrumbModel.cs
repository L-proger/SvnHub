namespace SvnHub.Web.Support;

public sealed record RepositoryBreadcrumbModel(
    string RepositoryName, string Path, long? Revision = null, long? DisplayRevision = null,
    bool CanOpenSettings = false, string? Section = null);
