using System.Text.Json.Serialization;
using SvnHub.App.Indexing;
using SvnHub.App.Storage;
using SvnHub.Domain;

namespace SvnHub.App.Services;

public sealed class RepositoryIndexQueryService
{
    private const int DefaultQueryLimit = 100;
    private const int MaxQueryLimit = 1_000;

    private readonly IRepositoryIndexStore _store;
    private readonly IPortalStore _portal;
    private readonly RepositoryExternalTargetIndexService _externalTargets;

    public RepositoryIndexQueryService(
        IRepositoryIndexStore store,
        IPortalStore portal,
        RepositoryExternalTargetIndexService externalTargets)
    {
        _store = store;
        _portal = portal;
        _externalTargets = externalTargets;
    }

    public async Task<RepositoryIndexQueryResult> QueryAsync(
        RepositoryIndexQueryRequest query,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        if (query is null) throw new RepositoryIndexQueryException("query is required.");
        var from = NormalizeSource(string.IsNullOrWhiteSpace(query.From) ? "repositories" : query.From);
        if (from is not ("repositories" or "commits" or "changedpaths" or "tree" or "properties" or "externals"))
            throw new RepositoryIndexQueryException($"from '{query.From}': use repositories, commits, changedPaths, tree, properties, or externals.");
        query = PrepareQuery(from, query);

        var snapshot = _portal.Read();
        var access = RepositoryAccessEvaluator.CreateContext(snapshot, userId);
        var allRepositories = snapshot.Repositories
            .Where(r => access.GetAccess(r.Id, "/") >= AccessLevel.Read)
            .ToArray();

        var visibleRepositories = FilterRepositoriesForQuery(allRepositories, query.Scan)
            .ToArray();
        var visibleRepositoryIds = visibleRepositories.Select(r => r.Id).ToHashSet();

        var status = await _store.GetStatusAsync(cancellationToken);
        var indexInfo = BuildIndexInfo(status, visibleRepositoryIds, from);
        var warnings = new List<string>();
        if (!indexInfo.Complete)
        {
            var parts = new List<string>();
            if (indexInfo.MissingRepositories > 0)
            {
                parts.Add($"{indexInfo.MissingRepositories} visible repositories are not indexed yet");
            }

            if (indexInfo.BehindRepositories > 0)
            {
                parts.Add(
                    $"index is behind HEAD for {indexInfo.BehindRepositories} visible repositories " +
                    $"({indexInfo.RemainingRevisions} revisions remaining)");
            }

            if (indexInfo.StaleSnapshotRepositories > 0)
            {
                parts.Add($"HEAD snapshot is stale or missing for {indexInfo.StaleSnapshotRepositories} visible repositories");
            }

            warnings.Add($"Index is incomplete: {string.Join("; ", parts)}. Results can be incomplete.");
        }

        if (status.Repositories.Any(r => visibleRepositoryIds.Contains(r.RepositoryId) && !string.IsNullOrWhiteSpace(r.LastError)))
        {
            warnings.Add("Some visible repositories have indexing errors; check Admin / Settings / Index status.");
        }

        if (from == "externals" && visibleRepositories.Length > 0)
            await _externalTargets.EnsureCurrentAsync(cancellationToken);

        var limit = Math.Clamp(query.Limit ?? DefaultQueryLimit, 0, MaxQueryLimit);
        var offset = Math.Max(query.Offset ?? 0, 0);
        var page = await _store.QueryPageAsync(from, query, visibleRepositories, allRepositories, access,
            offset, limit, cancellationToken);
        var nextOffset = (long)offset + limit;
        var truncated = limit > 0 && page.Total > nextOffset;
        if (truncated)
        {
            warnings.Add(
                $"Result page is truncated: returned rows {offset + 1}-{Math.Min(nextOffset, page.Total)} of {page.Total}. " +
                $"Request the next page with offset={nextOffset} and limit up to {MaxQueryLimit}.");
        }

        return new RepositoryIndexQueryResult(
            DisplaySource(from),
            visibleRepositories.Length,
            page.Total,
            truncated,
            offset,
            limit,
            indexInfo,
            warnings,
            page.Rows);
    }

