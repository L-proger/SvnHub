using SvnFlux.Subversion.Interop;
using SvnHub.App.System;
using SvnHub.Infrastructure.System.Native;
using static SvnFlux.Subversion.Interop.libapr_1;
using static SvnFlux.Subversion.Interop.libsvn_repos_1;

namespace SvnHub.Infrastructure.System;

public sealed class SvnRepositoryProvisioner(ISvnRepositoryWriter writer) : ISvnRepositoryProvisioner
{
    public Task CreateAsync(string localPath, bool initializeStandardLayout, string? authorUserName = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Create(localPath);
        return initializeStandardLayout
            ? writer.UploadAsync(localPath, ["trunk", "branches", "tags"], [], "Initialize standard layout (trunk/branches/tags)", authorUserName, cancellationToken)
            : Task.CompletedTask;
    }

    private static unsafe void Create(string path)
    {
        using var pool = new SvnPool();
        svn_repos_t* repository;
        var config = apr_hash_make(pool.Handle);
        // The Apache module shipped by Ubuntu 24.04 must be able to serve this repository.
        apr_hash_set(config, pool.Utf8("compatible-version"), -1, pool.Utf8("1.14"));
        SvnPool.Check(svn_repos_create(&repository, pool.Utf8(SvnPool.LocalPath(path)), null, null, null, config, pool.Handle));
    }
}
