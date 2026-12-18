using System.Buffers.Binary;

namespace SvnHub.Web.Support.Solidworks;

internal static class SolidWorksGraphics
{
    // uint32 LE tree length, optional gzip instance tree, then gzip display lists.
    public static byte[]? Extract(ReadOnlySpan<byte> data, bool assembly)
    {
        var document = new SolidWorksDocument(data);
        var graphics = document.FindStream("Contents/DisplayLists"u8);
        if (graphics.Deflate.IsEmpty) return null;

        var tree = assembly ? document.FindStream("swXmlContents/COMPINSTANCETREE"u8) : default;
        var result = new byte[4 + tree.GzipSize + graphics.GzipSize];
        BinaryPrimitives.WriteInt32LittleEndian(result, tree.GzipSize);
        tree.WriteGzip(result.AsSpan(4));
        graphics.WriteGzip(result.AsSpan(4 + tree.GzipSize));
        return result;
    }
}
