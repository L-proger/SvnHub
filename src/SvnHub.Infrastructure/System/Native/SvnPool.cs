using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using SvnFlux.Subversion.Interop;
using static SvnFlux.Subversion.Interop.libapr_1;
using static SvnFlux.Subversion.Interop.libsvn_fs_1;
using static SvnFlux.Subversion.Interop.libsvn_ra_1;
using static SvnFlux.Subversion.Interop.libsvn_subr_1;

namespace SvnHub.Infrastructure.System.Native;

// Each operation owns its allocator. Only SVN's process-wide initialization pool is shared.
internal sealed unsafe class SvnPool : IDisposable
{
    private apr_pool_t* handle;
    internal apr_pool_t* Handle => handle == null ? throw new ObjectDisposedException(nameof(SvnPool)) : handle;

    private static class Runtime
    {
        internal static readonly nint Lifetime = Initialize();
        private static nint Initialize()
        {
            if (apr_initialize() != 0)
                throw new InvalidOperationException("APR initialization failed.");
            var pool = Allocate(null);
            Check(svn_dso_initialize2());
            svn_utf_initialize2(1, pool);
            Check(svn_fs_initialize(pool));
            Check(svn_ra_initialize(pool));
            return (nint)pool;
        }
    }

    internal SvnPool()
    {
        _ = Runtime.Lifetime;
        handle = Allocate(null);
    }

    internal SvnPool(SvnPool parent) => handle = Allocate(parent.Handle);

    private static apr_pool_t* Allocate(apr_pool_t* parent)
    {
        apr_pool_t* pool;
        var status = parent == null
            ? apr_pool_create_unmanaged_ex(&pool, null, null)
            : apr_pool_create_ex(&pool, parent, null, null);
        if (status != 0) throw new OutOfMemoryException($"APR pool creation failed ({status}).");
        return pool;
    }

    internal sbyte* Utf8(string value)
    {
        if (value.Contains('\0')) throw new ArgumentException("Unexpected NUL in an SVN string.");
        var length = Encoding.UTF8.GetByteCount(value);
        var data = (byte*)apr_palloc(Handle, (nuint)length + 1);
        Encoding.UTF8.GetBytes(value, new Span<byte>(data, length));
        data[length] = 0;
        return (sbyte*)data;
    }

    internal static string Text(sbyte* value) => Marshal.PtrToStringUTF8((nint)value) ?? "";
    internal svn_string_t* StringValue(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length == 0) return svn_string_create_empty(Handle);
        fixed (byte* data = bytes) return svn_string_ncreate((sbyte*)data, (nuint)bytes.Length, Handle);
    }

    internal static string Text(svn_string_t* value) =>
        value == null ? "" : Encoding.UTF8.GetString((byte*)value->data, checked((int)value->len));

    internal static void Check(svn_error_t* error)
    {
        if (error == null) return;
        try
        {
            var messages = new List<string>();
            for (var item = error; item != null; item = item->child)
                if (item->message != null) messages.Add(Text(item->message));
            if (messages.Count == 0)
            {
                sbyte* buffer = stackalloc sbyte[1024];
                messages.Add(Text(svn_err_best_message(error, buffer, 1024)));
            }
            throw new InvalidOperationException($"SVN E{error->apr_err}: {string.Join(" — ", messages)}");
        }
        finally { svn_error_clear(error); }
    }

    // The generated bindings use C long for revision numbers (32 bits on Windows, 64 on Linux).
    internal static svn_opt_revision_value_t RevisionValue(long revision)
    {
        svn_opt_revision_value_t value = default;
        SetNumber(ref value.number, revision);
        return value;
    }

    private static void SetNumber<T>(ref T target, long value) where T : IBinaryInteger<T>
        => target = T.CreateChecked(value);

    internal static string LocalPath(string path) => Path.GetFullPath(path).Replace(Path.DirectorySeparatorChar, '/');

    internal static string RepositoryPath(string path)
    {
        var relative = path.Trim('/');
        if (relative.Length == 0) return "/";
        if (relative.Contains('\\') || relative.Contains('\0') || relative.Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("Invalid repository path.", nameof(path));
        return "/" + relative;
    }

    public void Dispose()
    {
        if (handle != null) apr_pool_destroy(handle);
        handle = null;
    }
}
