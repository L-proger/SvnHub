using SvnFlux.Subversion.Interop;
using SvnHub.App.System;
using static SvnFlux.Subversion.Interop.libapr_1;
using static SvnFlux.Subversion.Interop.libsvn_fs_1;
using static SvnFlux.Subversion.Interop.svn_node_kind_t;
using static SvnHub.Infrastructure.System.Native.SvnPool;

namespace SvnHub.Infrastructure.System.Native;

internal sealed unsafe partial class SvnRepository
{
    public IReadOnlyList<SvnTreeDifference> CompareFolders(string beforePath, long beforeRevision, string afterPath, Func<string, bool> canRead)
    {
        using var pool = new SvnPool(Pool);
        // The relation API recognizes shared nodes only when both roots belong to the same filesystem handle.
        svn_fs_root_t* beforeRoot;
        Check(svn_fs_revision_root(&beforeRoot, Fs, RevisionValue(beforeRevision).number, pool.Handle));
        var afterRoot = Root;
        svn_node_kind_t left, right;
        Check(svn_fs_check_path(&left, beforeRoot, pool.Utf8(beforePath), pool.Handle));
        Check(svn_fs_check_path(&right, afterRoot, pool.Utf8(afterPath), pool.Handle));
        var changes = new List<SvnTreeDifference>();
        var pending = new Stack<(string Relative, svn_node_kind_t Before, svn_node_kind_t After)>();
        pending.Push(("", left, right));
        using var scratch = new SvnPool(pool);
        while (pending.TryPop(out var node))
        {
            cancellation.ThrowIfCancellationRequested();
            apr_pool_clear(scratch.Handle);
            var oldPath = node.Relative.Length == 0 ? beforePath : beforePath.TrimEnd('/') + "/" + node.Relative;
            var newPath = node.Relative.Length == 0 ? afterPath : afterPath.TrimEnd('/') + "/" + node.Relative;
            if (!canRead(oldPath) || !canRead(newPath)) continue;
            var isDirectory = node.Before == svn_node_dir || node.After == svn_node_dir;
            if (node.Before != node.After)
            {
                var change = node.Before == svn_node_none ? SvnTreeChange.Added :
                    node.After == svn_node_none ? SvnTreeChange.Deleted : SvnTreeChange.Replaced;
                changes.Add(new(node.Relative, change, isDirectory, false));
            }
            else
            {
                var a = scratch.Utf8(oldPath);
                var b = scratch.Utf8(newPath);
                svn_fs_node_relation_t relation;
                Check(svn_fs_node_relation(&relation, beforeRoot, a, afterRoot, b, scratch.Handle));
                if (relation == svn_fs_node_relation_t.svn_fs_node_unchanged) continue;
                int contents = 0, properties = 0;
                if (!isDirectory)
                    Check(svn_fs_contents_different(&contents, beforeRoot, a, afterRoot, b, scratch.Handle));
                if (contents == 0)
                    Check(svn_fs_props_different(&properties, beforeRoot, a, afterRoot, b, scratch.Handle));
                if (contents != 0 || properties != 0)
                    changes.Add(new(node.Relative, SvnTreeChange.Modified, isDirectory, properties != 0));
            }
            if (!isDirectory) continue;

            var children = new Dictionary<string, (svn_node_kind_t Before, svn_node_kind_t After)>(StringComparer.Ordinal);
            if (node.Before == svn_node_dir) AddChildren(beforeRoot, oldPath, true);
            if (node.After == svn_node_dir) AddChildren(afterRoot, newPath, false);
            foreach (var (name, kinds) in children)
                pending.Push((node.Relative.Length == 0 ? name : node.Relative + "/" + name, kinds.Before, kinds.After));

            void AddChildren(svn_fs_root_t* root, string path, bool before)
            {
                var entries = DirectoryEntries(root, path, scratch);
                for (var it = apr_hash_first(scratch.Handle, entries); it != null; it = apr_hash_next(it))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var entry = (svn_fs_dirent_t*)apr_hash_this_val(it);
                    var name = Text(entry->name);
                    var kinds = children.GetValueOrDefault(name);
                    children[name] = before ? (entry->kind, svn_node_none) : (kinds.Before, entry->kind);
                }
            }
        }
        changes.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));
        return changes;
    }

    private static apr_hash_t* DirectoryEntries(svn_fs_root_t* root, string path, SvnPool pool)
    {
        apr_hash_t* entries;
        Check(svn_fs_dir_entries(&entries, root, pool.Utf8(path), pool.Handle));
        return entries;
    }
}