    private static RepositoryIndexQueryIndexInfo BuildIndexInfo(
        RepositoryIndexStoreStatus status,
        IReadOnlySet<Guid> visibleRepositoryIds,
        string from)
    {
        var visibleRows = status.Repositories
            .Where(r => visibleRepositoryIds.Contains(r.RepositoryId) && !r.IsMissing)
            .ToArray();
        var missingRepositories = Math.Max(0, visibleRepositoryIds.Count - visibleRows.Length);
        var behindRepositories = visibleRows.Count(r => r.IndexedRevision < r.YoungestRevision);
        var remainingRevisions = visibleRows.Sum(r => Math.Max(0, r.YoungestRevision - r.IndexedRevision));
        var staleSnapshotRepositories = from switch
        {
            "tree" => visibleRows.Count(r => r.IndexedRevision >= r.YoungestRevision && r.HeadTreeRevision != r.IndexedRevision),
            "properties" => visibleRows.Count(r => r.IndexedRevision >= r.YoungestRevision && r.PropertiesRevision != r.IndexedRevision),
            "externals" => visibleRows.Count(r => r.IndexedRevision >= r.YoungestRevision && r.ExternalsRevision != r.IndexedRevision),
            _ => 0,
        };

        return new RepositoryIndexQueryIndexInfo(
            Complete: missingRepositories == 0 && behindRepositories == 0 && staleSnapshotRepositories == 0,
            MissingRepositories: missingRepositories,
            BehindRepositories: behindRepositories,
            RemainingRevisions: remainingRevisions,
            LastSuccessAt: visibleRows.Select(r => r.LastSuccessAt).Max(),
            StaleSnapshotRepositories: staleSnapshotRepositories);
    }

    private static IEnumerable<Repository> FilterRepositoriesForQuery(
        IEnumerable<Repository> repositories,
        RepositoryIndexQueryScan? scan)
    {
        if (scan?.RepositoryNames is { Count: > 0 } names)
        {
            var allowed = names
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            repositories = repositories.Where(r => allowed.Contains(r.Name));
        }

        if (!string.IsNullOrWhiteSpace(scan?.RepositoryNameContains))
        {
            repositories = repositories.Where(r =>
                r.Name.Contains(scan.RepositoryNameContains, StringComparison.OrdinalIgnoreCase));
        }

        return repositories;
    }

    private static RepositoryIndexQueryRequest PrepareQuery(string from, RepositoryIndexQueryRequest input)
    {
        var query = new RepositoryIndexQueryRequest { From = from, Scan = input.Scan, Limit = input.Limit, Offset = input.Offset };

        string SourceField(string? raw, string location)
        {
            var field = ResolveFieldAlias(from, raw);
            if (IsAllowedField(from, NormalizeField(field))) return field;
            throw new RepositoryIndexQueryException($"{location} '{raw}': unknown field for {DisplaySource(from)}.");
        }

        foreach (var raw in input.GroupBy ?? [])
            query.GroupBy.Add(SourceField(raw, $"groupBy[{query.GroupBy.Count}]"));

        string OutputField(string? raw, string location)
        {
            if (query.GroupBy.Count == 0) return SourceField(raw, location);
            var field = ResolveFieldAlias(from, raw);
            if (field == "count" || query.GroupBy.Contains(field, StringComparer.OrdinalIgnoreCase)) return field;

            bool HasLatest(string name) => IsSourceSpecificField(from, NormalizeField(name));
            if (field.StartsWith("latest.", StringComparison.OrdinalIgnoreCase) && HasLatest(field["latest.".Length..]))
                return field;
            var hint = HasLatest(field) ? $" Use 'latest.{field}' for the value from the latest matching row." : "";
            throw new RepositoryIndexQueryException($"{location} '{raw}': grouped results accept group keys, count, or latest.<source field>.{hint}");
        }

        foreach (var condition in input.Where ?? [])
        {
            var location = $"where[{query.Where.Count}]";
            if (condition is null) throw new RepositoryIndexQueryException($"{location}: expected a filter.");
            var field = SourceField(condition.Field, location + ".field");
            var op = NormalizeQueryToken(condition.Op);
            if (op is not ("eq" or "neq" or "contains" or "startswith" or "endswith" or "gt" or "gte" or "lt" or "lte" or "in" or "exists"))
                throw new RepositoryIndexQueryException($"{location}.op '{condition.Op}': unsupported operator.");
            if (op == "in" && condition.Values is not { Count: > 0 })
                throw new RepositoryIndexQueryException($"{location}.values: 'in' requires a nonempty array of strings.");
            var filter = new RepositoryIndexQueryCondition { Field = field, Op = op, Value = condition.Value, Values = [.. condition.Values ?? []] };
            NormalizeConditionValues(filter);
            query.Where.Add(filter);
        }

        foreach (var raw in input.Select ?? [])
            query.Select.Add(raw?.Trim() == "*" ? "*" : OutputField(raw, $"select[{query.Select.Count}]"));
        if (query.Select.Count == 0) query.Select = [.. GetDefaultSelect(from, query.GroupBy.Count > 0)];

        foreach (var order in input.OrderBy ?? [])
        {
            var location = $"orderBy[{query.OrderBy.Count}]";
            if (order is null) throw new RepositoryIndexQueryException($"{location}: expected a sort field.");
            var field = OutputField(order.Field, location + ".field");
            var direction = string.IsNullOrWhiteSpace(order.Direction) ? "asc" : NormalizeQueryToken(order.Direction);
            if (direction is not ("asc" or "desc"))
                throw new RepositoryIndexQueryException($"{location}.direction '{order.Direction}': use asc or desc.");
            query.OrderBy.Add(new() { Field = field, Direction = direction });
        }
        return query;
    }

