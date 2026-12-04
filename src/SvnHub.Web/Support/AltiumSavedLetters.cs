using System.Buffers.Binary;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using SkiaSharp;

namespace SvnHub.Web.Support;

// LettersGeometry groups the physical-size glyphs by typeface/size and associates each
// group with the original Texts6 record ordinals. Outline coordinates are Altium raw units.
internal sealed class AltiumSavedLetters
{
    private readonly Dictionary<int, Dictionary<char, Letter>> _byText = [];

    public AltiumSavedLetters(PcbDocument board)
    {
        var streams = board.AdditionalStreams;
        if (streams is null || !streams.TryGetValue("LettersGeometry/Data", out var data) ||
            !streams.TryGetValue("LettersGeometry/Header", out var header) || header.Length != 4) return;
        try
        {
            using var reader = new BinaryReader(new MemoryStream(data, writable: false));
            int groups = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (groups < 0 || groups > data.Length / 8) return;
            for (int group = 0; group < groups; group++)
            {
                var letters = new Dictionary<char, Letter>();
                int count = ReadCount(reader, 22);
                for (int i = 0; i < count; i++)
                {
                    var ch = (char)reader.ReadUInt16();
                    int bearing = reader.ReadInt32();
                    reader.ReadInt32();
                    int advance = reader.ReadInt32();
                    long length = reader.ReadInt64();
                    var stream = reader.BaseStream;
                    if (length < 0 || length > stream.Length - stream.Position) throw new InvalidDataException();
                    letters[ch] = new Letter(bearing, advance, data.AsMemory((int)stream.Position, (int)length));
                    stream.Position += length;
                }
                int references = ReadCount(reader, 4);
                for (int i = 0; i < references; i++)
                    _byText[reader.ReadInt32()] = letters;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            _byText.Clear();
        }
    }

    private static int ReadCount(BinaryReader reader, int minimumBytes)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > (reader.BaseStream.Length - reader.BaseStream.Position) / minimumBytes)
            throw new InvalidDataException();
        return count;
    }

    public PcbGlyphOutline? Get(int index, int codepoint)
    {
        if (codepoint > char.MaxValue || !_byText.TryGetValue(index, out var group) ||
            !group.TryGetValue((char)codepoint, out var letter)) return null;
        return letter.GetOutline();
    }

    private sealed class Letter(int bearing, int advance, ReadOnlyMemory<byte> geometry)
    {
        private PcbGlyphOutline? _outline;
        private bool _decoded;

        public PcbGlyphOutline? GetOutline()
        {
            if (_decoded) return _outline;
            _decoded = true;
            var bytes = geometry.Span;
            if (bytes.Length < 8 || BinaryPrimitives.ReadInt32LittleEndian(bytes) != bytes.Length - 4) return null;
            int rings = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
            if (rings < 0 || rings > (bytes.Length - 8) / 8) return null;
            bytes = bytes[(8 + 4 * rings)..]; // hole flags; even-odd fill handles nested contours
            using var builder = new SKPathBuilder();
            for (int i = 0; i < rings; i++)
            {
                if (bytes.Length < 4) return null;
                int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                bytes = bytes[4..];
                if (count < 0 || count > bytes.Length / 16) return null;
                for (int j = 0; j < count; j++)
                {
                    var x = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
                    var y = BinaryPrimitives.ReadDoubleLittleEndian(bytes[8..]);
                    bytes = bytes[16..];
                    if (!(x >= int.MinValue && x <= int.MaxValue && y >= int.MinValue && y <= int.MaxValue))
                        return null;
                    var point = new SKPoint((float)(x / Coord.UnitsPerMil), (float)(-y / Coord.UnitsPerMil));
                    if (j == 0) builder.MoveTo(point);
                    else builder.LineTo(point);
                }
                if (count > 0) builder.Close();
            }
            if (!bytes.IsEmpty) return null;
            using var path = builder.Detach();
            return _outline = PcbGlyphOutline.FromPath(path, Coord.FromRaw(bearing).ToMils(), Coord.FromRaw(advance).ToMils());
        }
    }
}
