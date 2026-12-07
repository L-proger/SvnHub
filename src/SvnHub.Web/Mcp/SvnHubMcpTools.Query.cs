using System.ComponentModel;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SvnHub.App.Services;

namespace SvnHub.Web.Mcp;

public sealed partial class SvnHubMcpTools
{
    [McpServerTool(
        Name = "svnhub_index_query",
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false)]
    [Description("Query indexed SVN metadata across repositories. The index can lag behind HEAD. For counts set limit=0 and read matchedRows. For rows select only the fields needed. " +
        "With groupBy, orderBy accepts group keys, count, or fields from the latest matching row such as latest.commit.date. " +
        "Use svnhub_index_query_schema with a source for fields and examples.")]
    public static async Task<RepositoryIndexQueryResult> IndexQueryAsync(
        [Description("""Example: {"from":"commits","where":[{"field":"author","op":"in","values":["alice","bob"]}],"limit":0}. Sources: repositories, commits, changedPaths, tree, properties, externals.""")]
        RepositoryIndexQueryRequest query,
        RepositoryIndexQueryService indexQuery,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId(httpContextAccessor);
        try
        {
            return await indexQuery.QueryAsync(query, userId, cancellationToken);
        }
        catch (RepositoryIndexQueryException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    [McpServerTool(
        Name = "svnhub_index_query_schema",
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false)]
    [Description("Look up fields, aliases and examples for one index query source. Omit source for the full reference.")]
    public static McpIndexQuerySchemaResult GetIndexQuerySchema(string? source = null)
    {
        if (string.IsNullOrWhiteSpace(source)) return IndexSchema;
        var selected = IndexSchema.Sources.FirstOrDefault(s => string.Equals(s.From, source.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException("Unknown source. Use repositories, commits, changedPaths, tree, properties, or externals.");
        return IndexSchema with
        {
            Sources = [selected],
            Examples = IndexSchema.Examples.Where(e => e.Query.From == selected.From).ToArray()
        };
    }

    private static readonly McpIndexQuerySchemaResult IndexSchema = CreateIndexSchema();

    private static McpIndexQuerySchemaResult CreateIndexSchema()
    {
        return new(
            IndexOnly: "svnhub_index_query reads only the SvnHub SQLite metadata index. It does not read live SVN, file contents, file sizes, or diffs. Sources tree, properties, and externals use the indexed HEAD snapshot. Properties are indexed only on repository root and directories. Use warnings/index.complete to detect incomplete index coverage.",
            ResultFields: "Input accepts aliases. Rows use canonical keys: selecting repositoryName returns repository.name. With groupBy, use group keys, count or latest.<source-specific field> in select and orderBy. For commits grouped by repository, sort by latest.commit.date.",
            Pagination: "Default limit is 100, maximum limit is 1000, default offset is 0. Use limit=0 for counts and read matchedRows. When more rows are needed and truncated=true, keep the same orderBy and increase offset by limit.",
            Sources:
            [
                new McpIndexQuerySourceSchema(
                    "repositories",
                    "One row per visible indexed repository. Use this for latest visible indexed commit and index catch-up status.",
                    Fields:
                    [
                        "repository.name",
                        "repository.createdAt",
                        "repository.labels",
                        "repository.rootAccess",
                        "repository.inheritedContentGrants",
                        "repository.inheritedManagementGrants",
                        "indexed.headRevision",
                        "indexed.revision",
                        "indexed.headTreeRevision",
                        "indexed.propertiesRevision",
                        "indexed.externalsRevision",
                        "indexed.remainingRevisions",
                        "indexed.complete",
                        "indexed.lastSuccessAt",
                        "indexed.lastError",
                        "indexed.isMissing",
                        "latest.revision",
                        "latest.author",
                        "latest.date",
                        "latest.message",
                    ],
                    Aliases: new Dictionary<string, string>
                    {
                        ["name"] = "repository.name",
                        ["repositoryName"] = "repository.name",
                        ["label"] = "repository.labels",
                        ["labels"] = "repository.labels",
                        ["inheritedContentGrants"] = "repository.inheritedContentGrants",
                        ["inheritedManagementGrants"] = "repository.inheritedManagementGrants",
                        ["revision"] = "latest.revision",
                        ["author"] = "latest.author",
                        ["date"] = "latest.date",
                        ["message"] = "latest.message",
                        ["headRevision"] = "indexed.headRevision",
                        ["indexedRevision"] = "indexed.revision",
                        ["headTreeRevision"] = "indexed.headTreeRevision",
                        ["propertiesRevision"] = "indexed.propertiesRevision",
                        ["externalsRevision"] = "indexed.externalsRevision",
                        ["remainingRevisions"] = "indexed.remainingRevisions",
                        ["complete"] = "indexed.complete",
                    }),
                new McpIndexQuerySourceSchema(
                    "commits",
                    "One row per indexed revision visible to the authenticated user.",
                    Fields:
                    [
                        "repository.name",
                        "repository.createdAt",
                        "repository.labels",
                        "repository.rootAccess",
                        "repository.inheritedContentGrants",
                        "repository.inheritedManagementGrants",
                        "indexed.headRevision",
                        "indexed.revision",
                        "indexed.headTreeRevision",
                        "indexed.propertiesRevision",
                        "indexed.externalsRevision",
                        "indexed.remainingRevisions",
                        "indexed.complete",
                        "commit.revision",
                        "commit.author",
                        "commit.date",
                        "commit.message",
                        "commit.changedPaths",
                        "commit.changedPathCount",
                    ],
                    Aliases: new Dictionary<string, string>
                    {
                        ["name"] = "repository.name",
                        ["repositoryName"] = "repository.name",
                        ["label"] = "repository.labels",
                        ["labels"] = "repository.labels",
                        ["inheritedContentGrants"] = "repository.inheritedContentGrants",
                        ["inheritedManagementGrants"] = "repository.inheritedManagementGrants",
                        ["revision"] = "commit.revision",
                        ["author"] = "commit.author",
                        ["date"] = "commit.date",
                        ["message"] = "commit.message",
                        ["changedPaths"] = "commit.changedPaths",
                        ["changedPathCount"] = "commit.changedPathCount",
                    }),
                new McpIndexQuerySourceSchema(
                    "changedPaths",
                    "One row per indexed changed path visible to the authenticated user. Use this to ask what a user changed.",
                    Fields:
                    [
                        "repository.name",
                        "repository.createdAt",
                        "repository.labels",
                        "repository.rootAccess",
                        "repository.inheritedContentGrants",
                        "repository.inheritedManagementGrants",
                        "indexed.headRevision",
                        "indexed.revision",
                        "indexed.headTreeRevision",
                        "indexed.propertiesRevision",
                        "indexed.externalsRevision",
                        "indexed.remainingRevisions",
                        "indexed.complete",
                        "commit.revision",
                        "commit.author",
                        "commit.date",
                        "commit.message",
                        "change.action",
                        "change.path",
                    ],
                    Aliases: new Dictionary<string, string>
                    {
                        ["name"] = "repository.name",
                        ["repositoryName"] = "repository.name",
                        ["label"] = "repository.labels",
                        ["labels"] = "repository.labels",
                        ["inheritedContentGrants"] = "repository.inheritedContentGrants",
                        ["inheritedManagementGrants"] = "repository.inheritedManagementGrants",
                        ["revision"] = "commit.revision",
                        ["author"] = "commit.author",
                        ["date"] = "commit.date",
                        ["message"] = "commit.message",
                        ["action"] = "change.action",
                        ["path"] = "change.path",
                    }),
                new McpIndexQuerySourceSchema(
                    "tree",
                    "One row per visible file or folder in the indexed HEAD snapshot. Use this for current file/folder existence queries. tree.extension result values include the leading dot, for example .pri; eq/neq/in filters also accept pri.",
                    Fields:
                    [
                        "repository.name",
                        "repository.createdAt",
                        "repository.labels",
                        "repository.rootAccess",
                        "repository.inheritedContentGrants",
                        "repository.inheritedManagementGrants",
                        "indexed.headRevision",
                        "indexed.revision",
                        "indexed.headTreeRevision",
                        "indexed.propertiesRevision",
                        "indexed.externalsRevision",
                        "indexed.remainingRevisions",
                        "indexed.complete",
                        "tree.revision",
                        "tree.path",
                        "tree.name",
                        "tree.extension",
                        "tree.isDirectory",
                    ],
                    Aliases: new Dictionary<string, string>
                    {
                        ["repositoryName"] = "repository.name",
                        ["label"] = "repository.labels",
                        ["labels"] = "repository.labels",
                        ["inheritedContentGrants"] = "repository.inheritedContentGrants",
                        ["inheritedManagementGrants"] = "repository.inheritedManagementGrants",
                        ["revision"] = "tree.revision",
                        ["snapshotRevision"] = "tree.revision",
                        ["path"] = "tree.path",
                        ["name"] = "tree.name",
                        ["extension"] = "tree.extension",
                        ["isDirectory"] = "tree.isDirectory",
                        ["headTreeRevision"] = "indexed.headTreeRevision",
                        ["propertiesRevision"] = "indexed.propertiesRevision",
                        ["remainingRevisions"] = "indexed.remainingRevisions",
                        ["complete"] = "indexed.complete",
                    }),
                new McpIndexQuerySourceSchema(
                    "externals",
                    "One row per visible svn:externals declaration in the indexed HEAD snapshot. repository.name is the declaring repository. Resolved target repository fields are exposed only when the registered target and target path are readable. Exact eq/in filters on targetRepositoryName use the reverse index. External targets are not recursively scanned.",
                    Fields:
                    [
                        "repository.name",
                        "repository.createdAt",
                        "repository.labels",
                        "repository.rootAccess",
                        "repository.inheritedContentGrants",
                        "repository.inheritedManagementGrants",
                        "indexed.headRevision",
                        "indexed.revision",
                        "indexed.headTreeRevision",
                        "indexed.propertiesRevision",
                        "indexed.externalsRevision",
                        "indexed.remainingRevisions",
                        "indexed.complete",
                        "external.snapshotRevision",
                        "external.parentPath",
                        "external.targetPath",
                        "external.resolvedPath",
                        "external.url",
                        "external.targetRepositoryName",
                        "external.targetRepositoryPath",
                        "external.revision",
                        "external.pegRevision",
                        "external.isPinned",
                        "external.raw",
                    ],
                    Aliases: new Dictionary<string, string>
                    {
                        ["repositoryName"] = "repository.name",
                        ["label"] = "repository.labels",
                        ["labels"] = "repository.labels",
                        ["inheritedContentGrants"] = "repository.inheritedContentGrants",
                        ["inheritedManagementGrants"] = "repository.inheritedManagementGrants",
                        ["snapshotRevision"] = "external.snapshotRevision",
                        ["parentPath"] = "external.parentPath",
                        ["targetPath"] = "external.targetPath",
                        ["name"] = "external.targetPath",
                        ["path"] = "external.resolvedPath",
                        ["resolvedPath"] = "external.resolvedPath",
                        ["url"] = "external.url",
                        ["targetRepository"] = "external.targetRepositoryName",
                        ["targetRepositoryName"] = "external.targetRepositoryName",
                        ["targetRepositoryPath"] = "external.targetRepositoryPath",
                        ["revision"] = "external.revision",
                        ["pegRevision"] = "external.pegRevision",
                        ["isPinned"] = "external.isPinned",
                        ["raw"] = "external.raw",
                        ["externalsRevision"] = "indexed.externalsRevision",
                        ["remainingRevisions"] = "indexed.remainingRevisions",
                        ["complete"] = "indexed.complete",
                    }),
                new McpIndexQuerySourceSchema(
                    "properties",
                    "One row per visible SVN property on the repository root or a directory in the indexed HEAD snapshot. File properties are not indexed.",
                    Fields:
                    [
                        "repository.name",
                        "repository.createdAt",
                        "repository.labels",
                        "repository.rootAccess",
                        "repository.inheritedContentGrants",
                        "repository.inheritedManagementGrants",
                        "indexed.headRevision",
                        "indexed.revision",
                        "indexed.headTreeRevision",
                        "indexed.propertiesRevision",
                        "indexed.externalsRevision",
                        "indexed.remainingRevisions",
                        "indexed.complete",
                        "property.snapshotRevision",
                        "property.path",
                        "property.nodeKind",
                        "property.name",
                        "property.value",
                    ],
                    Aliases: new Dictionary<string, string>
                    {
                        ["repositoryName"] = "repository.name",
                        ["label"] = "repository.labels",
                        ["labels"] = "repository.labels",
                        ["inheritedContentGrants"] = "repository.inheritedContentGrants",
                        ["inheritedManagementGrants"] = "repository.inheritedManagementGrants",
                        ["snapshotRevision"] = "property.snapshotRevision",
                        ["path"] = "property.path",
                        ["nodeKind"] = "property.nodeKind",
                        ["name"] = "property.name",
                        ["propertyName"] = "property.name",
                        ["value"] = "property.value",
                        ["propertyValue"] = "property.value",
                        ["propertiesRevision"] = "indexed.propertiesRevision",
                        ["remainingRevisions"] = "indexed.remainingRevisions",
                        ["complete"] = "indexed.complete",
                    }),
            ],
            Operators: ["eq", "neq", "contains", "startsWith", "endsWith", "gt", "gte", "lt", "lte", "in", "exists"],
            Examples:
            [
                new McpIndexQueryExample(
                    "Repositories where the latest visible indexed commit is by sergey.serb",
                    new RepositoryIndexQueryRequest
                    {
                        From = "repositories",
                        Where = [new RepositoryIndexQueryCondition { Field = "author", Op = "eq", Value = "sergey.serb" }],
                        Select = ["repositoryName", "revision", "author", "date", "message", "indexed.remainingRevisions"],
                    }),
                new McpIndexQueryExample(
                    "Repositories with label PewCB",
                    new RepositoryIndexQueryRequest
                    {
                        From = "repositories",
                        Where = [new RepositoryIndexQueryCondition { Field = "label", Op = "eq", Value = "PewCB" }],
                        Select = ["repositoryName", "labels", "revision", "author"],
                    }),
                new McpIndexQueryExample(
                    "Repositories where sergey.serb committed, most recent matching commit first",
                    new RepositoryIndexQueryRequest
                    {
                        From = "commits",
                        Where = [new RepositoryIndexQueryCondition { Field = "author", Op = "eq", Value = "sergey.serb" }],
                        GroupBy = ["repositoryName"],
                        Select = ["repositoryName", "count", "latest.commit.revision", "latest.commit.date", "latest.commit.message"],
                        OrderBy = [new() { Field = "latest.commit.date", Direction = "desc" }],
                    }),
                new McpIndexQueryExample(
                    "Count commits by either author",
                    new RepositoryIndexQueryRequest
                    {
                        From = "commits",
                        Where = [new() { Field = "author", Op = "in", Values = ["alice", "bob"] }],
                        Limit = 0,
                    }),
                new McpIndexQueryExample(
                    "Changed paths committed by sergey.serb",
                    new RepositoryIndexQueryRequest
                    {
                        From = "changedPaths",
                        Where = [new RepositoryIndexQueryCondition { Field = "author", Op = "eq", Value = "sergey.serb" }],
                        Select = ["repositoryName", "revision", "date", "author", "action", "path"],
                        OrderBy = [new RepositoryIndexQueryOrder { Field = "date", Direction = "desc" }],
                    }),
                new McpIndexQueryExample(
                    "Indexed commits touching CMake files",
                    new RepositoryIndexQueryRequest
                    {
                        From = "changedPaths",
                        Where = [new RepositoryIndexQueryCondition { Field = "path", Op = "contains", Value = "CMake" }],
                        Select = ["repositoryName", "revision", "date", "author", "action", "path"],
                    }),
                new McpIndexQueryExample(
                    "Repositories with README.md in current HEAD",
                    new RepositoryIndexQueryRequest
                    {
                        From = "tree",
                        Where = [new RepositoryIndexQueryCondition { Field = "name", Op = "eq", Value = "README.md" }],
                        Select = ["repositoryName", "path", "isDirectory", "revision"],
                    }),
                new McpIndexQueryExample(
                    "Repositories with .pri files in current HEAD",
                    new RepositoryIndexQueryRequest
                    {
                        From = "tree",
                        Where = [new RepositoryIndexQueryCondition { Field = "extension", Op = "eq", Value = "pri" }],
                        GroupBy = ["repositoryName"],
                        Select = ["repositoryName", "count"],
                    }),
                new McpIndexQueryExample(
                    "Repositories that reference another registered repository",
                    new RepositoryIndexQueryRequest
                    {
                        From = "externals",
                        Where = [new RepositoryIndexQueryCondition { Field = "targetRepositoryName", Op = "eq", Value = "TARGET_REPOSITORY" }],
                        Select = ["repositoryName", "parentPath", "resolvedPath", "targetRepositoryName", "targetRepositoryPath", "revision", "isPinned"],
                    }),
                new McpIndexQueryExample(
                    "Directory/root svn:externals properties in current HEAD",
                    new RepositoryIndexQueryRequest
                    {
                        From = "properties",
                        Where = [new RepositoryIndexQueryCondition { Field = "name", Op = "eq", Value = "svn:externals" }],
                        Select = ["repositoryName", "path", "nodeKind", "name", "value"],
                    }),
                new McpIndexQueryExample(
                    "Unpinned externals in current HEAD",
                    new RepositoryIndexQueryRequest
                    {
                        From = "externals",
                        Where = [new RepositoryIndexQueryCondition { Field = "isPinned", Op = "eq", Value = "false" }],
                        Select = ["repositoryName", "parentPath", "targetPath", "url", "isPinned", "raw"],
                    }),
            ]);
    }
}

public sealed record McpIndexQuerySchemaResult(
    string IndexOnly,
    string ResultFields,
    string Pagination,
    IReadOnlyList<McpIndexQuerySourceSchema> Sources,
    IReadOnlyList<string> Operators,
    IReadOnlyList<McpIndexQueryExample> Examples);

public sealed record McpIndexQuerySourceSchema(
    string From,
    string Description,
    IReadOnlyList<string> Fields,
    IReadOnlyDictionary<string, string> Aliases);

public sealed record McpIndexQueryExample(
    string Description,
    RepositoryIndexQueryRequest Query);

