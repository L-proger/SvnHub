using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SvnFlux.Subversion.Interop;
using SvnHub.App.System;
using static SvnFlux.Subversion.Interop.libapr_1;
using static SvnFlux.Subversion.Interop.libsvn_fs_1;
using static SvnFlux.Subversion.Interop.libsvn_repos_1;
using static SvnFlux.Subversion.Interop.libsvn_subr_1;
using static SvnFlux.Subversion.Interop.libsvn_wc_1;
using static SvnHub.Infrastructure.System.Native.SvnPool;

namespace SvnHub.Infrastructure.System.Native;

internal sealed unsafe class SvnTransaction
{
    private readonly SvnRepository repository;
    private readonly SvnPool pool;
    private readonly svn_fs_root_t* root;
    private readonly CancellationToken cancellation;

    private SvnTransaction(SvnRepository repository, svn_fs_txn_t* transaction, CancellationToken cancellation)
    {
        this.repository = repository;
        this.cancellation = cancellation;
        pool = repository.Pool;
        svn_fs_root_t* txnRoot;
        Check(svn_fs_txn_root(&txnRoot, transaction, pool.Handle));
        root = txnRoot;
    }

    internal static void Commit(string localPath, string? userName, string message, CancellationToken cancellation,
        Action<SvnTransaction> edit, Action<string> postCommitWarning)
    {
        using var repository = new SvnRepository(localPath, null, cancellation);
        var pool = repository.Pool;
        var capabilities = apr_array_make(pool.Handle, 1, sizeof(void*));
        *(sbyte**)apr_array_push(capabilities) = pool.Utf8("mergeinfo");
        Check(svn_repos_remember_client_capabilities(repository.Handle, capabilities));
        var author = pool.Utf8(string.IsNullOrWhiteSpace(userName) ? Environment.UserName : userName);
        svn_fs_access_t* access;
        Check(svn_fs_create_access(&access, author, pool.Handle));
        Check(svn_fs_set_access(repository.Fs, access));
        var props = apr_hash_make(pool.Handle);
        apr_hash_set(props, pool.Utf8("svn:author"), -1, svn_string_create(author, pool.Handle));
        apr_hash_set(props, pool.Utf8("svn:log"), -1, svn_string_create(pool.Utf8(message.ReplaceLineEndings("\n")), pool.Handle));
        svn_fs_txn_t* transaction;
        Check(svn_repos_fs_begin_txn_for_commit2(&transaction, repository.Handle, repository.Number.number, props, pool.Handle));
        var result = RevisionValue(-1);
        try
        {
            edit(new SvnTransaction(repository, transaction, cancellation));
            cancellation.ThrowIfCancellationRequested();
            sbyte* conflict;
            Check(svn_repos_fs_commit_txn(&conflict, repository.Handle, &result.number, transaction, pool.Handle));
        }
        catch (InvalidOperationException ex) when (result.number >= 0)
        {
            // A failed post-commit hook cannot roll back a published revision.
            postCommitWarning($"Committed r{result.number}. {ex.Message}");
        }
        finally
        {
            if (result.number < 0) svn_error_clear(svn_fs_abort_txn(transaction, pool.Handle));
        }
    }

    private sbyte* Target(string path)
    {
        cancellation.ThrowIfCancellationRequested();
        var normalized = RepositoryPath(path);
        if (normalized == "/") throw new ArgumentException("A non-root repository path is required.");
        var name = pool.Utf8(normalized);
        Check(svn_path_check_valid(name, pool.Handle));
        return name;
    }

    internal void Delete(string path) => Check(svn_fs_delete(root, Target(path), pool.Handle));
    internal void MakeDirectory(string path) => Check(svn_fs_make_dir(root, Target(path), pool.Handle));

    internal void CopyDirectory(string path, long revision, string newPath)
    {
        svn_fs_root_t* snapshot;
        Check(svn_fs_revision_root(&snapshot, repository.Fs, RevisionValue(revision).number, pool.Handle));
        var source = Target(path);
        svn_node_kind_t kind;
        Check(svn_fs_check_path(&kind, snapshot, source, pool.Handle));
        if (kind != svn_node_kind_t.svn_node_dir)
            throw new InvalidOperationException($"Source folder does not exist at r{revision}.");
        Copy(snapshot, source, newPath);
    }

