using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.App.Services;

public enum JenkinsLinkStatus { Ready, Linked, AlreadyLinked, Skipped, Unavailable }
public sealed record JenkinsLinkRow(string Project, JenkinsLinkStatus Status, string? Detail = null,
    Guid? RepositoryId = null, string? RepositoryName = null, string? CheckoutPaths = null);
public sealed record JenkinsLinkReport(int FolderCount, IReadOnlyList<JenkinsLinkRow> Rows);

public sealed partial class RepositoryCiService
{
    public Task<OperationResult<JenkinsLinkReport>> PreviewLinksAsync(Guid actor, Guid serverId, string folder, CancellationToken ct) =>
        InspectLinksAsync(actor, serverId, folder, null, ct);

    public Task<OperationResult<JenkinsLinkReport>> LinkSelectedAsync(Guid actor, Guid serverId,
        IReadOnlyDictionary<string, Guid> selected, CancellationToken ct) =>
        selected.Count == 0 || selected.Keys.Any(name => !JenkinsPath.IsProject(name)) ||
        selected.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count
            ? Task.FromResult(OperationResult<JenkinsLinkReport>.Fail("Select projects to link."))
            : InspectLinksAsync(actor, serverId, "", selected, ct);

    private Task<OperationResult<JenkinsLinkReport>> InspectLinksAsync(Guid actor, Guid serverId, string folder,
        IReadOnlyDictionary<string, Guid>? selected, CancellationToken ct)
    {
        var state = store.Read();
        var server = state.Settings.JenkinsServers.FirstOrDefault(s => s.Id == serverId);
        if (!JenkinsService.IsOwner(state, actor) || server == null || !JenkinsPath.IsFolder(folder))
            return Task.FromResult(OperationResult<JenkinsLinkReport>.Fail(Unavailable));
        if (settings.GetEffectiveSvnBaseUrls(state).Count == 0)
            return Task.FromResult(OperationResult<JenkinsLinkReport>.Fail("Configure the SVN base URL in Server settings first."));

        return jenkins.UseAsync(server, async api =>
        {
            // On confirmation, revisit only the selected projects and their immediate parents.
            var names = selected?.Keys.ToHashSet(StringComparer.Ordinal);
            var pending = new Queue<string>(names == null ? [folder] : names.Select(JenkinsPath.Parent));
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var jobs = new Dictionary<string, JenkinsSvnJob>(StringComparer.Ordinal);
            var rows = new List<JenkinsLinkRow>();
            while (pending.TryDequeue(out var parent))
            {
                if (!visited.Add(parent)) continue;
                var result = await api.GetSvnFolderAsync(parent, names, ct);
                if (result.Value is not { } contents)
                {
                    if (names == null && parent == folder) return OperationResult<JenkinsLinkReport>.Fail(result.Error!);
                    if (names == null) rows.Add(new(parent + "/", JenkinsLinkStatus.Unavailable, result.Error));
                    else
                        foreach (var name in names.Where(n => JenkinsPath.Parent(n) == parent))
                            jobs[name] = new(name, [], result.Error);
                    continue;
                }
                if (names == null)
                    foreach (var child in contents.Folders) pending.Enqueue(child);
                foreach (var job in contents.Jobs)
                    if (names == null || names.Contains(job.FullName)) jobs.TryAdd(job.FullName, job);
            }
            if (names != null)
                foreach (var missing in names.Except(jobs.Keys))
                    rows.Add(new(missing, JenkinsLinkStatus.Unavailable, "Project no longer visible."));

            // Never hold the write lock during Jenkins requests. Recheck access, links and SVN URLs together.
            lock (LinkGate)
            {
                ct.ThrowIfCancellationRequested();
                var current = store.Read();
                if (!JenkinsService.IsOwner(current, actor) || !current.Settings.JenkinsServers.Contains(server))
                    return OperationResult<JenkinsLinkReport>.Fail(Unavailable);
                rows.AddRange(MatchProjects(current, serverId, jobs.Values, selected));
                if (selected != null) SaveLinks(current, actor, serverId, rows, ct);
            }
            return OperationResult<JenkinsLinkReport>.Ok(new(visited.Count,
                rows.OrderBy(r => r.Status).ThenBy(r => r.Project, StringComparer.OrdinalIgnoreCase).ToArray()));
        });
    }