    private static string ResolveFieldAlias(string from, string? field)
    {
        var normalized = NormalizeField(field);
        if (normalized is "label" or "labels" or "repositorylabel" or "repositorylabels")
        {
            return "repository.labels";
        }

        return from switch
        {
            "repositories" => normalized switch
            {
                "name" or "repositoryname" or "repo" or "reponame" => "repository.name",
                "createdat" or "created" => "repository.createdAt",
                "rootaccess" or "access" => "repository.rootAccess",
                "inheritedcontentgrants" => "repository.inheritedContentGrants",
                "inheritedmanagementgrants" => "repository.inheritedManagementGrants",
                "revision" or "latestrevision" => "latest.revision",
                "author" or "latestauthor" => "latest.author",
                "date" or "latestdate" => "latest.date",
                "message" or "latestmessage" => "latest.message",
                "headrevision" => "indexed.headRevision",
                "indexedrevision" => "indexed.revision",
                "headtreerevision" => "indexed.headTreeRevision",
                "propertiesrevision" => "indexed.propertiesRevision",
                "externalsrevision" => "indexed.externalsRevision",
                "remainingrevisions" => "indexed.remainingRevisions",
                "complete" => "indexed.complete",
                _ => normalized,
            },
            "commits" => normalized switch
            {
                "name" or "repositoryname" or "repo" or "reponame" => "repository.name",
                "createdat" or "created" => "repository.createdAt",
                "rootaccess" or "access" => "repository.rootAccess",
                "inheritedcontentgrants" => "repository.inheritedContentGrants",
                "inheritedmanagementgrants" => "repository.inheritedManagementGrants",
                "revision" or "commitrevision" => "commit.revision",
                "author" or "commitauthor" => "commit.author",
                "date" or "commitdate" => "commit.date",
                "message" or "commitmessage" => "commit.message",
                "changedpaths" or "commitchangedpaths" => "commit.changedPaths",
                "changedpathcount" or "commitchangedpathcount" => "commit.changedPathCount",
                _ => normalized,
            },
            "changedpaths" => normalized switch
            {
                "name" or "repositoryname" or "repo" or "reponame" => "repository.name",
                "createdat" or "created" => "repository.createdAt",
                "rootaccess" or "access" => "repository.rootAccess",
                "inheritedcontentgrants" => "repository.inheritedContentGrants",
                "inheritedmanagementgrants" => "repository.inheritedManagementGrants",
                "revision" or "commitrevision" => "commit.revision",
                "author" or "commitauthor" => "commit.author",
                "date" or "commitdate" => "commit.date",
                "message" or "commitmessage" => "commit.message",
                "path" or "changepath" => "change.path",
                "action" or "changeaction" => "change.action",
                _ => normalized,
            },
            "tree" => normalized switch
            {
                "repositoryname" or "repo" or "reponame" => "repository.name",
                "createdat" or "created" => "repository.createdAt",
                "rootaccess" or "access" => "repository.rootAccess",
                "inheritedcontentgrants" => "repository.inheritedContentGrants",
                "inheritedmanagementgrants" => "repository.inheritedManagementGrants",
                "revision" or "snapshotrevision" or "treerevision" => "tree.revision",
                "path" or "treepath" => "tree.path",
                "name" or "filename" or "entryname" or "treename" => "tree.name",
                "extension" or "ext" => "tree.extension",
                "isdirectory" or "directory" or "isdir" => "tree.isDirectory",
                "headrevision" => "indexed.headRevision",
                "indexedrevision" => "indexed.revision",
                "headtreerevision" => "indexed.headTreeRevision",
                "propertiesrevision" => "indexed.propertiesRevision",
                "remainingrevisions" => "indexed.remainingRevisions",
                "complete" => "indexed.complete",
                _ => normalized,
            },
            "externals" => normalized switch
            {
                "repositoryname" or "repo" or "reponame" => "repository.name",
                "createdat" or "created" => "repository.createdAt",
                "rootaccess" or "access" => "repository.rootAccess",
                "inheritedcontentgrants" => "repository.inheritedContentGrants",
                "inheritedmanagementgrants" => "repository.inheritedManagementGrants",
                "snapshotrevision" or "headrevision" => "external.snapshotRevision",
                "parent" or "parentpath" => "external.parentPath",
                "name" or "target" or "targetpath" or "externalname" => "external.targetPath",
                "path" or "resolvedpath" or "externalpath" => "external.resolvedPath",
                "url" or "externalurl" => "external.url",
                "targetrepository" or "targetrepositoryname" or "externalrepository" => "external.targetRepositoryName",
                "targetrepositorypath" or "externaltargetrepositorypath" => "external.targetRepositoryPath",
                "revision" or "externalrevision" => "external.revision",
                "pegrevision" => "external.pegRevision",
                "ispinned" or "pinned" => "external.isPinned",
                "raw" or "definition" or "rawdefinition" => "external.raw",
                "indexedrevision" => "indexed.revision",
                "externalsrevision" => "indexed.externalsRevision",
                "remainingrevisions" => "indexed.remainingRevisions",
                "complete" => "indexed.complete",
                _ => normalized,
            },
            "properties" => normalized switch
            {
                "repositoryname" or "repo" or "reponame" => "repository.name",
                "createdat" or "created" => "repository.createdAt",
                "rootaccess" or "access" => "repository.rootAccess",
                "inheritedcontentgrants" => "repository.inheritedContentGrants",
                "inheritedmanagementgrants" => "repository.inheritedManagementGrants",
                "snapshotrevision" or "headrevision" => "property.snapshotRevision",
                "path" or "propertypath" => "property.path",
                "nodekind" or "kind" => "property.nodeKind",
                "name" or "propertyname" => "property.name",
                "value" or "propertyvalue" => "property.value",
                "indexedrevision" => "indexed.revision",
                "propertiesrevision" => "indexed.propertiesRevision",
                "externalsrevision" => "indexed.externalsRevision",
                "remainingrevisions" => "indexed.remainingRevisions",
                "complete" => "indexed.complete",
                _ => normalized,
            },
            _ => normalized,
        };
    }