    private void Copy(svn_fs_root_t* snapshot, sbyte* source, string newPath)
    {
        var destination = Target(newPath);
        svn_node_kind_t kind;
        Check(svn_fs_check_path(&kind, root, destination, pool.Handle));
        if (kind != svn_node_kind_t.svn_node_none)
            throw new InvalidOperationException($"An entry already exists at {newPath}.");
        Check(svn_fs_copy(snapshot, source, root, destination, pool.Handle));
    }

    internal void Move(string oldPath, string newPath)
    {
        if (newPath.StartsWith(oldPath + "/", StringComparison.Ordinal))
            throw new InvalidOperationException($"Invalid move destination: {newPath}");
        var source = Target(oldPath);
        Copy(repository.Root, source, newPath);
        Check(svn_fs_delete(root, source, pool.Handle));
    }

    internal void Put(string path, byte[] data)
    {
        using var scratch = new SvnPool(pool);
        var target = Target(path);
        svn_node_kind_t kind;
        Check(svn_fs_check_path(&kind, root, target, scratch.Handle));
        if (kind == svn_node_kind_t.svn_node_none)
            Check(svn_fs_make_file(root, target, scratch.Handle));
        svn_stream_t* stream;
        Check(svn_fs_apply_text(&stream, root, target, null, scratch.Handle));
        for (var offset = 0; offset < data.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            nuint count = (nuint)Math.Min(data.Length - offset, 64 * 1024);
            fixed (byte* buffer = &data[offset])
                Check(svn_stream_write(stream, (sbyte*)buffer, &count));
            if (count == 0) throw new IOException("SVN did not accept the file contents.");
            offset += (int)count;
        }
        Check(svn_stream_close(stream));
    }

    internal void Properties(string path, IReadOnlyList<SvnPropertyEdit> edits, bool creating = false)
    {
        var target = Target(path);
        foreach (var edit in edits)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(edit.Name)) continue;
            if (creating && edit.IsDelete) throw new InvalidOperationException($"Cannot delete property {edit.Name} on a new directory.");
            var name = pool.Utf8(edit.Name);
            if (svn_prop_name_is_valid(name) == 0 || svn_prop_is_known_svn_rev_prop(name) != 0 ||
                svn_property_kind2(name) != svn_prop_kind.svn_prop_regular_kind)
                throw new InvalidOperationException($"Invalid node property: {edit.Name}");
            var text = edit.Value ?? "";
            if (svn_prop_needs_translation(name) != 0) text = text.ReplaceLineEndings("\n");
            var value = edit.IsDelete ? null : pool.StringValue(text);
            if (value != null && svn_prop_is_svn_prop(name) != 0)
            {
                svn_node_kind_t kind;
                Check(svn_fs_check_path(&kind, root, target, pool.Handle));
                var node = new PropertyNode { Root = root, Path = target, MimeProperty = pool.Utf8("svn:mime-type") };
                Check(svn_wc_canonicalize_svn_prop(&value, name, value, target, kind, 0, &GetPropertyFile, &node, pool.Handle));
            }
            Check(svn_repos_fs_change_node_prop(root, target, name, value, pool.Handle));
        }
    }

    // The SVN property validator requests the transactional contents when checking svn:eol-style.
    private struct PropertyNode
    {
        internal svn_fs_root_t* Root;
        internal sbyte* Path;
        internal sbyte* MimeProperty;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static svn_error_t* GetPropertyFile(svn_string_t** mime, svn_stream_t* output, void* baton, apr_pool_t* pool)
    {
        var node = (PropertyNode*)baton;
        if (mime != null)
        {
            var error = svn_fs_node_prop(mime, node->Root, node->Path, node->MimeProperty, pool);
            if (error != null) return error;
        }
        if (output == null) return null;
        svn_stream_t* contents;
        var openError = svn_fs_file_contents(&contents, node->Root, node->Path, pool);
        return openError != null ? openError : svn_stream_copy3(contents, svn_stream_disown(output, pool), null, null, pool);
    }
}