    private IEnumerable<JenkinsLinkRow> MatchProjects(PortalState state, Guid serverId, IEnumerable<JenkinsSvnJob> jobs,
        IReadOnlyDictionary<string, Guid>? selected)
    {
        var bases = settings.GetEffectiveSvnBaseUrls(state);
        var roots = state.Repositories.Where(r => r.IsAvailable)
            .Select(r => (Repo: r, Urls: new SvnRepositoryUrls(bases, r.Name)))
            .SelectMany(pair => pair.Urls.Roots.Select(root => (root, pair)))
            .ToLookup(x => x.root, x => x.pair, StringComparer.Ordinal);
        var linked = state.Repositories.SelectMany(r => r.CiProjects.Where(p => p.ServerId == serverId)
            .Select(p => (p.FullName, Repo: r))).ToLookup(x => x.FullName, x => x.Repo, StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            var row = MatchProject(job, roots, linked);
            if (selected != null && row.Status == JenkinsLinkStatus.Ready)
                row = row.RepositoryId == selected[job.FullName]
                    ? row with { Status = JenkinsLinkStatus.Linked }
                    : new(job.FullName, JenkinsLinkStatus.Skipped, "Repository changed. Scan again.");
            yield return row;
        }
    }

    private void SaveLinks(PortalState state, Guid actor, Guid serverId, IEnumerable<JenkinsLinkRow> rows, CancellationToken ct)
    {
        var additions = rows.Where(r => r.Status == JenkinsLinkStatus.Linked).ToArray();
        if (additions.Length == 0) return;
        var byRepo = additions.ToLookup(r => r.RepositoryId!.Value, row => new CiProject(serverId, row.Project));
        var repos = state.Repositories.Select(repo => !byRepo.Contains(repo.Id) ? repo :
            repo with { CiProjects = [..repo.CiProjects, ..byRepo[repo.Id]] }).ToList();
        var events = additions.Select(row => new AuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, actor,
            "jenkins.link", row.RepositoryName!, true, $"{serverId:D}/{row.Project}"));
        ct.ThrowIfCancellationRequested();
        store.Write(state with { Repositories = repos, AuditEvents = [..state.AuditEvents, ..events] });
    }

    private static JenkinsLinkRow MatchProject(JenkinsSvnJob job,
        ILookup<string, (Repository Repo, SvnRepositoryUrls Urls)> roots, ILookup<string, Repository> linked)
    {
        var name = job.FullName;
        if (job.Error != null) return new(name, JenkinsLinkStatus.Unavailable, job.Error);
        if (job.Sources.Length == 0) return new(name, JenkinsLinkStatus.Skipped, "No supported SVN source.");
        if (!Uri.TryCreate(job.Sources[0], UriKind.Absolute, out var first))
            return new(name, JenkinsLinkStatus.Skipped, "Invalid SVN source.");

        // Look up only complete URL prefixes, then check every source with the usual single-link rules.
        Repository? match = null;
        string[] paths = [];
        var path = first.AbsoluteUri;
        for (var end = path.Length; end > 0; end = path.LastIndexOf('/', end - 1))
        {
            foreach (var candidate in roots[path[..end]])
            {
                var checkouts = candidate.Urls.MatchPaths(job.Sources);
                if (checkouts.Length == 0) continue;
                if (match != null && match.Id != candidate.Repo.Id)
                    return new(name, JenkinsLinkStatus.Skipped, "Ambiguous SVN address.");
                match = candidate.Repo;
                paths = checkouts;
            }
        }
        if (match == null) return new(name, JenkinsLinkStatus.Skipped, "Sources do not match a single available repository.");
        if (linked[name].Any(repo => repo.Id != match.Id))
            return new(name, JenkinsLinkStatus.Skipped, "Already linked to another repository.");
        var status = linked.Contains(name) ? JenkinsLinkStatus.AlreadyLinked : JenkinsLinkStatus.Ready;
        return new(name, status, RepositoryId: match.Id, RepositoryName: match.Name,
            CheckoutPaths: paths is ["/"] ? null : string.Join(", ", paths));
    }
}
