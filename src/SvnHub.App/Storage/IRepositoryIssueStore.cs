namespace SvnHub.App.Storage;

public sealed record IssueDraft(string Title, string Body, IReadOnlyList<string> Labels, Guid? Assignee);

public sealed record IssueCard(string Title, bool Closed, Guid? Assignee);

public sealed record IssueSummary(Guid RepositoryId, int Number, string Title, Guid Author, DateTimeOffset Created,
    bool Closed, IReadOnlyList<string> Labels, Guid? Assignee, int Comments);

[Flags]
public enum IssueParts { None = 0, Description = 1, Activity = 2, Attachments = 4, All = Description | Activity | Attachments }

public enum IssueActivityKind { Comment, Closed, Reopened }

public sealed record IssueActivity(long Id, IssueActivityKind Kind, Guid Author, DateTimeOffset Date, string Body);

public sealed record IssueAttachment(long Id, string FileName, long? ActivityId);
public sealed record IssueFile(string FileName, byte[] Content);

public sealed record IssueThread(IssueSummary Issue, string Body, int EditVersion, IReadOnlyList<IssueActivity> Activity,
    ILookup<long?, IssueAttachment> Attachments);

public sealed record IssueList(IReadOnlyList<IssueSummary> Rows, int Open, int Closed, int Page, int Pages);

public sealed record IssueListFilter(bool? Closed, string Query, string Label = "", Guid? Assignee = null,
    Guid? Author = null, string? MentionedUser = null);

public interface IRepositoryIssueStore
{
    int CountOpen(Guid repository);
    IssueList List(IReadOnlyCollection<Guid> repositories, IssueListFilter filter, int page, int pageSize = 25);
    IssueCard? FindCard(Guid repository, int number);
    IssueThread? Find(Guid repository, int number, int? latestActivityLimit = null, long? beforeActivityId = null, IssueParts parts = IssueParts.All);
    IssueFile? GetAttachment(Guid repository, int number, long attachmentId);
    int Create(Guid repository, Guid author, IssueDraft draft, IReadOnlyList<IssueFile> files);
    bool Edit(Guid repository, int number, int version, IssueDraft draft);
    bool Reply(Guid repository, int number, Guid author, string comment, bool? close, IReadOnlyList<IssueFile> files);
}
