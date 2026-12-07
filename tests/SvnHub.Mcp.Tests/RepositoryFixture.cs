using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.Storage;
using SvnHub.Domain;
using SvnHub.Infrastructure.Indexing;
using SvnHub.Infrastructure.System;

namespace SvnHub.Mcp.Tests;

public abstract class RepositoryFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("svnhub-mcp-");
    protected readonly SvnHubOptions Options;
    protected readonly SqliteRepositoryIndexStore Index;
    protected readonly RepositoryIndexQueryService Queries;
    protected readonly RepositoryService Repositories;
    protected readonly AccessService Access;
    protected readonly Guid UserId = Guid.NewGuid();
    protected readonly Repository Repo;
    protected readonly SvnLookClient Svn = new();
    protected readonly HttpContextAccessor Http = new();
    protected readonly PortalState State = PortalState.Empty();
    protected readonly IPortalStore Portal;

    protected RepositoryFixture()
    {
        Options = new() { DataDirectory = directory.FullName };
        Repo = new(Guid.NewGuid(), "Example", Path.Combine(directory.FullName, "repo"), DateTimeOffset.UtcNow, false, ["boards"]);
        State.Repositories.Add(Repo);
        State.Users.Add(new(UserId, "reader", "", null, true, PortalUserRoles.None, DateTimeOffset.UtcNow));
        Grant("/", AccessLevel.Read);
        Grant("/private", AccessLevel.None);
        Http.HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")) };
        Portal = new TestPortal(State);
        Index = new(Options);
        var settings = new SettingsService(Portal, Options, null!);
        Queries = new(Index, Portal, new(Portal, Index, settings));
        Access = new(Portal);
        Repositories = new(Portal, null!, Options, null!, settings, Svn, Index);
    }

    private void Grant(string path, AccessLevel level) =>
        State.PermissionRules.Add(new(Guid.NewGuid(), Repo.Id, path, SubjectType.User, UserId, level, DateTimeOffset.UtcNow));

    public void Dispose()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Index.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared, ForeignKeys = true }.ToString());
        SqliteConnection.ClearPool(connection);
        using var issues = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory.FullName, "issues.db"), ForeignKeys = true }.ToString());
        SqliteConnection.ClearPool(issues);
        if (OperatingSystem.IsWindows())
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.IsReadOnly) file.IsReadOnly = false;
        directory.Delete(recursive: true);
    }

    private sealed class TestPortal(PortalState state) : IPortalStore
    {
        public PortalState Read() => state.Snapshot();
        public void Write(PortalState value) => throw new NotSupportedException();
    }
}
