using System.Buffers.Binary;

namespace SvnHub.Web.Support.Solidworks;

// Packed documents use named DEFLATE streams. See github.com/XRTC5/sldprt-export.
// The slices borrow the input buffer. No inflation or external file access here.
internal readonly ref struct SolidWorksDocument(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private const int HeaderSize = 26;
    private static ReadOnlySpan<byte> DeflateHeader => [0x14, 0, 6, 0, 8, 0];

    public SolidWorksStream FindStream(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty) return default;
        var encoded = name.ToArray();
        for (var i = 0; i < encoded.Length; i++)
            encoded[i] = (byte)((encoded[i] << 4) | (encoded[i] >> 4));

        var document = _data;
        while (document.Length >= HeaderSize + name.Length)
        {
            var offset = document[HeaderSize..].IndexOf(encoded);
            if (offset < 0) break;
            var entry = document[offset..];
            document = entry[(HeaderSize + name.Length)..];
            if (!entry.StartsWith(DeflateHeader) ||
                BinaryPrimitives.ReadUInt32LittleEndian(entry[22..]) != name.Length)
                continue;

            var crc = BinaryPrimitives.ReadUInt32LittleEndian(entry[10..]);
            var packed = BinaryPrimitives.ReadInt32LittleEndian(entry[14..]);
            var size = BinaryPrimitives.ReadInt32LittleEndian(entry[18..]);
            if (size <= 0 || packed <= 0 || packed > document.Length) continue;
            // Placeholder entries repeat the name with synthetic checksum and sizes.
            if (crc == 2L * size && packed == size / 2) continue;

            return new SolidWorksStream(document[..packed], crc, size);
        }
        return default;
    }
}

internal readonly ref struct SolidWorksStream(ReadOnlySpan<byte> deflate, uint crc, int size)
{
    public ReadOnlySpan<byte> Deflate { get; } = deflate;
    public uint Crc32 { get; } = crc;
    public int Size { get; } = size;

    public int GzipSize => Deflate.IsEmpty ? 0 : 10 + Deflate.Length + 8;

    public void WriteGzip(Span<byte> destination)
    {
        if (Deflate.IsEmpty) return;
        var gzip = destination[..GzipSize];
        gzip[..10].Clear();
        gzip[0] = 0x1f;
        gzip[1] = 0x8b;
        gzip[2] = 8;
        Deflate.CopyTo(gzip[10..]);
        BinaryPrimitives.WriteUInt32LittleEndian(gzip[^8..], Crc32);
        BinaryPrimitives.WriteInt32LittleEndian(gzip[^4..], Size);
    }
}
