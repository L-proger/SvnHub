using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.App.Services;

public static class RepositoryHistory
{
    public static IReadOnlyList<SvnHistoryEntry> VisibleHistory(this ISvnRevisionReader reader,
        string path, int limit, Guid repository, RepositoryAccessEvaluator.EvaluationContext access)
    {
        return reader.History(path, limit, entry =>
        {
            // Stop at an unreadable source of a copy or move.
            if (access.GetAccess(repository, entry.Path) < AccessLevel.Read) return HistoryDecision.Stop;
            if (access.CanReadSubtree(repository, entry.Path)) return HistoryDecision.Include;

            var prefix = entry.Path.TrimEnd('/') + "/";
            var visible = reader.ChangedPaths(entry.Revision).Any(change =>
                (change.Path == entry.Path || change.Path.StartsWith(prefix, StringComparison.Ordinal)) &&
                access.GetAccess(repository, change.Path) >= AccessLevel.Read);
            return visible ? HistoryDecision.Include : HistoryDecision.Skip;
        });
    }
}
