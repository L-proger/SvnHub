using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Infrastructure.System;

namespace SvnHub.Mcp.Tests;

public sealed class RepositoryBranchTests : RepositoryFixture
{
    private readonly SvnRepositoryWriter writer = new();

    private void Grant(string path, AccessLevel level) =>
        State.PermissionRules.Add(new(Guid.NewGuid(), Repo.Id, path, SubjectType.User, UserId, level, DateTimeOffset.UtcNow));

    private async Task InitializeAsync()
    {
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, true);
        Grant("/branches", AccessLevel.Write);
        Grant("/tags", AccessLevel.Write);
        await writer.UploadAsync(Repo.LocalPath, ["trunk/boards"], [new("trunk/boards/readme", "old"u8.ToArray())], "r2");
    }

    private Task<string> Copy(string source, long? revision, bool tag, string name, bool pin = false) =>
        RepositoryBranches.CreateAsync(Svn, writer, Repo, Access.CreateEvaluationContext(UserId), "reader",
            source, revision, tag, name, "Copy for testing",
            pin ? new("", State.Repositories.ToDictionary(r => r.Name), []) : null, default);

    [Fact]
    public async Task HistoricalCopiesHaveAncestryAndTagsRemainEditable()
    {
        await InitializeAsync();
        await writer.EditAsync(Repo.LocalPath, "/trunk/boards/readme", "/trunk/boards/readme", "new"u8.ToArray(), [], "r3");
        var branch = await Copy("/trunk", 2, false, "Плата #1");
        var tag = await Copy(branch, null, true, "v1");
        using (var reader = Svn.OpenRevision(Repo.LocalPath, null))
        {
            Assert.Equal(5, reader.Revision);
            Assert.Equal(new SvnCopySource("/trunk", 2), reader.CopySource(branch));
            Assert.Equal(new SvnCopySource(branch, 4), reader.CopySource(tag));
            Assert.Equal("reader", reader.Info(5).Author);
            Assert.Equal("Copy for testing", reader.Info(5).Log);
            Assert.Equal("old"u8.ToArray(), reader.ReadFile(tag + "/boards/readme", 20));
            Assert.Equal("new"u8.ToArray(), reader.ReadFile("/trunk/boards/readme", 20));
        }
        await writer.CreateDirectoryAsync(Repo.LocalPath, tag + "/extra", [], "edit tag");
        using var edited = Svn.OpenRevision(Repo.LocalPath, null);
        Assert.Equal(new SvnCopySource(branch, 4), edited.CopySource(tag));
        Assert.NotNull(edited.GetEntry(tag + "/extra"));
        Assert.Null(edited.GetEntry(branch + "/extra"));
        await Copy(tag, null, false, "from-tag");
    }

    [Fact]
    public async Task CatalogAndCopiesRespectSubtreePermissions()
    {
        await InitializeAsync();
        await Copy("/trunk", null, false, "private");
        Grant("/branches/private", AccessLevel.None);
        Grant("/trunk/boards/readme", AccessLevel.None);
        using var reader = Svn.OpenRevision(Repo.LocalPath, null);
        var catalog = RepositoryBranches.Read(reader, Repo.Id, Access.CreateEvaluationContext(UserId))!;
        Assert.False(Assert.Single(catalog.Items).CanCopy);
        Assert.False(catalog.CanCreateBranch);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Copy("/trunk", 2, false, "leak"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Copy("/branches/private", null, true, "leak"));
        Grant("/trunk/boards", AccessLevel.Read);
        Grant("/tags/v1/boards", AccessLevel.Read);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Copy("/trunk", null, true, "v1"));
        Grant("/tags", AccessLevel.Read);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Copy("/trunk", null, true, "v2"));
        Assert.Equal(3, await Svn.GetYoungestRevisionAsync(Repo.LocalPath));
    }

    [Fact]
    public async Task RejectsInvalidNamesOverwritesAndNonstandardLayout()
    {
        await InitializeAsync();
        foreach (var name in new[] { "", " ", ".", "..", "../tags/v1", @"a\b", "a/b", "x\0" })
            await Assert.ThrowsAsync<ArgumentException>(() => Copy("/trunk", null, false, name));
        await Assert.ThrowsAsync<ArgumentException>(() => Copy("/trunk/boards", null, false, "nested"));
        await Assert.ThrowsAsync<ArgumentException>(() => Copy("/trunk", 3, false, "future"));
        await Copy("/trunk", null, false, "demo");
        await Assert.ThrowsAsync<ArgumentException>(() => Copy("/trunk", null, false, "demo"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Copy("/branches/demo", 2, true, "absent"));
        await writer.DeleteAsync(Repo.LocalPath, "/tags", "remove tags");
        using var reader = Svn.OpenRevision(Repo.LocalPath, null);
        Assert.Null(RepositoryBranches.Read(reader, Repo.Id, Access.CreateEvaluationContext(UserId)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Copy("/trunk", 2, false, "demo2"));
        Assert.Equal(4, await Svn.GetYoungestRevisionAsync(Repo.LocalPath));
    }

    [Fact]
    public async Task PinningUsesTheOtherRepositoryHeadAndChecksAccessBeforeCopying()
    {
        await InitializeAsync();
        var library = new Repository(Guid.NewGuid(), "Parts", Repo.LocalPath + "-parts", DateTimeOffset.UtcNow, false);
        State.Repositories.Add(library);
        await new SvnRepositoryProvisioner(writer).CreateAsync(library.LocalPath, true);
        await writer.EditAsync(Repo.LocalPath, "/trunk/boards", "/trunk/boards", null,
            [SvnPropertyEdit.Set("svn:externals", "^/../Parts/trunk parts\n")], "r3");
        await Assert.ThrowsAsync<ArgumentException>(() => Copy("/trunk", 3, true, "v1", true));
        State.PermissionRules.Add(new(Guid.NewGuid(), library.Id, "/trunk", SubjectType.User, UserId, AccessLevel.Read, DateTimeOffset.UtcNow));
        var tag = await Copy("/trunk", 3, true, "v1", true);
        using var reader = Svn.OpenRevision(Repo.LocalPath, null);
        Assert.Equal(4, reader.Revision);
        Assert.Equal("-r1 ^/../Parts/trunk@1 \"parts\"\n", Assert.Single(reader.Properties(tag + "/boards")).Value);
        Assert.Equal(new SvnCopySource("/trunk", 3), reader.CopySource(tag));
    }

    [Fact]
    public async Task PinningUpdatesOnlyTheCopyAndFailsAtomicallyForUnresolvedTargets()
    {
        await InitializeAsync();
        const string external = "svn:externals";
        const string value = "# test\n^/trunk/boards \"lib copy\"\n-r2 ^/trunk/boards@2 old\n";
        await writer.EditAsync(Repo.LocalPath, "/trunk", "/trunk", null, [SvnPropertyEdit.Set(external, value)], "r3");
        await Copy("/trunk", null, true, "normal");
        var tag = await Copy("/trunk", 3, true, "pin", true);
        using var reader = Svn.OpenRevision(Repo.LocalPath, null);
        Assert.Equal(5, reader.Revision);
        Assert.Equal(value, Assert.Single(reader.Properties("/trunk")).Value);
        Assert.Equal(value, Assert.Single(reader.Properties("/tags/normal")).Value);
        Assert.Equal("# test\n-r3 ^/trunk/boards@3 \"lib copy\"\n-r2 ^/trunk/boards@2 old\n", Assert.Single(reader.Properties(tag)).Value);
        await writer.EditAsync(Repo.LocalPath, "/trunk/boards", "/trunk/boards", null,
            [SvnPropertyEdit.Set(external, "^/missing missing\n")], "r6");
        await Assert.ThrowsAsync<ArgumentException>(() => Copy("/trunk", null, true, "missing", true));
        Assert.Equal(6, await Svn.GetYoungestRevisionAsync(Repo.LocalPath));
    }
}