    private static void NormalizeConditionValues(RepositoryIndexQueryCondition condition)
    {
        if (!string.Equals(condition.Field, "tree.extension", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var op = NormalizeQueryToken(condition.Op);
        if (op is not ("eq" or "neq" or "in"))
        {
            return;
        }

        condition.Value = NormalizeExtensionFilterValue(condition.Value);
        for (var i = 0; i < condition.Values.Count; i++)
        {
            condition.Values[i] = NormalizeExtensionFilterValue(condition.Values[i]) ?? "";
        }
    }

    private static string? NormalizeExtensionFilterValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var trimmed = value.Trim();
        return trimmed.StartsWith(".", StringComparison.Ordinal)
            ? trimmed
            : "." + trimmed;
    }

    private static IReadOnlyList<string> GetDefaultSelect(string from, bool isGrouped)
    {
        if (isGrouped)
        {
            return ["*"];
        }

        return from switch
        {
            "commits" => ["repository.name", "commit.revision", "commit.author", "commit.date", "commit.message", "commit.changedPathCount"],
            "changedpaths" => ["repository.name", "commit.revision", "commit.author", "commit.date", "change.action", "change.path"],
            "tree" => ["repository.name", "tree.path", "tree.name", "tree.extension", "tree.isDirectory", "tree.revision"],
            "properties" => ["repository.name", "property.path", "property.nodeKind", "property.name", "property.value", "property.snapshotRevision"],
            "externals" => ["repository.name", "external.parentPath", "external.targetPath", "external.resolvedPath", "external.url", "external.targetRepositoryName", "external.targetRepositoryPath", "external.revision", "external.isPinned"],
            _ => ["repository.name", "repository.labels", "latest.revision", "latest.author", "latest.date", "latest.message", "indexed.remainingRevisions"],
        };
    }

    private static bool IsAllowedField(string from, string field)
    {
        if (field is "repository.name" or "repository.createdat" or "repository.labels" or
            "repository.rootaccess" or
            "repository.inheritedcontentgrants" or "repository.inheritedmanagementgrants" or
            "indexed.headrevision" or "indexed.revision" or "indexed.headtreerevision" or "indexed.propertiesrevision" or "indexed.externalsrevision" or
            "indexed.remainingrevisions" or "indexed.complete" or
            "indexed.lastsuccessat" or "indexed.lasterror" or "indexed.ismissing")
        {
            return true;
        }

        return IsSourceSpecificField(from, field);
    }

    private static bool IsSourceSpecificField(string from, string field)
    {
        return from switch
        {
            "repositories" => field is "latest.revision" or "latest.author" or "latest.date" or "latest.message",
            "commits" => field is "commit.revision" or "commit.author" or "commit.date" or "commit.message" or "commit.changedpaths" or "commit.changedpathcount",
            "changedpaths" => field is "commit.revision" or "commit.author" or "commit.date" or "commit.message" or "change.action" or "change.path",
            "tree" => field is "tree.revision" or "tree.path" or "tree.name" or "tree.extension" or "tree.isdirectory",
            "properties" => field is "property.snapshotrevision" or "property.path" or "property.nodekind" or "property.name" or "property.value",
            "externals" => field is "external.snapshotrevision" or "external.parentpath" or "external.targetpath" or
                "external.resolvedpath" or "external.url" or "external.targetrepositoryname" or "external.targetrepositorypath" or
                "external.revision" or "external.pegrevision" or "external.ispinned" or "external.raw",
            _ => false,
        };
    }

    private static string NormalizeSource(string? value)
    {
        var normalized = NormalizeQueryToken(value);
        return normalized switch
        {
            "changedpath" or "changedpaths" => "changedpaths",
            "property" or "properties" or "props" => "properties",
            "external" or "externals" or "svnexternals" or "svn:externals" => "externals",
            _ => normalized,
        };
    }

    private static string DisplaySource(string source) =>
        source == "changedpaths" ? "changedPaths" : source;

    private static string NormalizeQueryToken(string? value) =>
        (value ?? "").Trim().ToLowerInvariant();

    private static string NormalizeField(string? value) =>
        (value ?? "").Trim().ToLowerInvariant();

}

public sealed class RepositoryIndexQueryException(string message) : Exception(message);

public sealed class RepositoryIndexQueryRequest
{
    public string From { get; set; } = "repositories";
    public RepositoryIndexQueryScan? Scan { get; set; }
    public List<RepositoryIndexQueryCondition> Where { get; set; } = [];
    public List<string> GroupBy { get; set; } = [];
    public List<string> Select { get; set; } = [];
    public List<RepositoryIndexQueryOrder> OrderBy { get; set; } = [];
    public int? Limit { get; set; }
    public int? Offset { get; set; }
}

public sealed class RepositoryIndexQueryScan
{
    public List<string> RepositoryNames { get; set; } = [];
    public string? RepositoryNameContains { get; set; }
}

public sealed class RepositoryIndexQueryCondition
{
    public string Field { get; set; } = "";
    public string Op { get; set; } = "eq";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Value { get; set; }
    public List<string> Values { get; set; } = [];
}

public sealed class RepositoryIndexQueryOrder
{
    public string Field { get; set; } = "";
    public string Direction { get; set; } = "asc";
}

public sealed record RepositoryIndexQueryResult(
    string From,
    int ScannedRepositories,
    int MatchedRows,
    bool Truncated,
    int Offset,
    int Limit,
    RepositoryIndexQueryIndexInfo Index,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<Dictionary<string, object?>> Rows);

public sealed record RepositoryIndexQueryIndexInfo(
    bool Complete,
    int MissingRepositories,
    int BehindRepositories,
    long RemainingRevisions,
    DateTimeOffset? LastSuccessAt,
    int StaleSnapshotRepositories = 0);

public sealed record RepositoryIndexQueryChangedPath(string Action, string Path);
