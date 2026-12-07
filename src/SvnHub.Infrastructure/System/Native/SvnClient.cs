using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SvnFlux.Subversion.Interop;
using SvnHub.App.System;
using static SvnFlux.Subversion.Interop.libapr_1;
using static SvnFlux.Subversion.Interop.libsvn_client_1;
using static SvnFlux.Subversion.Interop.libsvn_subr_1;
using static SvnHub.Infrastructure.System.Native.SvnPool;

namespace SvnHub.Infrastructure.System.Native;

// RA handles file:// and anonymous HTTP(S). No working copy or external SVN tools are needed.
internal sealed unsafe class SvnClient : IDisposable
{
    private readonly SvnPool pool;
    private readonly GCHandle baton;
    private readonly svn_client_ctx_t* context;
    private readonly CancellationToken cancellation;

    internal SvnClient(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        this.cancellation = cancellation;
        pool = new SvnPool();
        baton = GCHandle.Alloc(cancellation);
        try
        {
            svn_client_ctx_t* ctx;
            Check(svn_client_create_context2(&ctx, null, pool.Handle));
            context = ctx;
            ctx->cancel_baton = (void*)GCHandle.ToIntPtr(baton);
            ctx->cancel_func = &Cancel;
            var providers = apr_array_make(pool.Handle, 4, sizeof(void*));
            svn_auth_provider_object_t* username;
            svn_auth_get_username_provider(&username, pool.Handle);
            *(svn_auth_provider_object_t**)apr_array_push(providers) = username;
            if (OperatingSystem.IsWindows())
            {
                foreach (var kind in new[] { "ssl_server_trust", "ssl_server_authority" })
                {
                    svn_auth_provider_object_t* provider;
                    Check(svn_auth_get_platform_specific_provider(&provider, pool.Utf8("windows"), pool.Utf8(kind), pool.Handle));
                    if (provider != null) *(svn_auth_provider_object_t**)apr_array_push(providers) = provider;
                }
            }
            svn_auth_provider_object_t* trust;
            svn_auth_get_ssl_server_trust_file_provider(&trust, pool.Handle);
            *(svn_auth_provider_object_t**)apr_array_push(providers) = trust;
            svn_auth_open(&ctx->auth_baton, providers, pool.Handle);
            svn_auth_set_parameter(ctx->auth_baton, pool.Utf8("svn:auth:username"), pool.Utf8(Environment.UserName));
            svn_auth_set_parameter(ctx->auth_baton, pool.Utf8("svn:auth:no-auth-cache"), pool.Utf8("1"));
        }
        catch { Dispose(); throw; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static svn_error_t* Cancel(void* baton)
        => ((CancellationToken)GCHandle.FromIntPtr((nint)baton).Target!).IsCancellationRequested
            ? svn_error_create((int)svn_errno_t.SVN_ERR_CANCELLED, null, null) : null;

    private void Finish(svn_error_t* error)
    {
        if (error != null && cancellation.IsCancellationRequested)
        {
            svn_error_clear(error);
            cancellation.ThrowIfCancellationRequested();
        }
        Check(error);
    }

    internal string LocalUrl(string repository, string path)
    {
        sbyte* url;
        Check(svn_uri_get_file_url_from_dirent(&url, pool.Utf8(LocalPath(repository)), pool.Handle));
        var relative = RepositoryPath(path).TrimStart('/');
        return Text(relative.Length == 0 ? url : svn_path_url_add_component2(url, pool.Utf8(relative), pool.Handle));
    }

    private static svn_opt_revision_t Revision(long? revision) => revision.HasValue
        ? new() { kind = svn_opt_revision_kind.svn_opt_revision_number, value = RevisionValue(revision.Value) }
        : new() { kind = svn_opt_revision_kind.svn_opt_revision_head };

    internal void Export(string url, long? revision, string destination, bool overwrite)
    {
        if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            // Preserve the service account's Subversion servers configuration (proxy and trusted CAs).
            apr_hash_t* config;
            Check(svn_config_get_config(&config, null, pool.Handle));
            context->config = config;
        }
        sbyte* canonical;
        Check(svn_uri_canonicalize_safe(&canonical, null, pool.Utf8(url), pool.Handle, pool.Handle));
        var rev = Revision(revision);
        svn_opt_revision_value_t exported;
        Finish(svn_client_export5(&exported.number, canonical, pool.Utf8(LocalPath(destination)), &rev, &rev,
            overwrite ? 1 : 0, 1, 0, svn_depth_t.svn_depth_infinity, null, context, pool.Handle));
    }

    internal SvnDiff Diff(string repository, string path, long revision, int maxChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        if (revision == 0) return new("", false);
        var before = Revision(revision - 1);
        var after = Revision(revision);
        var target = pool.Utf8(LocalUrl(repository, path));
        var output = new DiffOutput(maxChars);
        var handle = GCHandle.Alloc(output);
        try
        {
            var stream = svn_stream_create((void*)GCHandle.ToIntPtr(handle), pool.Handle);
            svn_stream_set_write(stream, &WriteDiff);
            var error = svn_client_diff7(null, target, &before, target, &after, null, svn_depth_t.svn_depth_infinity,
                0, 0, 0, 1, 0, 0, 0, 0, 1, pool.Utf8("UTF-8"), stream, svn_stream_empty(pool.Handle), null, context, pool.Handle);
            if (output.Failure != null)
            {
                if (error != null) svn_error_clear(error);
                throw new IOException("Failed to collect SVN diff.", output.Failure);
            }
            if (output.Truncated && error != null && svn_error_find_cause(error, (int)svn_errno_t.SVN_ERR_CEASE_INVOCATION) != null)
                svn_error_clear(error);
            else
                Finish(error);
            cancellation.ThrowIfCancellationRequested();
            return output.Result();
        }
        finally { handle.Free(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static svn_error_t* WriteDiff(void* baton, sbyte* data, nuint* length)
    {
        var output = (DiffOutput)GCHandle.FromIntPtr((nint)baton).Target!;
        try
        {
            output.Append(new ReadOnlySpan<byte>(data, checked((int)*length)), false);
            return output.Truncated ? svn_error_create((int)svn_errno_t.SVN_ERR_CEASE_INVOCATION, null, null) : null;
        }
        catch (Exception ex)
        {
            output.Failure = ex;
            return svn_error_create((int)svn_errno_t.SVN_ERR_STREAM_UNEXPECTED_EOF, null, null);
        }
    }

    private sealed class DiffOutput(int limit)
    {
        private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
        private readonly StringBuilder text = new();
        public bool Truncated { get; private set; }
        public Exception? Failure { get; set; }

        public void Append(ReadOnlySpan<byte> bytes, bool flush)
        {
            Span<char> buffer = stackalloc char[1024];
            bool complete;
            do
            {
                decoder.Convert(bytes, buffer, flush, out var consumed, out var written, out complete);
                var take = Math.Min(written, limit - text.Length);
                text.Append(buffer[..take]);
                if (take < written)
                {
                    Truncated = true;
                    return;
                }
                bytes = bytes[consumed..];
            } while (!complete);
        }

        public SvnDiff Result()
        {
            if (!Truncated) Append([], true);
            if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text.Length--;
            return new(text.ToString(), Truncated);
        }
    }

    public void Dispose()
    {
        pool.Dispose();
        baton.Free();
    }
}
