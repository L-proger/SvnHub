using SvnHub.Domain;

namespace SvnHub.App.Services;

public static class RepositoryAccessEvaluator
{
    public static AccessLevel GetAccess(PortalState state, Guid userId, Guid repositoryId, string path)
    {
        var user = state.Users.FirstOrDefault(candidate => candidate.Id == userId);
        if (user is null || !user.IsActive)
        {
            return AccessLevel.None;
        }

        var repository = state.Repositories.FirstOrDefault(candidate => candidate.Id == repositoryId);
        if (repository is null || !repository.IsAvailable)
        {
            return AccessLevel.None;
        }

        return EvaluateAccess(
            repository,
            user.Roles,
            userId,
            ExpandGroupIdsForUser(state, userId).ToHashSet(),
            path,
            state.PermissionRules);
    }

    public static EvaluationContext CreateContext(PortalState state, Guid userId) =>
        new(state, userId);

    public sealed class EvaluationContext
    {
        private readonly PortalUserRoles _roles;
        private readonly bool _isActive;
        private readonly IReadOnlyDictionary<Guid, Repository> _repositories;
        private readonly Dictionary<Guid, Dictionary<string, (int Order, AccessLevel Access)>> _rulesByRepository = new();
        private readonly Dictionary<Guid, HashSet<string>> _partiallyReadable = new();

        internal EvaluationContext(PortalState state, Guid userId)
        {
            var user = state.Users.FirstOrDefault(candidate => candidate.Id == userId);
            _roles = user?.Roles ?? PortalUserRoles.None;
            _isActive = user?.IsActive == true;
            _repositories = state.Repositories.ToDictionary(repository => repository.Id);
            if (!_isActive || _roles.HasFlag(PortalUserRoles.Owner)) return;
            var groupIds = ExpandGroupIdsForUser(state, userId).ToHashSet();
            var order = 0;
            foreach (var rule in state.PermissionRules)
            {
                if (!AppliesTo(rule, userId, groupIds)) continue;
                if (!_rulesByRepository.TryGetValue(rule.RepositoryId, out var paths))
                    _rulesByRepository[rule.RepositoryId] = paths = new(StringComparer.Ordinal);
                paths[rule.Path] = (++order, rule.Access);
            }
        }

        public AccessLevel GetAccess(Guid repositoryId, string path)
        {
            if (!_isActive ||
                !_repositories.TryGetValue(repositoryId, out var repository) ||
                !repository.IsAvailable)
            {
                return AccessLevel.None;
            }

            if (_roles.HasFlag(PortalUserRoles.Owner)) return AccessLevel.Write;
            var access = GetInheritedAccess(repository, _roles);
            if (!_rulesByRepository.TryGetValue(repositoryId, out var rules)) return access;
            // The last matching rule wins, including when a parent rule was added later.
            var order = 0;
            for (var current = NormalizePath(path); ; current = ParentPath(current))
            {
                if (rules.TryGetValue(current, out var rule) && rule.Order > order)
                    (order, access) = rule;
                if (current == "/") return access;
            }
        }

        public bool CanReadSubtree(Guid repositoryId, string path)
        {
            if (GetAccess(repositoryId, path) < AccessLevel.Read) return false;
            if (_roles.HasFlag(PortalUserRoles.Owner) || !_rulesByRepository.TryGetValue(repositoryId, out var rules))
                return true;

            if (!_partiallyReadable.TryGetValue(repositoryId, out var ancestors))
            {
                ancestors = new(StringComparer.Ordinal);
                // Below a readable path, access can become None only at an effective deny rule.
                // Resolve its effective value so later grants retain their normal precedence.
                foreach (var (denied, rule) in rules)
                {
                    if (rule.Access != AccessLevel.None || GetAccess(repositoryId, denied) >= AccessLevel.Read) continue;
                    var parent = denied;
                    while (parent != "/")
                    {
                        parent = ParentPath(parent);
                        if (!ancestors.Add(parent)) break;
                    }
                }
                _partiallyReadable.Add(repositoryId, ancestors);
            }
            return !ancestors.Contains(NormalizePath(path));
        }

        public bool CanWriteSubtree(Guid repositoryId, string path)
        {
            if (GetAccess(repositoryId, path) < AccessLevel.Write) return false;
            if (!_rulesByRepository.TryGetValue(repositoryId, out var rules)) return true;
            var root = NormalizePath(path);
            return !rules.Any(rule => rule.Value.Access < AccessLevel.Write &&
                IsPathUnder(rule.Key, root) && GetAccess(repositoryId, rule.Key) < AccessLevel.Write);
        }

        private static string ParentPath(string path)
        {
            var slash = path.LastIndexOf('/');
            return slash > 0 ? path[..slash] : "/";
        }
    }

    private static AccessLevel EvaluateAccess(
        Repository repository,
        PortalUserRoles roles,
        Guid userId,
        HashSet<Guid> groupIds,
        string path,
        IEnumerable<PermissionRule> rules)
    {
        if (roles.HasFlag(PortalUserRoles.Owner))
        {
            return AccessLevel.Write;
        }

        var normalized = NormalizePath(path);
        var access = GetInheritedAccess(repository, roles);

        foreach (var rule in rules)
        {
            if (rule.RepositoryId != repository.Id ||
                !AppliesTo(rule, userId, groupIds) ||
                !IsPathUnder(normalized, rule.Path))
            {
                continue;
            }

            access = rule.Access;
        }

        return access;
    }

    private static bool AppliesTo(PermissionRule rule, Guid userId, HashSet<Guid> groupIds)
        => rule.Access is AccessLevel.None or AccessLevel.Read or AccessLevel.Write &&
           (rule.SubjectType == SubjectType.User && rule.SubjectId == userId ||
            rule.SubjectType == SubjectType.Group && groupIds.Contains(rule.SubjectId));

    private static AccessLevel GetInheritedAccess(Repository repo, PortalUserRoles roles)
    {
        if (!repo.IncludeInheritedContentGrants)
        {
            return AccessLevel.None;
        }

        if (roles.HasGlobalRepositoryWrite())
        {
            return AccessLevel.Write;
        }

        return roles.HasGlobalRepositoryRead() ? AccessLevel.Read : AccessLevel.None;
    }

    private static bool IsPathUnder(string requested, string rulePath)
    {
        if (rulePath == "/")
        {
            return true;
        }

        if (!requested.StartsWith(rulePath, StringComparison.Ordinal))
        {
            return false;
        }

        return requested.Length == rulePath.Length || requested[rulePath.Length] == '/';
    }

    private static Guid[] ExpandGroupIdsForUser(PortalState state, Guid userId)
    {
        var direct = state.GroupMembers
            .Where(m => m.UserId == userId)
            .Select(m => m.GroupId)
            .Distinct()
            .ToArray();

        if (direct.Length == 0 || state.GroupGroupMembers.Count == 0)
        {
            return direct;
        }

        var result = new HashSet<Guid>(direct);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var edge in state.GroupGroupMembers)
            {
                if (!result.Contains(edge.ChildGroupId))
                {
                    continue;
                }

                if (result.Add(edge.GroupId))
                {
                    changed = true;
                }
            }
        }

        return result.ToArray();
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return "/";
        }

        var p = path;
        if (!p.StartsWith('/'))
        {
            p = "/" + p;
        }

        while (p.Contains("//", StringComparison.Ordinal))
        {
            p = p.Replace("//", "/", StringComparison.Ordinal);
        }

        if (p.Length > 1 && p.EndsWith('/'))
        {
            p = p.TrimEnd('/');
        }

        return p;
    }
}
