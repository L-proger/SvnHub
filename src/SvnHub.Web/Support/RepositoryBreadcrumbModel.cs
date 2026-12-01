namespace SvnHub.Web.Support;

public enum RepositorySection { Files, Issues, ExternalReferences, Settings }

public sealed record RepositoryBreadcrumbModel(
    string RepositoryName, string Path, long? Revision = null, long? DisplayRevision = null,
    bool CanOpenSettings = false, RepositorySection Section = RepositorySection.Files);
