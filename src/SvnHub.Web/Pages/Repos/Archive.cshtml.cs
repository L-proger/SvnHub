using System.Buffers;
using System.IO.Compression;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SvnHub.App.Services;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Web.Support;

namespace SvnHub.Web.Pages.Repos;

[AllowAnonymous]
public sealed class ArchiveModel(RepositoryService _repos, AccessService access, ISvnLookClient _svnlook,
    SettingsService _settings, ISvnExporter _exporter, DownloadTickets tickets) : PageModel
{
    private static readonly TimeSpan ExternalZipExportTimeout = TimeSpan.FromMinutes(2);

    public async Task<IActionResult> OnGetAsync(string repoName, string? path, long? rev, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var signed = Request.Query.TryGetValue("ticket", out var ticket);
        if (!signed && User.Identity?.IsAuthenticated != true) return Challenge();

        var repo = _repos.FindByName(repoName);
        if (repo is null || repo.IsArchived) return NotFound();
        var folder = RepositoryPath.Normalize(path);
        Guid? userId;
        if (signed)
        {
            if (rev is null or < 0 || string.IsNullOrWhiteSpace(ticket))
                return StatusCode(StatusCodes.Status403Forbidden);
            userId = tickets.Read(ticket.ToString(), repo.Id, folder, rev.Value, DownloadKind.FolderArchive)?.UserId;
        }
        else
        {
            userId = AccessService.GetUserIdFromClaimsPrincipal(User);
        }
        if (userId is null) return StatusCode(StatusCodes.Status403Forbidden);
        var permissions = access.CreateEvaluationContext(userId.Value);
        if (!permissions.CanReadSubtree(repo.Id, folder)) return StatusCode(StatusCodes.Status403Forbidden);

        if (rev < 0) return BadRequest("Revision must be nonnegative.");
        long effectiveRev;
        try
        {
            using var reader = _svnlook.OpenRevision(repo.LocalPath, rev, cancellationToken);
            if (reader.GetEntry(folder)?.IsDirectory != true) return BadRequest("Path is not a folder.");
            effectiveRev = reader.Revision;
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }

        var exportDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"svnhub-export-{Guid.NewGuid():N}");
        try
        {
            try
            {
                await _exporter.ExportLocalAsync(repo.LocalPath, folder, effectiveRev, exportDir, false, cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }

            var externalNotes = new List<string>();
            await ExportZipExternalsAsync(repo, folder, effectiveRev, permissions, exportDir, externalNotes, cancellationToken);
            if (externalNotes.Count > 0 && GetSafeExportDestination(exportDir, "SVNHUB-EXTERNALS.txt") is { } manifestPath)
            {
                await System.IO.File.WriteAllLinesAsync(
                    manifestPath,
                    [
                        "SvnHub external export notes",
                        "",
                        ..externalNotes,
                    ],
                    cancellationToken);
            }

            var archiveRootName = BuildZipArchiveRootName(repo.Name, folder, effectiveRev);
            var zipName = $"{archiveRootName}.zip";

            Response.ContentType = "application/zip";
            var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(zipName);
            Response.GetTypedHeaders().ContentDisposition = disposition;

            using (var zipStream = new AsyncWriteStream(Response.Body, cancellationToken))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                // Add empty directories explicitly.
                var filesInExport = new EnumerationOptions
                {
                    RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
                };
                foreach (var dir in Directory.EnumerateDirectories(exportDir, "*", filesInExport))
                {
                    if (Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        continue;
                    }

                    var relDir = archiveRootName + "/" + System.IO.Path.GetRelativePath(exportDir, dir).Replace('\\', '/').TrimEnd('/') + "/";
                    archive.CreateEntry(relDir);
                }

                foreach (var file in Directory.EnumerateFiles(exportDir, "*", filesInExport))
                {
                    var relFile = archiveRootName + "/" + System.IO.Path.GetRelativePath(exportDir, file).Replace('\\', '/');
                    var entry = archive.CreateEntry(relFile, CompressionLevel.Fastest);
                    await using var input = System.IO.File.OpenRead(file);
                    await using var output = entry.Open();
                    await input.CopyToAsync(output, cancellationToken);
                }
            }

            await Response.Body.FlushAsync(cancellationToken);
            return new EmptyResult();
        }
        finally
        {
            try
            {
                if (Directory.Exists(exportDir))
                {
                    Directory.Delete(exportDir, recursive: true);
                }
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    private async Task ExportZipExternalsAsync(
        Repository sourceRepo,
        string exportRootPath,
        long sourceRevision,
        RepositoryAccessEvaluator.EvaluationContext permissions,
        string exportDir,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        using var reader = _svnlook.OpenRevision(sourceRepo.LocalPath, sourceRevision, cancellationToken);
        var directories = GetDirectoriesForExternalScan(reader, exportRootPath, notes);
        if (directories.Count == 0)
        {
            return;
        }

        var knownRepositories = _repos.List();
        var svnBaseUrls = _settings.GetEffectiveSvnBaseUrls();
        var svnBaseUrl = svnBaseUrls.FirstOrDefault() ?? _settings.GetEffectiveSvnBaseUrl();

        foreach (var directory in directories)
        {
            IReadOnlyList<SvnProperty> properties;
            try
            {
                properties = reader.Properties(directory);
            }
            catch (Exception ex)
            {
                notes.Add($"{directory}: could not read svn:externals properties: {ex.Message}");
                continue;
            }

            var externalsProperty = properties.FirstOrDefault(p =>
                string.Equals(p.Name, "svn:externals", StringComparison.Ordinal));
            if (string.IsNullOrWhiteSpace(externalsProperty?.Value))
            {
                continue;
            }

            foreach (var external in SvnExternalDefinitionParser.Parse(directory, externalsProperty.Value))
            {
                await ExportSingleZipExternalAsync(
                    sourceRepo,
                    exportRootPath,
                    knownRepositories,
                    svnBaseUrls,
                    svnBaseUrl,
                    external,
                    permissions,
                    exportDir,
                    notes,
                    cancellationToken);
            }
        }
    }

    private static IReadOnlyList<string> GetDirectoriesForExternalScan(
        ISvnRevisionReader reader, string exportRootPath, List<string> notes)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal)
        {
            RepositoryPath.Normalize(exportRootPath),
        };

        IReadOnlyList<SvnTreeEntry> entries;
        try
        {
            entries = reader.ListTree(exportRootPath, recursive: true, includeSizes: false);
        }
        catch (InvalidOperationException ex)
        {
            notes.Add($"{exportRootPath}: could not scan nested directories for svn:externals: {ex.Message}");
            return directories.ToArray();
        }

        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
            {
                directories.Add(RepositoryPath.Normalize(entry.Path));
            }
        }

        return directories
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task ExportSingleZipExternalAsync(
        Repository sourceRepo,
        string exportRootPath,
        IReadOnlyList<Repository> knownRepositories,
        IReadOnlyList<string> svnBaseUrls,
        string svnBaseUrl,
        SvnExternalDefinition external,
        RepositoryAccessEvaluator.EvaluationContext permissions,
        string exportDir,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var destinationRelativePath = GetExternalZipRelativePath(exportRootPath, external);
        if (destinationRelativePath is null)
        {
            notes.Add($"{external.RawDefinition}: skipped because the target path is outside the exported folder.");
            return;
        }

        var destinationPath = GetSafeExportDestination(exportDir, destinationRelativePath);
        if (destinationPath is null)
        {
            notes.Add($"{destinationRelativePath}: skipped because the target path is not safe for ZIP export.");
            return;
        }

        if (System.IO.File.Exists(destinationPath) || Directory.Exists(destinationPath))
        {
            notes.Add($"{destinationRelativePath}: skipped because the destination already exists in the exported tree.");
            return;
        }

        var destinationParent = System.IO.Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(destinationParent))
        {
            Directory.CreateDirectory(destinationParent);
        }

        var externalRevision = RepositoryExternalUrls.TryParseRevision(external.Revision) ?? RepositoryExternalUrls.TryParseRevision(external.PegRevision);
        var internalTarget = RepositoryExternalUrls.TryResolveInternalExternalTarget(sourceRepo.Name, knownRepositories, svnBaseUrls, external);
        if (internalTarget is not null)
        {
            await ExportInternalZipExternalAsync(
                internalTarget.Value,
                externalRevision,
                permissions,
                destinationRelativePath,
                destinationPath,
                notes,
                cancellationToken);
            return;
        }

        await ExportPublicZipExternalAsync(
            sourceRepo,
            svnBaseUrl,
            external,
            externalRevision,
            destinationRelativePath,
            destinationPath,
            notes,
            cancellationToken);
    }

    private async Task ExportInternalZipExternalAsync(
        (string RepoName, string Path) target,
        long? externalRevision,
        RepositoryAccessEvaluator.EvaluationContext permissions,
        string destinationRelativePath,
        string destinationPath,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var targetRepo = _repos.FindByName(target.RepoName);
        if (targetRepo is null || targetRepo.IsArchived)
        {
            notes.Add($"{destinationRelativePath}: skipped because target repository '{target.RepoName}' was not found.");
            return;
        }

        if (!permissions.CanReadSubtree(targetRepo.Id, target.Path))
        {
            notes.Add($"{destinationRelativePath}: skipped because the full external is not readable.");
            return;
        }

        long revision;
        try
        {
            revision = externalRevision ?? await _svnlook.GetYoungestRevisionAsync(targetRepo.LocalPath, cancellationToken);
        }
        catch (Exception ex)
        {
            notes.Add($"{destinationRelativePath}: skipped because target revision could not be resolved: {ex.Message}");
            return;
        }

        await RunExternalExportAsync(
            token => _exporter.ExportLocalAsync(targetRepo.LocalPath, target.Path, revision, destinationPath, true, token),
            destinationRelativePath,
            notes,
            cancellationToken);
    }

    private async Task ExportPublicZipExternalAsync(
        Repository sourceRepo,
        string svnBaseUrl,
        SvnExternalDefinition external,
        long? externalRevision,
        string destinationRelativePath,
        string destinationPath,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var externalHref = RepositoryExternalUrls.BuildExternalHref(svnBaseUrl, sourceRepo.Name, external.ParentPath, external.Url);
        if (string.IsNullOrWhiteSpace(externalHref) ||
            !Uri.TryCreate(externalHref, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            notes.Add($"{destinationRelativePath}: skipped because only public http/https externals can be fetched anonymously.");
            return;
        }

        await RunExternalExportAsync(
            token => _exporter.ExportPublicAsync(uri, externalRevision, destinationPath, token),
            destinationRelativePath,
            notes,
            cancellationToken);
    }

    private static async Task RunExternalExportAsync(
        Func<CancellationToken, Task> export,
        string destinationRelativePath,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ExternalZipExportTimeout);

        try
        {
            await export(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            notes.Add($"{destinationRelativePath}: external export timed out after {ExternalZipExportTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            notes.Add($"{destinationRelativePath}: external export failed: {ex.Message}");
        }
    }

    private static string? GetExternalZipRelativePath(string exportRootPath, SvnExternalDefinition external)
    {
        if (string.IsNullOrWhiteSpace(external.ResolvedPath))
        {
            return null;
        }

        var root = RepositoryPath.Normalize(exportRootPath);
        var target = RepositoryPath.Normalize(external.ResolvedPath);
        string relativePath;
        if (root == "/")
        {
            relativePath = target.TrimStart('/');
        }
        else if (target.StartsWith(root + "/", StringComparison.Ordinal))
        {
            relativePath = target[(root.Length + 1)..];
        }
        else
        {
            return null;
        }

        relativePath = relativePath.Trim().Replace('\\', '/').Trim('/');
        if (relativePath.Length == 0 ||
            relativePath.Contains("../", StringComparison.Ordinal) ||
            relativePath.Contains("/..", StringComparison.Ordinal) ||
            relativePath == "..")
        {
            return null;
        }

        return relativePath;
    }

    private static string? GetSafeExportDestination(string exportDir, string relativePath)
    {
        var normalizedRelative = relativePath.Trim().Replace('\\', '/').Trim('/');
        if (normalizedRelative.Length == 0 ||
            normalizedRelative.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            return null;
        }

        var root = System.IO.Path.GetFullPath(exportDir);
        var destination = System.IO.Path.GetFullPath(
            System.IO.Path.Combine(root, normalizedRelative.Replace('/', System.IO.Path.DirectorySeparatorChar)));
        var rootWithSeparator = root.EndsWith(System.IO.Path.DirectorySeparatorChar)
            ? root
            : root + System.IO.Path.DirectorySeparatorChar;

        if (!destination.StartsWith(rootWithSeparator, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return null;
        for (var current = destination; current.Length > root.Length; current = System.IO.Path.GetDirectoryName(current)!)
        {
            var attributes = new FileInfo(current).Attributes;
            if (attributes != (FileAttributes)(-1) && attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        }
        return destination;
    }

    private static string NormalizeRepoRelativePath(string path)
    {
        var p = path.Trim().Replace('\\', '/').TrimStart('/');

        while (p.Contains("//", StringComparison.Ordinal))
        {
            p = p.Replace("//", "/", StringComparison.Ordinal);
        }

        if (p.Contains("../", StringComparison.Ordinal) || p.Contains("/..", StringComparison.Ordinal))
        {
            return "";
        }

        return p;
    }

    private static string BuildZipArchiveRootName(string repoName, string path, long revision)
    {
        var parts = new List<string> { repoName };
        parts.AddRange(NormalizeRepoRelativePath(path)
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        parts.Add($"r{revision}");

        var name = string.Join("-", parts.Select(SanitizeZipNamePart).Where(p => p.Length > 0));
        return name.Length == 0 ? $"repository-r{revision}" : name;
    }

    private static string SanitizeZipNamePart(string value)
    {
        var chars = value.Trim().Select(ch =>
            char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '_').ToArray();
        var result = new string(chars).Trim('.', '_', '-');
        return result.Length == 0 ? "_" : result;
    }

    private sealed class AsyncWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationToken _ct;

        public AsyncWriteStream(Stream inner, CancellationToken ct)
        {
            _inner = inner;
            _ct = ct;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() =>
            _inner.FlushAsync(_ct).GetAwaiter().GetResult();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            _inner.WriteAsync(buffer.AsMemory(offset, count), _ct).GetAwaiter().GetResult();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                buffer.CopyTo(rented);
                Write(rented, 0, buffer.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);
    }
}
