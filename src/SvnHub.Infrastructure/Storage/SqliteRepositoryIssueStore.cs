using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SvnHub.App.Configuration;
using SvnHub.App.Storage;

namespace SvnHub.Infrastructure.Storage;

public sealed class SqliteRepositoryIssueStore : IRepositoryIssueStore
{
    private const string SummaryColumns = """
        number, title, author, created, closed, labels, assignee,
        (select count(*) from issue_activity a
          where a.repo = i.repo and a.issue = i.number and a.kind = 0)
        """;
    private readonly string _connectionString;

    public SqliteRepositoryIssueStore(SvnHubOptions options)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(options.DataDirectory, "issues.db"),
            ForeignKeys = true
        }.ToString();
        using var connection = Open();
        using var schema = connection.CreateCommand();
        schema.CommandText = """
            create table if not exists issues (
                repo text not null, number integer not null, author text not null, created integer not null,
                title text not null, body text not null, labels text not null, assignee text,
                closed integer not null default 0, version integer not null default 1,
                primary key(repo, number)
            );
            create index if not exists issues_open on issues(repo) where closed = 0;
            create table if not exists issue_activity (
                id integer primary key, repo text not null, issue integer not null,
                kind integer not null, author text not null, date integer not null, body text not null,
                foreign key(repo, issue) references issues(repo, number)
            );
            create index if not exists issue_activity_thread on issue_activity(repo, issue, id);
            create table if not exists issue_attachments (
                id integer primary key, repo text not null, issue integer not null,
                activity integer references issue_activity(id), filename text not null, content blob not null,
                foreign key(repo, issue) references issues(repo, number)
            );
            create index if not exists issue_attachments_thread on issue_attachments(repo, issue);
            """;
        schema.ExecuteNonQuery();
    }

    public int CountOpen(Guid repository)
    {
        using var connection = Open();
        using var command = Command(connection, repository);
        command.CommandText = "select count(*) from issues where repo = $repo and closed = 0";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public IssueList List(IReadOnlyCollection<Guid> repositories, IssueListFilter filter, int page, int pageSize = 25)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageSize);
        if (repositories.Count == 0) return new([], 0, 0, 1, 1);
        var fromWhere = """
            from issues i where i.repo in (select value from json_each($repositories))
              and ($query = '' or contains_text(title, $query) or contains_text(body, $query)
                   or '#' || number = $query)
              and ($label = '' or exists (select 1 from json_each(i.labels) where value = $label collate issue_label))
              and ($assignee is null or assignee = $assignee)
              and ($author is null or author = $author)
            """;
        using var connection = Open();
        connection.CreateFunction("contains_text", (string value, string term) =>
            value.Contains(term, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        connection.CreateCollation("issue_label", StringComparer.OrdinalIgnoreCase.Compare);
        if (!string.IsNullOrEmpty(filter.MentionedUser))
        {
            var mention = new Regex(@"(?<![\w.@-])@" + Regex.Escape(filter.MentionedUser) + @"(?![\w-]|\.[\w-])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            connection.CreateFunction("mentions_user", (string value) => mention.IsMatch(value), isDeterministic: true);
            fromWhere += """

                  and (mentions_user(i.title) or mentions_user(i.body) or exists
                      (select 1 from issue_activity a where a.repo = i.repo and a.issue = i.number
                          and a.kind = 0 and mentions_user(a.body)))
                """;
        }
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$repositories", JsonSerializer.Serialize(repositories));
        command.Parameters.AddWithValue("$query", filter.Query);
        command.Parameters.AddWithValue("$label", filter.Label);
        command.Parameters.AddWithValue("$assignee", (object?)filter.Assignee?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$author", (object?)filter.Author?.ToString() ?? DBNull.Value);
        command.CommandText = "select count(*) - coalesce(sum(closed), 0), coalesce(sum(closed), 0) " + fromWhere;
        int openCount, closedCount;
        using (var counts = command.ExecuteReader())
        {
            counts.Read();
            openCount = counts.GetInt32(0);
            closedCount = counts.GetInt32(1);
        }
        if (pageSize == 0) return new([], openCount, closedCount, 1, 1);
        var total = filter.Closed switch { true => closedCount, false => openCount, null => openCount + closedCount };
        var pages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        page = Math.Clamp(page, 1, pages);
        if (filter.Closed is bool closed)
        {
            fromWhere += " and closed = $closed";
            command.Parameters.AddWithValue("$closed", closed);
        }
        command.CommandText = $"select {SummaryColumns}, i.repo {fromWhere} order by created desc, number desc, i.repo limit $limit offset $offset";
        command.Parameters.AddWithValue("$limit", pageSize);
        command.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
        using var reader = command.ExecuteReader();
        var rows = new List<IssueSummary>();
        while (reader.Read())
            rows.Add(ReadSummary(reader, reader.GetGuid(8)));
        return new(rows, openCount, closedCount, page, pages);
    }

    public IssueCard? FindCard(Guid repository, int number)
    {
        using var connection = Open();
        using var command = Command(connection, repository);
        command.CommandText = "select title, closed, assignee from issues where repo = $repo and number = $number";
        command.Parameters.AddWithValue("$number", number);
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetBoolean(1), row.IsDBNull(2) ? null : row.GetGuid(2)) : null;
    }

    public IssueThread? Find(Guid repository, int number, int? latestActivityLimit = null, long? beforeActivityId = null, IssueParts parts = IssueParts.All)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = Command(connection, repository, transaction);
        command.Parameters.AddWithValue("$number", number);
        var bodyColumn = parts.HasFlag(IssueParts.Description) ? "body" : "''";
        command.CommandText = $"select {SummaryColumns}, {bodyColumn}, version from issues i where repo = $repo and number = $number";
        IssueSummary issue;
        string body;
        int version;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return null;
            issue = ReadSummary(row, repository);
            body = row.GetString(8);
            version = row.GetInt32(9);
        }
        var activity = new List<IssueActivity>();
        if (parts.HasFlag(IssueParts.Activity))
        {
            command.CommandText = "select id, kind, author, date, body from issue_activity where repo = $repo and issue = $number";
            if (beforeActivityId.HasValue)
            {
                command.CommandText += " and id < $before";
                command.Parameters.AddWithValue("$before", beforeActivityId.Value);
            }
            if (latestActivityLimit.HasValue)
            {
                command.CommandText += " order by id desc limit $limit";
                command.Parameters.AddWithValue("$limit", latestActivityLimit.Value);
            }
            else
            {
                command.CommandText += " order by id";
            }
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    activity.Add(new(reader.GetInt64(0), (IssueActivityKind)reader.GetInt32(1), reader.GetGuid(2),
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)), reader.GetString(4)));
            }
        }
        var files = new List<IssueAttachment>();
        if (parts.HasFlag(IssueParts.Attachments))
        {
            command.CommandText = "select id, filename, activity from issue_attachments where repo = $repo and issue = $number";
            if (!parts.HasFlag(IssueParts.Activity))
                command.CommandText += " and activity is null";
            else if (latestActivityLimit.HasValue || beforeActivityId.HasValue)
            {
                command.CommandText += " and (activity is null or activity in (select value from json_each($activities)))";
                command.Parameters.AddWithValue("$activities", JsonSerializer.Serialize(activity.Select(a => a.Id)));
            }
            command.CommandText += " order by id";
            using var attachments = command.ExecuteReader();
            while (attachments.Read())
                files.Add(new(attachments.GetInt64(0), attachments.GetString(1), attachments.IsDBNull(2) ? null : attachments.GetInt64(2)));
        }
        return new(issue, body, version, activity, files.ToLookup(file => file.ActivityId));
    }

    public IssueFile? GetAttachment(Guid repository, int number, long attachmentId)
    {
        using var connection = Open();
        using var command = Command(connection, repository);
        command.CommandText = "select filename, content from issue_attachments where repo = $repo and issue = $number and id = $id";
        command.Parameters.AddWithValue("$number", number);
        command.Parameters.AddWithValue("$id", attachmentId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetFieldValue<byte[]>(1)) : null;
    }

    public int Create(Guid repository, Guid author, IssueDraft draft, IReadOnlyList<IssueFile> files)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, repository, transaction);
        command.CommandText = """
            insert into issues(repo, number, author, created, title, body, labels, assignee)
            select $repo, coalesce(max(number), 0) + 1, $author, $now, $title, $body, $labels, $assignee
              from issues where repo = $repo returning number
            """;
        AddDraft(command, draft);
        command.Parameters.AddWithValue("$author", author.ToString());
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var number = Convert.ToInt32(command.ExecuteScalar());
        AddAttachments(transaction, repository, number, null, files);
        transaction.Commit();
        return number;
    }

    public bool Edit(Guid repository, int number, int version, IssueDraft draft)
    {
        using var connection = Open();
        using var command = Command(connection, repository);
        command.CommandText = """
            update issues set title = $title, body = $body, labels = $labels, assignee = $assignee, version = version + 1
             where repo = $repo and number = $number and version = $version
            """;
        AddDraft(command, draft);
        command.Parameters.AddWithValue("$number", number);
        command.Parameters.AddWithValue("$version", version);
        return command.ExecuteNonQuery() == 1;
    }

    public bool Reply(Guid repository, int number, Guid author, string comment, bool? close, IReadOnlyList<IssueFile> files)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, repository, transaction);
        command.Parameters.AddWithValue("$number", number);
        if (close.HasValue)
        {
            command.CommandText = "update issues set closed = $closed where repo = $repo and number = $number and closed <> $closed";
            command.Parameters.AddWithValue("$closed", close.Value);
            if (command.ExecuteNonQuery() != 1) return false;
        }
        command.CommandText = """
            insert into issue_activity(repo, issue, kind, author, date, body)
            values($repo, $number, $kind, $author, $date, $body) returning id
            """;
        command.Parameters.AddWithValue("$author", author.ToString());
        command.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var kind = command.Parameters.Add("$kind", SqliteType.Integer);
        var body = command.Parameters.Add("$body", SqliteType.Text);
        if (comment.Length > 0 || files.Count > 0)
        {
            kind.Value = (int)IssueActivityKind.Comment;
            body.Value = comment;
            var activityId = Convert.ToInt64(command.ExecuteScalar());
            AddAttachments(transaction, repository, number, activityId, files);
        }
        if (close.HasValue)
        {
            kind.Value = (int)(close.Value ? IssueActivityKind.Closed : IssueActivityKind.Reopened);
            body.Value = "";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return true;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static void AddAttachments(SqliteTransaction transaction, Guid repository, int number, long? activityId, IReadOnlyList<IssueFile> files)
    {
        if (files.Count == 0) return;
        using var command = Command(transaction.Connection!, repository, transaction);
        command.CommandText = "insert into issue_attachments(repo, issue, activity, filename, content) values ($repo, $number, $activity, $name, $data)";
        command.Parameters.AddWithValue("$number", number);
        command.Parameters.AddWithValue("$activity", (object?)activityId ?? DBNull.Value);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var data = command.Parameters.Add("$data", SqliteType.Blob);
        foreach (var file in files)
        {
            name.Value = file.FileName;
            data.Value = file.Content;
            command.ExecuteNonQuery();
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, Guid repository, SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$repo", repository.ToString());
        return command;
    }

    private static void AddDraft(SqliteCommand command, IssueDraft draft)
    {
        command.Parameters.AddWithValue("$title", draft.Title);
        command.Parameters.AddWithValue("$body", draft.Body);
        command.Parameters.AddWithValue("$labels", JsonSerializer.Serialize(draft.Labels));
        command.Parameters.AddWithValue("$assignee", (object?)draft.Assignee?.ToString() ?? DBNull.Value);
    }

    private static IssueSummary ReadSummary(SqliteDataReader row, Guid repository) => new(
        repository, row.GetInt32(0), row.GetString(1), row.GetGuid(2), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(3)),
        row.GetBoolean(4), JsonSerializer.Deserialize<string[]>(row.GetString(5))!, row.IsDBNull(6) ? null : row.GetGuid(6),
        row.GetInt32(7));
}
