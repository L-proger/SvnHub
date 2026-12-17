namespace SvnHub.Web.Support;

public enum RepositorySection { Files, Issues, Ci, ExternalReferences, Settings }

public sealed record RepositoryBreadcrumbModel(
    string RepositoryName, string Path, long? Revision = null, long? DisplayRevision = null,
    bool CanOpenSettings = false, RepositorySection Section = RepositorySection.Files, RepositoryCiStatus? CiStatus = null);
