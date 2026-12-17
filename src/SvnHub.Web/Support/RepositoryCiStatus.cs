using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.Web.Support;

public sealed record CiProjectRow(CiProject Project, Uri? Url, CiBuilds? Results, string? Error);

public sealed record CiStatusLine(string Text, DateTimeOffset? ScheduledAt = null);

public sealed record RepositoryCiStatus(string State, IReadOnlyList<CiStatusLine> Lines)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Description => string.Join('\n', Lines.Select(line => line.Text));

    // A failed build must stay visible even if another project is running or unreachable.
    private static readonly CiStatus[] Priority =
    [
        CiStatus.Failure, CiStatus.Unstable, CiStatus.Running, CiStatus.Unknown,
        CiStatus.Aborted, CiStatus.Skipped, CiStatus.Pending, CiStatus.Success
    ];

    public static RepositoryCiStatus For(string root, IEnumerable<CiProjectRow> projects)
    {
        var lines = new List<CiStatusLine> { new($"Latest build · {root.TrimStart('/')}") };
        var states = new HashSet<CiStatus>();
        foreach (var row in projects)
        {
            if (row.Results == null)
            {
                states.Add(CiStatus.Unknown);
                lines.Add(new($"{row.Project.FullName} · Status unavailable"));
                continue;
            }

            foreach (var build in row.Results.Builds)
            {
                if (build.SvnPath is not { } path) continue;
                // A fixed checkout can point to a subdirectory. A Multibranch job names the whole branch.
                if ((row.Results.IsMultibranch ? path : RepositoryBranches.RootOf(path)) != root) continue;
                states.Add(build.Status);
                lines.Add(build.Number.HasValue
                    ? new($"{row.Project.FullName} #{build.Number} · {build.Status}", build.ScheduledAt)
                    : new($"{row.Project.FullName} · No builds"));
            }
        }

        if (states.Count == 0) lines.Add(new("No matching job"));
        var status = Priority.FirstOrDefault(states.Contains, CiStatus.Pending);
        return new(status.ToString(), lines);
    }
}
