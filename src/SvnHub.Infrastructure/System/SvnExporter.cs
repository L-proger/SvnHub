using SvnHub.App.System;
using SvnHub.Infrastructure.System.Native;

namespace SvnHub.Infrastructure.System;

public sealed class SvnExporter : ISvnExporter
{
    public Task ExportLocalAsync(string repository, string path, long revision, string destination, bool overwrite, CancellationToken cancellationToken)
    {
        using var client = new SvnClient(cancellationToken);
        client.Export(client.LocalUrl(repository, path), revision, destination, overwrite);
        return Task.CompletedTask;
    }

    public Task ExportPublicAsync(Uri url, long? revision, string destination, CancellationToken cancellationToken)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0)
            throw new ArgumentException("Expected a public HTTP(S) repository URL.", nameof(url));
        using var client = new SvnClient(cancellationToken);
        client.Export(url.AbsoluteUri, revision, destination, true);
        return Task.CompletedTask;
    }
}
