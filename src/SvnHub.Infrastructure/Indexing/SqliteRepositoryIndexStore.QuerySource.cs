namespace SvnHub.Infrastructure.Indexing;

public sealed partial class SqliteRepositoryIndexStore
{
    // Only expressions declared here can become SQL identifiers or ordering expressions.
    private sealed class IndexQuerySource
    {
        public Dictionary<string, QueryField> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Joins { get; }
        public string Visibility { get; } = "1";
        public string StableOrder { get; }
        public string LatestOrder { get; }

        public IndexQuerySource(string source)
        {
            Add("repository.name", "s.value ->> 'name'");
            Add("repository.createdAt", "s.value ->> 'created'", FieldKind.Date);
            Add("repository.labels", "s.value -> 'labels'", FieldKind.Labels);
            Add("repository.rootAccess", "s.value ->> 'root'");
            Add("repository.inheritedContentGrants", "s.value ->> 'content'", FieldKind.Boolean);
            Add("repository.inheritedManagementGrants", "s.value ->> 'management'", FieldKind.Boolean);
            Add("indexed.headRevision", "ir.youngest_revision", FieldKind.Number);
            Add("indexed.revision", "ir.indexed_revision", FieldKind.Number);
            Add("indexed.headTreeRevision", "ir.head_tree_revision", FieldKind.Number);
            Add("indexed.propertiesRevision", "ir.properties_revision", FieldKind.Number);
            Add("indexed.externalsRevision", "ir.externals_revision", FieldKind.Number);
            Add("indexed.remainingRevisions", "max(0, ir.youngest_revision - ir.indexed_revision)", FieldKind.Number);
            var snapshot = source switch
            {
                "tree" => " and ir.head_tree_revision = ir.indexed_revision",
                "properties" => " and ir.properties_revision = ir.indexed_revision",
                "externals" => " and ir.externals_revision = ir.indexed_revision",
                _ => ""
            };
            Add("indexed.complete", "(ir.is_missing = 0 and ir.indexed_revision >= ir.youngest_revision" + snapshot + ")", FieldKind.Boolean);
            Add("indexed.lastSuccessAt", "ir.last_success_at", FieldKind.Date);
            Add("indexed.lastError", "ir.last_error");
            Add("indexed.isMissing", "ir.is_missing", FieldKind.Boolean);

            const string visibleChanges = "from changed_paths cp where cp.repository_id = r.repository_id and cp.revision = r.revision and (s.value ->> 'full' or can_read(cp.repository_id, cp.path))";
            var stable = "s.value ->> 'name' collate index_text";
            var latest = "";
            switch (source)
            {
                case "repositories":
                    Joins = $"""
                        left join revisions r on r.repository_id = ir.repository_id and r.revision = (
                            select r.revision from revisions r where r.repository_id = ir.repository_id
                            and r.revision <= ir.indexed_revision and exists (select 1 {visibleChanges})
                            order by r.revision desc limit 1)
                        """;
                    AddRevision("latest");
                    latest = "r.date desc, r.revision desc, ";
                    break;
                case "commits":
                    Joins = "join revisions r on r.repository_id = ir.repository_id";
                    Visibility = $"exists (select 1 {visibleChanges})";
                    AddRevision("commit");
                    Add("commit.changedPathCount", $"(select count(*) {visibleChanges})", FieldKind.Number);
                    Add("commit.changedPaths", $"(select json_group_array(json_object('Action', cp.action, 'Path', cp.path) order by cp.ordinal) {visibleChanges})", FieldKind.Paths);
                    stable += ", r.revision desc";
                    latest = "r.date desc, r.revision desc, ";
                    break;
                case "changedpaths":
                    Joins = "join changed_paths d on d.repository_id = ir.repository_id join revisions r on r.repository_id = d.repository_id and r.revision = d.revision";
                    Visibility = VisiblePath("d.path");
                    AddRevision("commit");
                    Add("change.path", "d.path");
                    Add("change.action", "d.action");
                    stable += ", r.revision desc, d.ordinal";
                    latest = "r.date desc, r.revision desc, ";
                    break;
                case "tree":
                    Joins = "join head_tree_entries d on d.repository_id = ir.repository_id";
                    Visibility = VisiblePath("d.path");
                    Add("tree.revision", "d.revision", FieldKind.Number);
                    Add("tree.path", "d.path");
                    Add("tree.name", "d.name");
                    Add("tree.extension", "d.extension");
                    Add("tree.isDirectory", "d.is_directory", FieldKind.Boolean);
                    stable += ", d.path";
                    latest = "d.revision desc, ";
                    break;
                case "properties":
                    Joins = "join head_properties d on d.repository_id = ir.repository_id";
                    Visibility = VisiblePath("d.path");
                    Add("property.snapshotRevision", "d.snapshot_revision", FieldKind.Number);
                    Add("property.path", "d.path");
                    Add("property.nodeKind", "d.node_kind");
                    Add("property.name", "d.property_name");
                    Add("property.value", "d.property_value");
                    stable += ", d.path, d.property_name";
                    latest = "d.snapshot_revision desc, ";
                    break;
                case "externals":
                    Joins = "join head_externals d on d.repository_id = ir.repository_id";
                    Visibility = VisiblePath("coalesce(d.resolved_path, d.parent_path)");
                    Add("external.snapshotRevision", "d.snapshot_revision", FieldKind.Number);
                    Add("external.parentPath", "d.parent_path");
                    Add("external.targetPath", "d.target_path");
                    Add("external.resolvedPath", "d.resolved_path");
                    Add("external.url", "d.url");
                    Add("external.revision", "d.revision");
                    Add("external.pegRevision", "d.peg_revision");
                    Add("external.isPinned", "d.is_pinned", FieldKind.Boolean);
                    Add("external.raw", "d.raw_definition");
                    const string target = "target_name(d.target_repository_id, d.target_repository_path)";
                    Add("external.targetRepositoryName", target);
                    Add("external.targetRepositoryPath", $"case when {target} is not null then d.target_repository_path end");
                    stable += ", d.parent_path, d.ordinal";
                    latest = "d.snapshot_revision desc, ";
                    break;
                default:
                    throw new ArgumentException("Unknown index query source.");
            }
            StableOrder = stable;
            LatestOrder = latest + stable;
        }

