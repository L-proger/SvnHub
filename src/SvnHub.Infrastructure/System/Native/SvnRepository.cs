using System.Globalization;
using SvnFlux.Subversion.Interop;
using SvnHub.App.System;
using SvnHub.Domain;
using static SvnFlux.Subversion.Interop.libapr_1;
using static SvnFlux.Subversion.Interop.libsvn_fs_1;
using static SvnFlux.Subversion.Interop.libsvn_repos_1;
using static SvnFlux.Subversion.Interop.libsvn_subr_1;
using static SvnHub.Infrastructure.System.Native.SvnPool;

namespace SvnHub.Infrastructure.System.Native;

internal sealed unsafe partial class SvnRepository : ISvnRevisionReader
{
    internal SvnPool Pool { get; }
    internal svn_repos_t* Handle { get; }
    internal svn_fs_t* Fs { get; }
    private readonly CancellationToken cancellation;
    private svn_fs_root_t* root;
    private long? youngest;

    internal SvnRepository(string localPath, long? revision, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        this.cancellation = cancellation;
        Pool = new SvnPool();
        try
        {
            using var scratch = new SvnPool(Pool);
            svn_repos_t* repository;
            Check(svn_repos_open3(&repository, Pool.Utf8(LocalPath(localPath)), null, Pool.Handle, scratch.Handle));
            Handle = repository;
            Fs = svn_repos_fs(repository);
            if (revision is < 0) throw new ArgumentOutOfRangeException(nameof(revision));
            Revision = revision ?? YoungestRevision;
        }
        catch { Pool.Dispose(); throw; }
    }

    public long Revision { get; }
    public long YoungestRevision => youngest ??= Youngest();
    internal svn_opt_revision_value_t Number => RevisionValue(Revision);

    internal svn_fs_root_t* Root
    {
        get
        {
            if (root == null)
            {
                svn_fs_root_t* result;
                Check(svn_fs_revision_root(&result, Fs, Number.number, Pool.Handle));
                root = result;
            }
            return root;
        }
    }

    private long Youngest()
    {
        svn_opt_revision_value_t head;
        Check(svn_fs_youngest_rev(&head.number, Fs, Pool.Handle));
        return head.number;
    }

    internal string Uuid()
    {
        sbyte* uuid;
        Check(svn_fs_get_uuid(Fs, &uuid, Pool.Handle));
        return Text(uuid);
    }

    internal string RevisionProperty(string name)
    {
        using var scratch = new SvnPool(Pool);
        svn_string_t* value;
        Check(svn_fs_revision_prop2(&value, Fs, Number.number, scratch.Utf8(name), 1, scratch.Handle, scratch.Handle));
        return Text(value);
    }

