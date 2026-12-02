using System.Text;
using SvnFlux.Subversion.Interop;
using SvnHub.App.System;
using static SvnFlux.Subversion.Interop.libsvn_diff_1;
using static SvnFlux.Subversion.Interop.libsvn_subr_1;

namespace SvnHub.Infrastructure.System.Native;

public sealed unsafe class SvnTextDiff : ITextDiff
{
    public string Unified(string before, string after, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (before == after) return "";
        using var pool = new SvnPool();
        var original = pool.StringValue(before);
        var modified = pool.StringValue(after);
        svn_diff_t* diff;
        SvnPool.Check(svn_diff_mem_string_diff(&diff, original, modified, svn_diff_file_options_create(pool.Handle), pool.Handle));
        cancellationToken.ThrowIfCancellationRequested();
        var output = svn_stringbuf_create_empty(pool.Handle);
        SvnPool.Check(svn_diff_mem_string_output_unified3(svn_stream_from_stringbuf(output, pool.Handle), diff, 1,
            null, pool.Utf8("before"), pool.Utf8("after"), pool.Utf8("UTF-8"), original, modified, 3, null, null, pool.Handle));
        return Encoding.UTF8.GetString((byte*)output->data, checked((int)output->len));
    }
}
