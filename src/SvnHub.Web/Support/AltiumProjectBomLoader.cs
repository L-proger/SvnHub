using OriginalCircuit.Altium.Models.Project;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.Web.Support;

public sealed class AltiumProjectBomLoader
{
    private readonly ISvnLookClient _svnlook;
    private readonly AccessService _access;

    public AltiumProjectBomLoader(ISvnLookClient svnlook, AccessService access)
    {
        _svnlook = svnlook;
        _access = access;
    }

    public async Task<AltiumProjectBom?> TryLoadForPcbDocAsync(
        string repoLocalPath,
        Guid repoId,
        Guid userId,
        string pcbDocPath,
        long revision,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        await foreach (var (projectPath, project) in FindReferencingProjectsAsync(
                           repoLocalPath, repoId, userId, pcbDocPath, revision, maxFileBytes, cancellationToken))
        {
            var rows = await LoadProjectBomRowsAsync(
                repoLocalPath,
                repoId,
                userId,
                project,
                projectPath,
                revision,
                maxFileBytes,
                cancellationToken);

            if (rows.Count != 0)
            {
                return new AltiumProjectBom(projectPath, rows);
            }
        }

        return null;
    }

    public async Task<AltiumProjectBomRenderSource> LoadForProjectAsync(
        string repoLocalPath,
        Guid repoId,
        Guid userId,
        string projectPath,
        long revision,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        var normalizedProjectPath = RepositoryPath.Normalize(projectPath);
        if (_access.GetAccess(userId, repoId, normalizedProjectPath) < AccessLevel.Read)
        {
            throw new InvalidOperationException("You do not have read access to this Altium project.");
        }

        var project = await ReadProjectAsync(
            repoLocalPath,
            normalizedProjectPath,
            revision,
            maxFileBytes,
            cancellationToken);

        var pcbDocuments = project.PcbDocuments
            .Select(d => ResolveProjectDocumentPath(normalizedProjectPath, d.DocumentPath))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (pcbDocuments.Length == 0)
        {
            throw new InvalidOperationException("Altium project does not reference a PCB document.");
        }

        foreach (var pcbDocPath in pcbDocuments)
        {
            if (_access.GetAccess(userId, repoId, pcbDocPath) < AccessLevel.Read)
            {
                continue;
            }

            try
            {
                await EnsureServeableFileAsync(repoLocalPath, pcbDocPath, revision, maxFileBytes, cancellationToken);
                var pcbDocBytes = await _svnlook.CatBytesAsync(repoLocalPath, pcbDocPath, revision, cancellationToken);
                var rows = await LoadProjectBomRowsAsync(
                    repoLocalPath,
                    repoId,
                    userId,
                    project,
                    normalizedProjectPath,
                    revision,
                    maxFileBytes,
                    cancellationToken);

                return new AltiumProjectBomRenderSource(
                    normalizedProjectPath,
                    pcbDocPath,
                    pcbDocBytes,
                    rows);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Try the next PCB document if this one is missing or cannot be read at the requested revision.
            }
        }

        throw new InvalidOperationException("Altium project does not contain a readable PCB document.");
    }

    public async Task<AltiumProject?> FindProjectForDocumentAsync(
        string repoLocalPath, Guid repoId, Guid userId, string documentPath, long revision,
        long maxFileBytes, CancellationToken cancellationToken, string? projectPath = null)
    {
        if (projectPath is not null)
        {
            projectPath = RepositoryPath.Normalize(projectPath);
            if (!AltiumPreviewFileClassifier.IsProjectPath(projectPath) ||
                _access.GetAccess(userId, repoId, projectPath) < AccessLevel.Read)
                return null;

            var manifest = await ReadProjectManifestAsync(repoLocalPath, projectPath, revision, maxFileBytes, cancellationToken);
            return manifest.Documents.Any(d => string.Equals(ResolveProjectDocumentPath(projectPath, d.DocumentPath),
                documentPath, StringComparison.OrdinalIgnoreCase)) ? manifest : null;
        }

        await foreach (var (_, project) in FindReferencingProjectsAsync(
                           repoLocalPath, repoId, userId, documentPath, revision, maxFileBytes, cancellationToken))
        {
            return project;
        }
        return null;
    }

    public async Task<IReadOnlyList<AltiumProjectFile>> ListDocumentsAsync(
        string repoLocalPath, Guid repoId, Guid userId, string projectPath, long revision,
        long maxFileBytes, CancellationToken cancellationToken) =>
        (await ReadDocumentsAsync(repoLocalPath, repoId, userId, projectPath, revision, maxFileBytes, cancellationToken)).Files;

