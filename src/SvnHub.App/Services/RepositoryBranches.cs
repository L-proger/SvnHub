using SvnHub.App.System;
using SvnHub.Domain;
using static SvnHub.App.Services.RepositoryAccessEvaluator;

namespace SvnHub.App.Services;

public sealed record RepositoryBranch(string Name, string Path, bool CanCopy)
{
    public bool IsTag => Path.StartsWith("/tags/", StringComparison.Ordinal);
    public bool IsTrunk => Path == "/trunk";
}

public sealed record RepositoryBranches(IReadOnlyList<RepositoryBranch> Items, bool CanCreateBranch, bool CanCreateTag)
{
    public static bool CanBrowse(Guid id, EvaluationContext permissions) =>
        permissions.GetAccess(id, "/") >= AccessLevel.Read || permissions.GetAccess(id, "/trunk") >= AccessLevel.Read ||
        permissions.GetAccess(id, "/branches") >= AccessLevel.Read || permissions.GetAccess(id, "/tags") >= AccessLevel.Read;

    public static bool IsStandard(ISvnRevisionReader reader)
    {
        if (reader.GetEntry("/trunk")?.IsDirectory != true) return false;
        var root = reader.ListTree("/", recursive: false, includeSizes: false);
        return root.Count == 3 && root.All(e => e.IsDirectory && e.Name is "trunk" or "branches" or "tags");
    }

    public static string? RootOf(string path)
    {
        var parts = path.Split('/', 4);
        if (parts.Length < 2 || parts[0] != "") return null;
        if (parts[1] == "trunk") return "/trunk";
        if (parts[1] is not ("branches" or "tags") || parts.Length < 3 || !ValidName(parts[2])) return null;
        return "/" + parts[1] + "/" + parts[2];
    }

    private static bool ValidName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name == name.Trim() && name is not ("." or "..") &&
        !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl);

    public static RepositoryBranches? Read(ISvnRevisionReader reader, Guid id, EvaluationContext permissions)
    {
        if (!CanBrowse(id, permissions) || !IsStandard(reader)) return null;
        var items = new List<RepositoryBranch>();
        if (permissions.GetAccess(id, "/trunk") >= AccessLevel.Read)
            items.Add(new("trunk", "/trunk", permissions.CanReadSubtree(id, "/trunk")));
        foreach (var parent in new[] { "/branches", "/tags" })
        {
            if (permissions.GetAccess(id, parent) < AccessLevel.Read) continue;
            foreach (var entry in reader.ListTree(parent, recursive: false, includeSizes: false))
                if (entry.IsDirectory && ValidName(entry.Name) && permissions.GetAccess(id, entry.Path) >= AccessLevel.Read)
                    items.Add(new(entry.Name, entry.Path, permissions.CanReadSubtree(id, entry.Path)));
        }
        var canCopy = items.Any(i => i.CanCopy);
        return new(items, canCopy && permissions.GetAccess(id, "/branches") >= AccessLevel.Write,
            canCopy && permissions.GetAccess(id, "/tags") >= AccessLevel.Write);
    }

    public static async Task<string> CreateAsync(ISvnLookClient svn, ISvnRepositoryWriter writer, Repository repo,
        EvaluationContext permissions, string author, string source, long? revision, bool tag, string name,
        string message, SvnExternalTargetResolutionContext? pinExternals, CancellationToken cancellationToken)
    {
        if (!ValidName(name)) throw new ArgumentException("Enter a single folder name without slashes or surrounding spaces.");
        if (string.IsNullOrWhiteSpace(message) || message.Contains('\0')) throw new ArgumentException("Enter a commit message.");
        if (RootOf(source) != source) throw new ArgumentException("Select a branch or tag to copy.");
        var parent = tag ? "/tags" : "/branches";
        var target = parent + "/" + name;
        if (!permissions.CanReadSubtree(repo.Id, source) ||
            permissions.GetAccess(repo.Id, parent) < AccessLevel.Write || !permissions.CanWriteSubtree(repo.Id, target))
            throw new UnauthorizedAccessException();

        using var head = svn.OpenRevision(repo.LocalPath, null, cancellationToken);
        if (revision <= 0 || revision > head.Revision) throw new ArgumentException("Invalid source revision.");
        using var historical = revision.HasValue && revision != head.Revision
            ? svn.OpenRevision(repo.LocalPath, revision, cancellationToken) : null;
        var snapshot = historical ?? head;
        if (!IsStandard(head) || historical != null && !IsStandard(historical))
            throw new InvalidOperationException("The standard SVN layout is required at both the source revision and HEAD.");
        if (snapshot.GetEntry(source)?.IsDirectory != true)
            throw new InvalidOperationException($"Source folder does not exist at r{snapshot.Revision}.");
        if (head.GetEntry(target) != null) throw new ArgumentException($"An entry already exists at {target}.");
        var pins = tag && pinExternals != null
            ? TagExternals.Pin(svn, repo, snapshot, source, permissions, pinExternals, cancellationToken)
            : new Dictionary<string, string>();
        await writer.CopyDirectoryAsync(repo.LocalPath, source, snapshot.Revision, target, pins, message.Trim(), author, cancellationToken);
        return target;
    }
}
