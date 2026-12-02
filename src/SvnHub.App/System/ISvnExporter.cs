namespace SvnHub.App.System;

public interface ISvnExporter
{
    Task ExportLocalAsync(string repository, string path, long revision, string destination, bool overwrite, CancellationToken cancellationToken);
    Task ExportPublicAsync(Uri url, long? revision, string destination, CancellationToken cancellationToken);
}
