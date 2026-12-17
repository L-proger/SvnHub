using System.Security.Claims;
using SvnHub.App.Storage;
using SvnHub.Domain;

namespace SvnHub.App.Services;

public sealed class AccessService
{
    private readonly IPortalStore _store;

    public AccessService(IPortalStore store)
    {
        _store = store;
    }

    public AccessLevel GetAccess(Guid userId, Guid repositoryId, string path)
    {
        var state = _store.Read();
        return RepositoryAccessEvaluator.GetAccess(state, userId, repositoryId, path);
    }

    public RepositoryAccessEvaluator.EvaluationContext CreateEvaluationContext(Guid userId) =>
        RepositoryAccessEvaluator.CreateContext(_store.Read(), userId);

    public (Guid? ReadableRoot, bool CanViewCi, bool HasCiProjects) GetRepositoryNavigation(ClaimsPrincipal principal, string repositoryName)
    {
        if (GetUserIdFromClaimsPrincipal(principal) is not Guid userId) return default;
        var state = _store.Read();
        var repository = state.Repositories.FirstOrDefault(r => r.IsAvailable &&
            string.Equals(r.Name, repositoryName, StringComparison.OrdinalIgnoreCase));
        if (repository == null) return default;
        var access = RepositoryCiAccess.For(state, userId, repository.Id);
        return (access.CanReadRoot ? repository.Id : null, access.CanView, access.CanView && repository.CiProjects.Count > 0);
    }

    public static Guid? GetUserIdFromClaimsPrincipal(ClaimsPrincipal principal)
    {
        var idStr = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(idStr, out var id) ? id : null;
    }
}
