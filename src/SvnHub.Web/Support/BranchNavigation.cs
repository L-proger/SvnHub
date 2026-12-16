using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.Web.Support;

public sealed record BranchNavigation(string RepoName, string Path, long? ViewRevision,
    long Revision, long Head, RepositoryBranches Catalog)
{
    public string? CurrentRoot => RepositoryBranches.RootOf(Path);
    public bool IsTag => CurrentRoot?.StartsWith("/tags/", StringComparison.Ordinal) == true;
    public int BranchCount => Catalog.Items.Count(i => !i.IsTag && !i.IsTrunk);
    public int TagCount => Catalog.Items.Count(i => i.IsTag);

    public static BranchNavigation? Load(ISvnRevisionReader reader, Repository repo,
        RepositoryAccessEvaluator.EvaluationContext permissions, string path, long? viewRevision)
    {
        var catalog = RepositoryBranches.Read(reader, repo.Id, permissions);
        return catalog == null ? null : new(repo.Name, path, viewRevision, reader.Revision, reader.YoungestRevision, catalog);
    }
}