    private async Task<(AltiumProject Manifest, IReadOnlyList<AltiumProjectFile> Files)> ReadDocumentsAsync(
        string repoLocalPath, Guid repoId, Guid userId, string projectPath, long revision,
        long maxFileBytes, CancellationToken cancellationToken)
    {
        var access = _access.CreateEvaluationContext(userId);
        if (access.GetAccess(repoId, projectPath) < AccessLevel.Read)
            throw new InvalidOperationException("You do not have read access to this Altium project.");

        var project = await ReadProjectManifestAsync(repoLocalPath, projectPath, revision, maxFileBytes, cancellationToken);
        var directories = new Dictionary<string, ILookup<string, SvnTreeEntry>>(StringComparer.Ordinal);
        var files = new List<AltiumProjectFile>();
        foreach (var document in project.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.DocumentPath?.Trim() is not { Length: > 0 } name) continue;
            var path = ResolveProjectDocumentPath(projectPath, name);
            string? availablePath = null;
            if (path is not null && access.GetAccess(repoId, path) >= AccessLevel.Read)
            {
                var directory = RepositoryPath.GetParent(path);
                if (!directories.TryGetValue(directory, out var entries))
                {
                    IReadOnlyList<SvnTreeEntry> listing;
                    try
                    {
                        listing = await _svnlook.ListTreeAsync(repoLocalPath, directory, revision, cancellationToken);
                    }
                    catch (InvalidOperationException)
                    {
                        // A manifest may refer to a directory absent from this revision.
                        listing = [];
                    }
                    entries = listing.Where(e => !e.IsDirectory).ToLookup(e => e.Name, StringComparer.OrdinalIgnoreCase);
                    directories.Add(directory, entries);
                }
                var matches = entries[Path.GetFileName(path)].ToArray();
                var match = matches.FirstOrDefault(e => e.Path == path) ?? (matches.Length == 1 ? matches[0] : null);
                if (match is not null && access.GetAccess(repoId, match.Path) >= AccessLevel.Read)
                    availablePath = match.Path;
            }
            files.Add(new AltiumProjectFile(name, availablePath));
        }
        return (project, files);
    }

    public Task<object> LoadConnectionsAsync(string repoLocalPath, Guid repoId, Guid userId, string projectPath,
        string boardPath, byte[] boardBytes, long revision, long maxFileBytes, CancellationToken ct) =>
        LoadConnectionsAsync(repoLocalPath, repoId, userId, projectPath, boardPath, AltiumBoardCache.Read(boardBytes, ct),
            boardBytes.LongLength, revision, maxFileBytes, ct);

    internal async Task<object> LoadConnectionsAsync(string repoLocalPath, Guid repoId, Guid userId, string projectPath,
        string boardPath, PcbDocument board, long boardSize, long revision, long maxFileBytes, CancellationToken ct)
    {
        var (manifest, files) = await ReadDocumentsAsync(repoLocalPath, repoId, userId, projectPath, revision, maxFileBytes, ct);
        if (!files.Any(f => f.RepositoryFile == boardPath))
            throw new InvalidOperationException("The board is outside this project.");
        var sheets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long total = boardSize;
        foreach (var path in files.Select(f => f.RepositoryFile).OfType<string>().Distinct()
                     .Where(p => AltiumPreviewFileClassifier.GetKind(p) == AltiumPreviewKind.SchematicDocument))
        {
            var size = await _svnlook.GetFileSizeAsync(repoLocalPath, path, revision, ct);
            if (size > maxFileBytes || (total += size) > Math.Max(maxFileBytes, 192L * 1024 * 1024))
                throw new InvalidOperationException("Project exceeds the linked preview size limit.");
            sheets[path] = await _svnlook.CatBytesAsync(repoLocalPath, path, revision, ct);
        }
        var hierarchy = await ProjectHierarchy.LoadAsync(manifest, (path, usedBy) =>
        {
            var resolved = ResolveProjectDocumentPath(usedBy ?? projectPath, path);
            var actual = files.FirstOrDefault(f => resolved is not null && string.Equals(
                ResolveProjectDocumentPath(projectPath, f.DocumentPath), resolved, StringComparison.OrdinalIgnoreCase))?.RepositoryFile;
            return actual is not null && sheets.TryGetValue(actual, out var data)
                ? (new MemoryStream(data, writable: false), actual) : (null, null);
        }, cancellationToken: ct);
        return AltiumConnectionIndex.BuildIndex(hierarchy, board, ct);
    }

    private async IAsyncEnumerable<(string Path, AltiumProject Project)> FindReferencingProjectsAsync(
        string repoLocalPath,
        Guid repoId,
        Guid userId,
        string documentPath,
        long revision,
        long maxFileBytes,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        documentPath = RepositoryPath.Normalize(documentPath);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var directory = RepositoryPath.GetParent(documentPath);
             ;
             directory = RepositoryPath.GetParent(directory))
        {
            if (!visited.Add(directory))
            {
                yield break;
            }

            IReadOnlyList<SvnTreeEntry> entries;
            try
            {
                entries = await _svnlook.ListTreeAsync(repoLocalPath, directory, revision, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entries = [];
            }

            foreach (var entry in entries
                         .Where(e => !e.IsDirectory)
                         .Where(e => AltiumPreviewFileClassifier.IsProjectPath(e.Name))
                         .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (_access.GetAccess(userId, repoId, entry.Path) < AccessLevel.Read)
                {
                    continue;
                }

                AltiumProject project;
                try
                {
                    project = await ReadProjectManifestAsync(repoLocalPath, entry.Path, revision, maxFileBytes, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    continue;
                }

                if (project.Documents.Any(d => string.Equals(
                    ResolveProjectDocumentPath(entry.Path, d.DocumentPath), documentPath, StringComparison.OrdinalIgnoreCase)))
                {
                    yield return (entry.Path, project);
                }
            }

            if (directory == "/")
            {
                yield break;
            }
        }
    }

    private async Task<AltiumProject> ReadProjectAsync(
        string repoLocalPath,
        string projectPath,
        long revision,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        var project = await ReadProjectManifestAsync(repoLocalPath, projectPath, revision, maxFileBytes, cancellationToken);

        var structurePath = ChangeExtension(projectPath, ".PrjPcbStructure");
        try
        {
            await EnsureServeableFileAsync(repoLocalPath, structurePath, revision, maxFileBytes, cancellationToken);
            var structureText = await _svnlook.CatAsync(repoLocalPath, structurePath, revision, cancellationToken);
            project.Structure = ProjectStructure.Parse(structureText);
        }
        catch
        {
            // Structure is useful for hierarchy, but the flat project document list is enough for BOM.
        }

        return project;
    }

    private async Task<Dictionary<string, AltiumBomRow>> LoadProjectBomRowsAsync(
        string repoLocalPath,
        Guid repoId,
        Guid userId,
        AltiumProject project,
        string projectPath,
        long revision,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        var rows = new Dictionary<string, AltiumBomRow>(StringComparer.OrdinalIgnoreCase);
        var projectParameters = ReadProjectParameters(project);

        foreach (var document in project.SchematicDocuments)
        {
            var schDocPath = ResolveProjectDocumentPath(projectPath, document.DocumentPath);
            if (schDocPath is null || _access.GetAccess(userId, repoId, schDocPath) < AccessLevel.Read)
            {
                continue;
            }

            SchDocument schDocument;
            try
            {
                await EnsureServeableFileAsync(repoLocalPath, schDocPath, revision, maxFileBytes, cancellationToken);
                var bytes = await _svnlook.CatBytesAsync(repoLocalPath, schDocPath, revision, cancellationToken);
                using var stream = new MemoryStream(bytes, writable: false);
                schDocument = new SchDocReader().Read(stream);
                schDocument.FileName = Path.GetFileName(schDocPath);
                schDocument.FilePath = schDocPath;
            }
            catch
            {
                continue;
            }

            foreach (var component in schDocument.Components.OfType<SchComponent>())
            {
                var row = CreateBomRow(component, projectParameters);
                if (row is not null)
                {
                    rows[row.Designator] = row;
                }
            }
        }

        return rows;
    }

    private static AltiumBomRow? CreateBomRow(
        SchComponent component,
        IReadOnlyDictionary<string, string> projectParameters)
    {
        var parameters = ReadComponentParameters(component);
        var designator = ReadDesignator(component, parameters);
        if (string.IsNullOrWhiteSpace(designator))
        {
            return null;
        }

        var description = Lookup(parameters, "Description") ?? component.Description ?? "";
        var value = Lookup(parameters, "Comment")
            ?? component.Comment
            ?? Lookup(parameters, "Value")
            ?? description;
        var footprint = component.CurrentFootprint ?? "";

        AddIfNotEmpty(parameters, "Designator", designator);
        AddIfNotEmpty(parameters, "Comment", value);
        AddIfNotEmpty(parameters, "Description", description);
        AddIfNotEmpty(parameters, "Footprint", footprint);
        AddIfNotEmpty(parameters, "CurrentFootprint", footprint);
        AddIfNotEmpty(parameters, "LibraryRef", component.LibReference);
        AddIfNotEmpty(parameters, "DesignItemId", component.DesignItemId);

        return new AltiumBomRow(designator, value, footprint, description, parameters)
        {
            ProjectParameters = projectParameters,
        };
    }

    private static Dictionary<string, string> ReadComponentParameters(SchComponent component)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in component.Parameters.OfType<SchParameter>())
        {
            AddIfNotEmpty(parameters, parameter.Name, parameter.Value);
        }

        return parameters;
    }

    private static string ReadDesignator(SchComponent component, IReadOnlyDictionary<string, string> parameters)
    {
        var designatorParameter = component.Parameters
            .OfType<SchParameter>()
            .FirstOrDefault(p => string.Equals(p.Name, "Designator", StringComparison.OrdinalIgnoreCase));

        return FirstNotEmpty(
            designatorParameter?.PhysicalDesignator,
            designatorParameter?.Value,
            Lookup(parameters, "Designator"));
    }

    private static Dictionary<string, string> ReadProjectParameters(AltiumProject project)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in project.Parameters)
        {
            AddIfNotEmpty(parameters, parameter.Name, parameter.Value);
        }

        return parameters;
    }

    private async Task<AltiumProject> ReadProjectManifestAsync(
        string repoLocalPath, string projectPath, long revision, long maxFileBytes, CancellationToken cancellationToken)
    {
        await EnsureServeableFileAsync(repoLocalPath, projectPath, revision, maxFileBytes, cancellationToken);
        var bytes = await _svnlook.CatBytesAsync(repoLocalPath, projectPath, revision, cancellationToken);
        using var stream = new MemoryStream(bytes, writable: false);
        var project = new PrjPcbReader().Read(stream, cancellationToken);
        project.FilePath = projectPath;
        return project;
    }

    private static string? ResolveProjectDocumentPath(string projectPath, string? documentPath)
    {
        if (string.IsNullOrWhiteSpace(documentPath))
        {
            return null;
        }

        var normalizedDocumentPath = documentPath.Replace('\\', '/').Trim();
        if (normalizedDocumentPath.Length == 0 || normalizedDocumentPath.StartsWith("//", StringComparison.Ordinal) ||
            normalizedDocumentPath.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        var segments = new List<string>();
        foreach (var segment in RepositoryPath.GetParent(projectPath).Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            segments.Add(segment);
        }

        var documentSegments = normalizedDocumentPath.StartsWith('/')
            ? normalizedDocumentPath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            : normalizedDocumentPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (normalizedDocumentPath.StartsWith('/'))
        {
            segments.Clear();
        }

        foreach (var rawSegment in documentSegments)
        {
            var segment = rawSegment.Trim();
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return RepositoryPath.Normalize("/" + string.Join('/', segments));
    }

    private static string ChangeExtension(string path, string extension)
    {
        var parent = RepositoryPath.GetParent(path);
        var fileName = Path.GetFileNameWithoutExtension(path) + extension;
        return parent == "/" ? "/" + fileName : parent + "/" + fileName;
    }

    private async Task EnsureServeableFileAsync(
        string repoLocalPath,
        string path,
        long revision,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        var size = await _svnlook.GetFileSizeAsync(repoLocalPath, path, revision, cancellationToken);
        if (size > maxFileBytes)
        {
            throw new InvalidOperationException($"Altium project file is too large: {path}");
        }
    }

    private static string? Lookup(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) ? value : null;

    private static void AddIfNotEmpty(Dictionary<string, string> fields, string? key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
        {
            fields.TryAdd(key, value);
        }
    }

    private static string FirstNotEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return "";
    }
}

public sealed record AltiumProjectBom(
    string ProjectPath,
    IReadOnlyDictionary<string, AltiumBomRow> Rows);

public sealed record AltiumProjectFile(string DocumentPath, string? RepositoryFile)
{
    public bool CanPreview => RepositoryFile is not null && AltiumPreviewFileClassifier.IsPreviewablePath(RepositoryFile);
}

public sealed record AltiumProjectBomRenderSource(
    string ProjectPath,
    string PcbDocPath,
    byte[] PcbDocBytes,
    IReadOnlyDictionary<string, AltiumBomRow> Rows);
