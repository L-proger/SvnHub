using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.App.Services;

internal static class TagExternals
{
    // Only an explicit request to pin externals needs to visit the copied directories.
    public static Dictionary<string, string> Pin(ISvnLookClient svn, Repository repo, ISvnRevisionReader snapshot,
        string source, RepositoryAccessEvaluator.EvaluationContext permissions,
        SvnExternalTargetResolutionContext context, CancellationToken cancellationToken)
    {
        var updates = new Dictionary<string, string>(StringComparer.Ordinal);
        var revisions = new Dictionary<Guid, long> { [repo.Id] = snapshot.Revision };
        var pending = new Stack<string>();
        pending.Push(source);
        while (pending.TryPop(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in snapshot.ListTree(folder, recursive: false, includeSizes: false))
                if (entry.IsDirectory) pending.Push(entry.Path);
            var value = snapshot.Properties(folder).FirstOrDefault(p => p.Name == "svn:externals")?.Value;
            if (string.IsNullOrWhiteSpace(value)) continue;
            var lines = value.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var definition = SvnExternalDefinitionParser.Parse(folder, lines[i]).SingleOrDefault();
                if (definition == null) continue;
                if (long.TryParse(definition.Revision, out _) ||
                    definition.Revision == null && long.TryParse(definition.PegRevision, out _)) continue;
                var target = context.Resolve(repo.Name, folder, definition.Url);
                if (target == null || definition.TargetPath == null || definition.Url == null ||
                    definition.Revision is not (null or "HEAD") || definition.PegRevision is not (null or "HEAD") ||
                    permissions.GetAccess(target.RepositoryId, target.Path) < AccessLevel.Read)
                    throw CannotPin(folder, i);
                var external = context.RepositoriesByName[target.RepositoryName];
                using var other = external.Id == repo.Id ? null : svn.OpenRevision(external.LocalPath,
                    revisions.TryGetValue(external.Id, out var pinned) ? pinned : null, cancellationToken);
                var reader = other ?? snapshot;
                if (reader.GetEntry(target.Path) == null) throw CannotPin(folder, i);
                revisions[external.Id] = reader.Revision;

                // A ../ URL would resolve relative to the new tag, which may be at a different depth.
                var url = definition.Url.TrimEnd('@');
                if (url.StartsWith("../", StringComparison.Ordinal) || url.StartsWith("./", StringComparison.Ordinal))
                {
                    var prefix = external.Id == repo.Id ? "^/" : "^/../" + Uri.EscapeDataString(external.Name) + "/";
                    url = prefix + string.Join('/', target.Path.TrimStart('/').Split('/').Select(Uri.EscapeDataString));
                }
                var local = definition.TargetPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
                lines[i] = $"-r{reader.Revision} {url}@{reader.Revision} \"{local}\"";
            }
            var updated = string.Join('\n', lines);
            if (updated != value) updates.Add(folder[source.Length..], updated);
        }
        return updates;
    }

    private static ArgumentException CannotPin(string folder, int i) =>
        new($"Cannot pin svn:externals in {folder}, line {i + 1}. Check the target and read permissions, or turn off pinning.");
}