    internal DateTimeOffset Date() =>
        DateTimeOffset.Parse(RevisionProperty("svn:date"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    internal long FileSize(string path)
    {
        using var scratch = new SvnPool(Pool);
        return FileSize(scratch.Utf8(RepositoryPath(path)), scratch);
    }

    public SvnTreeEntry? GetEntry(string path)
    {
        using var scratch = new SvnPool(Pool);
        path = RepositoryPath(path);
        var name = scratch.Utf8(path);
        svn_node_kind_t kind;
        Check(svn_fs_check_path(&kind, Root, name, scratch.Handle));
        if (kind == svn_node_kind_t.svn_node_none) return null;
        return new SvnTreeEntry(path[(path.LastIndexOf('/') + 1)..], path, kind == svn_node_kind_t.svn_node_dir)
        {
            SizeBytes = kind == svn_node_kind_t.svn_node_file ? FileSize(name, scratch) : null
        };
    }

    public SvnCopySource? CopySource(string path)
    {
        cancellation.ThrowIfCancellationRequested();
        using var scratch = new SvnPool(Pool);
        svn_fs_root_t* copy;
        sbyte* destination;
        var normalized = RepositoryPath(path);
        Check(svn_fs_closest_copy(&copy, &destination, Root, scratch.Utf8(normalized), scratch.Handle));
        if (copy == null || Text(destination) != normalized) return null;
        sbyte* source;
        svn_opt_revision_value_t revision;
        Check(svn_fs_copied_from(&revision.number, &source, copy, destination, scratch.Handle));
        return source == null ? null : new(Text(source), revision.number);
    }

    public string? PathAtRevision(string path, long revision)
    {
        using var scratch = new SvnPool(Pool);
        var number = RevisionValue(revision);
        var revisions = SingleRevision(number.number, scratch);
        apr_hash_t* locations;
        Check(svn_repos_trace_node_locations(Fs, &locations, scratch.Utf8(RepositoryPath(path)), Number.number,
            revisions, null, null, scratch.Handle));
        var location = (sbyte*)apr_hash_get(locations, &number.number, revisions->elt_size);
        return location == null ? null : Text(location);
    }

    // svn_revnum_t is 32 bits on Windows and 64 bits on Linux.
    private static apr_array_header_t* SingleRevision<T>(T number, SvnPool pool) where T : unmanaged
    {
        var revisions = apr_array_make(pool.Handle, 1, sizeof(T));
        *(T*)apr_array_push(revisions) = number;
        return revisions;
    }

    private long FileSize(sbyte* path, SvnPool scratch)
    {
        svn_dirent_t entry;
        Check(svn_fs_file_length(&entry.size, Root, path, scratch.Handle));
        return entry.size;
    }

    public IReadOnlyList<SvnTreeEntry> ListTree(string path, bool recursive, bool includeSizes)
    {
        var rows = new List<SvnTreeEntry>();
        var pending = new Stack<string>();
        using var sizePool = includeSizes ? new SvnPool(Pool) : null;
        pending.Push(RepositoryPath(path));
        while (pending.TryPop(out var directory))
        {
            using var scratch = new SvnPool(Pool);
            cancellation.ThrowIfCancellationRequested();
            var entries = DirectoryEntries(Root, directory, scratch);
            for (var it = apr_hash_first(scratch.Handle, entries); it != null; it = apr_hash_next(it))
            {
                cancellation.ThrowIfCancellationRequested();
                var entry = (svn_fs_dirent_t*)apr_hash_this_val(it);
                var name = Text(entry->name);
                var fullPath = directory == "/" ? "/" + name : directory + "/" + name;
                var isDirectory = entry->kind == svn_node_kind_t.svn_node_dir;
                long? size = null;
                if (!isDirectory && sizePool != null)
                {
                    apr_pool_clear(sizePool.Handle);
                    size = FileSize(sizePool.Utf8(fullPath), sizePool);
                }
                rows.Add(new(name, fullPath, isDirectory) { SizeBytes = size });
                if (recursive && isDirectory) pending.Push(fullPath);
            }
        }
        return recursive ? rows.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToArray()
            : rows.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Name, StringComparer.Ordinal).ToArray();
    }

    public byte[] ReadFile(string path, int maxBytes, BinaryPrefixFilter? filter = null)
        => ReadContents(path, Math.Max(0, maxBytes), filter);

    internal byte[] ReadAll(string path) => ReadContents(path, long.MaxValue, null);

    private byte[] ReadContents(string path, long limit, BinaryPrefixFilter? filter)
    {
        cancellation.ThrowIfCancellationRequested();
        using var scratch = new SvnPool(Pool);
        var name = scratch.Utf8(RepositoryPath(path));
        var size = checked((int)Math.Min(FileSize(name, scratch), limit));
        if (size == 0) return [];
        var stream = OpenFileStream(name, scratch);
        try
        {
            var prefixSize = filter == null ? 0 : Math.Clamp(filter.ByteCount, 0, size);
            var prefix = new byte[prefixSize];
            Read(stream, prefix);
            if (filter != null && !filter.Accept(prefix)) return [];
            if (size == prefixSize) return prefix;
            var bytes = new byte[size];
            prefix.CopyTo(bytes, 0);
            Read(stream, bytes.AsSpan(prefixSize));
            return bytes;
        }
        finally { CloseFileStream(stream); }
    }

    private nint OpenFileStream(string path, SvnPool scratch) => OpenFileStream(scratch.Utf8(RepositoryPath(path)), scratch);

    private nint OpenFileStream(sbyte* path, SvnPool scratch)
    {
        svn_stream_t* stream;
        Check(svn_fs_file_contents(&stream, Root, path, scratch.Handle));
        return (nint)stream;
    }

    private static void CloseFileStream(nint stream) => Check(svn_stream_close((svn_stream_t*)stream));

    private int ReadChunk(nint stream, Span<byte> destination)
    {
        cancellation.ThrowIfCancellationRequested();
        nuint count = (nuint)Math.Min(destination.Length, 64 * 1024);
        fixed (byte* buffer = destination)
            Check(svn_stream_read_full((svn_stream_t*)stream, (sbyte*)buffer, &count));
        return (int)count;
    }

    private void Read(nint stream, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            var count = ReadChunk(stream, destination);
            if (count == 0) throw new EndOfStreamException("Unexpected end of SVN file.");
            destination = destination[count..];
        }
    }

    public long LastChangedRevision(string path) => History(path, 1)[0].Revision;

