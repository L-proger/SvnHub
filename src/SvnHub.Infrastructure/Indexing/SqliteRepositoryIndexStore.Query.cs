using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SvnHub.App.Indexing;
using SvnHub.App.Services;
using SvnHub.App.Support;
using SvnHub.Domain;

namespace SvnHub.Infrastructure.Indexing;

public sealed partial class SqliteRepositoryIndexStore
{
    public async Task<RepositoryIndexPage> QueryPageAsync(string source, RepositoryIndexQueryRequest query,
        IReadOnlyList<Repository> repositories, IReadOnlyList<Repository> readableRepositories,
        RepositoryAccessEvaluator.EvaluationContext access, int offset, int limit, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var readable = readableRepositories.ToDictionary(r => r.Id);
        connection.CreateFunction("can_read", (string id, string path) =>
            access.GetAccess(ParseGuid(id), path) >= AccessLevel.Read, isDeterministic: true);
        connection.CreateFunction("target_name", (string? id, string? path) =>
            id != null && path != null && readable.TryGetValue(ParseGuid(id), out var target) &&
            access.GetAccess(target.Id, path) >= AccessLevel.Read ? target.Name : null, isDeterministic: true);
        connection.CreateFunction("first_line", (string? message) =>
            message?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(),
            isDeterministic: true);
        connection.CreateFunction("contains_text", (string? s, string v) => s?.Contains(v, StringComparison.OrdinalIgnoreCase) == true, true);
        connection.CreateFunction("starts_with", (string? s, string v) => s?.StartsWith(v, StringComparison.OrdinalIgnoreCase) == true, true);
        connection.CreateFunction("ends_with", (string? s, string v) => s?.EndsWith(v, StringComparison.OrdinalIgnoreCase) == true, true);

        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$scope", JsonSerializer.Serialize(repositories.Select(r => new
        {
            id = FormatGuid(r.Id), name = r.Name, created = FormatDate(r.CreatedAt),
            labels = RepositoryLabels.Normalize(r.Labels), root = access.GetAccess(r.Id, "/").ToString(),
            content = r.IncludeInheritedContentGrants, management = r.IncludeInheritedManagementGrants,
            full = access.CanReadSubtree(r.Id, "/")
        })));
        var table = new IndexQuerySource(source);
        var predicates = new List<string> { table.Visibility };
        for (var i = 0; i < query.Where.Count; i++)
        {
            var condition = query.Where[i];
            var column = table.Field(condition.Field);
            predicates.Add(FilterSql(command, column, condition, i));
            // Restrict the indexed target ID before resolving names and applying target ACLs.
            if (column.Name == "external.targetRepositoryName" && condition.Op.Trim().ToLowerInvariant() is "eq" or "in")
            {
                var names = string.Equals(condition.Op.Trim(), "in", StringComparison.OrdinalIgnoreCase)
                    ? condition.Values : [condition.Value ?? ""];
                var targets = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var ids = readableRepositories.Where(r => targets.Contains(r.Name)).Select(r => FormatGuid(r.Id));
                predicates.Add($"d.target_repository_id in (select value from json_each({Bind(command, JsonSerializer.Serialize(ids))}))");
            }
        }

        var sourceSql = " from json_each($scope) s join index_repositories ir on ir.repository_id = s.value ->> 'id' " +
            table.Joins + " where " + string.Join(" and ", predicates);
        var groups = query.GroupBy.Select(table.Field).Distinct().ToArray();
        var grouped = groups.Length > 0;
        var partition = string.Join(", ", groups.Select(f => f.Sql));
        var fields = grouped ? table.GroupFields(groups) : table.Fields;
        QueryField OutputField(string name) => fields.TryGetValue(name, out var field)
            ? field : throw new ArgumentException($"Unknown result field '{name}' for this grouping.");
        var selected = query.Select.Contains("*") ? fields.Values.ToArray() : query.Select.Select(OutputField).Distinct().ToArray();
        var order = query.OrderBy.Select(o => (Field: OutputField(o.Field),
            Desc: string.Equals(o.Direction, "desc", StringComparison.OrdinalIgnoreCase))).ToArray();
        if (repositories.Count == 0) return new(0, []);
        command.CommandText = grouped
            ? $"select count(*) from (select 1 {sourceSql} group by {partition})"
            : $"select count(*) {sourceSql}";
        var total = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (limit == 0 || offset >= total) return new(total, []);

        var projection = string.Join(", ", selected.Select(f => f.Sql));
        if (grouped)
        {
            var keys = groups.ToDictionary(g => g.Name, StringComparer.OrdinalIgnoreCase);
            var used = selected.Concat(order.Select(o => o.Field)).Concat(groups.Select(g => OutputField(g.Name))).Distinct().ToArray();
            var rankLatest = used.Any(f => f.Name != "count" && !keys.ContainsKey(f.Name));
            string GroupProjection(QueryField field)
            {
                string expression;
                if (keys.TryGetValue(field.Name, out var key)) expression = key.Sql;
                else if (field.Name == "count") expression = rankLatest ? $"count(*) over (partition by {partition})" : "count(*)";
                else expression = table.Field(field.Name["latest.".Length..]).Sql;
                return $"{expression} as {field.Sql}";
            }

            var inner = string.Join(", ", used.Select(GroupProjection));
            sourceSql = rankLatest
                ? $" from (select {inner}, row_number() over (partition by {partition} order by {table.LatestOrder}) as rn {sourceSql}) where rn = 1"
                : $" from (select {inner} {sourceSql} group by {partition})";
        }
        var sort = order.Select(o => o.Field.Sql + (o.Desc ? " desc" : " asc")).ToList();
        sort.Add(grouped ? string.Join(", ", groups.Select(g => OutputField(g.Name).Sql)) : table.StableOrder);
        command.CommandText = $"select {projection} {sourceSql} order by {string.Join(", ", sort)} limit $limit offset $offset";
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < selected.Length; i++)
                row.Add(selected[i].Name, selected[i].Read(reader, i));
            rows.Add(row);
        }
        return new(total, rows);
    }

    private static string Bind(SqliteCommand command, object? value)
    {
        var name = "$v" + command.Parameters.Count;
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return name;
    }

    private static string FilterSql(SqliteCommand command, QueryField field, RepositoryIndexQueryCondition condition, int index)
    {
        var op = condition.Op.Trim().ToLowerInvariant();
        var expr = field.Sql;
        if (op == "exists") return $"{expr} is not null";
        var labels = field.Kind == FieldKind.Labels;
        if (labels) expr = "label.value collate index_text";
        string predicate;
        if (op is "contains" or "startswith" or "endswith")
        {
            if (string.IsNullOrEmpty(condition.Value)) return "0";
            var function = op switch { "contains" => "contains_text", "startswith" => "starts_with", _ => "ends_with" };
            predicate = $"{function}({expr}, {Bind(command, condition.Value)})";
        }
        else if (op == "in")
        {
            var values = condition.Values.Select((value, n) => field.Parse(value, $"where[{index}].values[{n}]"));
            predicate = $"{expr} in (select value from json_each({Bind(command, JsonSerializer.Serialize(values))}))";
        }
        else
        {
            var comparison = op switch
            {
                "eq" => "is", "neq" => labels ? "is" : "is not", "gt" => ">", "gte" => ">=",
                "lt" => "<", "lte" => "<=", _ => throw new ArgumentException("Unsupported index comparison.")
            };
            predicate = $"{expr} {comparison} {Bind(command, field.Parse(condition.Value, $"where[{index}].value"))}";
        }
        if (!labels) return predicate;
        var exists = op == "neq" ? "not exists" : "exists";
        return $"{exists} (select 1 from json_each({field.Sql}) label where {predicate})";
    }

    private enum FieldKind { Text, Number, Date, Boolean, Labels, Paths }

    private sealed record QueryField(string Name, string Sql, FieldKind Kind)
    {
        public object? Read(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : Kind switch
        {
            FieldKind.Boolean => reader.GetBoolean(i),
            FieldKind.Date => ReadOptionalDate(reader, i),
            FieldKind.Labels => JsonSerializer.Deserialize<string[]>(reader.GetString(i)),
            FieldKind.Paths => JsonSerializer.Deserialize<RepositoryIndexQueryChangedPath[]>(reader.GetString(i)),
            _ => reader.GetValue(i)
        };

        public object? Parse(string? value, string location)
        {
            if (value == null) return null;
            return Kind switch
            {
                FieldKind.Number when long.TryParse(value, CultureInfo.InvariantCulture, out var number) => number,
                FieldKind.Boolean when bool.TryParse(value, out var flag) => flag ? 1 : 0,
                FieldKind.Date when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) => FormatDate(date),
                FieldKind.Number or FieldKind.Boolean or FieldKind.Date => throw new RepositoryIndexQueryException($"{location} '{value}': {Name} expects a {Kind.ToString().ToLowerInvariant()} value."),
                _ => value
            };
        }
    }
}