        private static string VisiblePath(string column) => $"(s.value ->> 'full' or can_read(d.repository_id, {column}))";

        private void AddRevision(string prefix)
        {
            Add(prefix + ".revision", "r.revision", FieldKind.Number);
            Add(prefix + ".author", "r.author");
            Add(prefix + ".date", "r.date", FieldKind.Date);
            Add(prefix + ".message", "first_line(r.message)");
        }

        private void Add(string name, string sql, FieldKind kind = FieldKind.Text) =>
            Fields.Add(name, new(name, kind == FieldKind.Text ? sql + " collate index_text" : sql, kind));

        public QueryField Field(string name) => Fields.TryGetValue(name, out var field)
            ? field : throw new ArgumentException($"Unknown source field '{name}'.");

        public Dictionary<string, QueryField> GroupFields(QueryField[] groups)
        {
            var result = new Dictionary<string, QueryField>(StringComparer.OrdinalIgnoreCase);
            void AddOutput(string name, FieldKind kind) => result[name] = new(name, $"\"{name}\"", kind);
            foreach (var field in groups) AddOutput(field.Name, field.Kind);
            AddOutput("count", FieldKind.Number);
            foreach (var field in Fields.Values)
            {
                if (!field.Name.StartsWith("repository.") && !field.Name.StartsWith("indexed."))
                    AddOutput("latest." + field.Name, field.Kind);
            }
            return result;
        }
    }
}