    public SvnRevisionInfo Info(long revision)
    {
        cancellation.ThrowIfCancellationRequested();
        using var scratch = new SvnPool(Pool);
        apr_hash_t* props;
        Check(svn_fs_revision_proplist2(&props, Fs, RevisionValue(revision).number, 1, scratch.Handle, scratch.Handle));
        var table = props;
        string Get(string name) => Text((svn_string_t*)apr_hash_get(table, scratch.Utf8(name), -1));
        return new(DateTimeOffset.Parse(Get("svn:date"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
            Get("svn:log").TrimEnd(), Get("svn:author").Trim());
    }

    public IReadOnlyList<SvnProperty> Properties(string path)
    {
        using var scratch = new SvnPool(Pool);
        apr_hash_t* table;
        Check(svn_fs_node_proplist(&table, Root, scratch.Utf8(RepositoryPath(path)), scratch.Handle));
        var rows = new List<SvnProperty>();
        for (var it = apr_hash_first(scratch.Handle, table); it != null; it = apr_hash_next(it))
            rows.Add(new(Text((sbyte*)apr_hash_this_key(it)), Text((svn_string_t*)apr_hash_this_val(it))));
        return rows.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal string? Property(string path, string name)
    {
        using var scratch = new SvnPool(Pool);
        svn_string_t* value;
        Check(svn_fs_node_prop(&value, Root, scratch.Utf8(RepositoryPath(path)), scratch.Utf8(name), scratch.Handle));
        return value == null ? null : Text(value).TrimEnd('\r', '\n');
    }

    public IReadOnlyList<SvnHistoryEntry> History(string path, int limit, Func<SvnHistoryEntry, HistoryDecision>? filter = null)
    {
        using var first = new SvnPool(Pool);
        using var second = new SvnPool(Pool);
        var current = first;
        var next = second;
        svn_fs_history_t* history;
        Check(svn_fs_node_history2(&history, Root, current.Utf8(RepositoryPath(path)), current.Handle, current.Handle));
        var rows = new List<SvnHistoryEntry>();
        var count = limit <= 0 ? 50 : Math.Min(limit, 500);
        while (rows.Count < count)
        {
            cancellation.ThrowIfCancellationRequested();
            Check(svn_fs_history_prev2(&history, history, 1, next.Handle, next.Handle));
            if (history == null) break;
            sbyte* name;
            svn_opt_revision_value_t revision;
            Check(svn_fs_history_location(&name, &revision.number, history, next.Handle));
            var entry = new SvnHistoryEntry(revision.number, Text(name));
            var decision = filter?.Invoke(entry) ?? HistoryDecision.Include;
            if (decision == HistoryDecision.Stop) break;
            if (decision == HistoryDecision.Include) rows.Add(entry);
            apr_pool_clear(current.Handle);
            (current, next) = (next, current);
        }
        return rows;
    }

    public IReadOnlyList<SvnChangedPath> ChangedPaths(long? revision = null)
    {
        using var scratch = new SvnPool(Pool);
        svn_fs_path_change_iterator_t* paths;
        var tree = Root;
        if (revision.HasValue && revision != Revision)
            Check(svn_fs_revision_root(&tree, Fs, RevisionValue(revision.Value).number, scratch.Handle));
        Check(svn_fs_paths_changed3(&paths, tree, scratch.Handle, scratch.Handle));
        var changes = new List<SvnChangedPath>();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            svn_fs_path_change3_t* change;
            Check(svn_fs_path_change_get(&change, paths));
            if (change == null) break;
            var path = Text(&change->path);
            if (change->change_kind == svn_fs_path_change_kind_t.svn_fs_path_change_replace)
            {
                // Existing index entries represent a replacement as a delete followed by an add.
                changes.Add(new("D", path));
                changes.Add(new("A", path));
                continue;
            }
            if (change->change_kind == svn_fs_path_change_kind_t.svn_fs_path_change_reset ||
                (change->change_kind == svn_fs_path_change_kind_t.svn_fs_path_change_modify &&
                 change->text_mod == 0 && change->prop_mod == 0)) continue;
            var action = change->change_kind switch
            {
                svn_fs_path_change_kind_t.svn_fs_path_change_add => "A",
                svn_fs_path_change_kind_t.svn_fs_path_change_delete => "D",
                _ => (change->text_mod != 0 ? "U" : "_") + (change->prop_mod != 0 ? "U" : "")
            };
            changes.Add(new(action, path));
        }
        return changes.OrderBy(c => c.Path, StringComparer.Ordinal).ToArray();
    }

    public void Dispose() => Pool.Dispose();
}
