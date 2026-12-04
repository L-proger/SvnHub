using System.Buffers.Binary;
using System.Text;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Serialization.Binary;

namespace OriginalCircuit.Altium.Serialization.Readers;

/// <summary>Looks up embedded PCB typefaces without inflating unused font files.</summary>
public sealed class PcbEmbeddedFonts
{
    private readonly Dictionary<(string Family, bool Bold, bool Italic), ReadOnlyMemory<byte>> _faces = new();
    private readonly PayloadBudget _budget = new(new AltiumReaderOptions
    {
        MaxInflatedPayloadBytes = 16 * 1024 * 1024,
        MaxInflatedTotalBytes = 32 * 1024 * 1024
    }, null);

    public PcbEmbeddedFonts(PcbDocument board)
    {
        if (board.AdditionalStreams?.TryGetValue("EmbeddedFonts6/Data", out var data) != true) return;
        var remaining = data.AsMemory();
        while (TryTakeBlock(ref remaining, out var family) &&
               TryTakeBlock(ref remaining, out var fullName) &&
               TryTakeBlock(ref remaining, out _) && remaining.Length >= 3)
        {
            bool bold = remaining.Span[0] != 0, italic = remaining.Span[1] != 0;
            remaining = remaining[3..]; // bold, italic, charset
            if (!TryTakeBlock(ref remaining, out var compressed)) break;
            Register(family, bold, italic, compressed);
            Register(fullName, bold, italic, compressed);
        }
    }

    private void Register(ReadOnlyMemory<byte> name, bool bold, bool italic, ReadOnlyMemory<byte> compressed)
    {
        if (name.Length is 0 or > 512 || name.Length % 2 != 0) return;
        var family = Encoding.Unicode.GetString(name.Span).TrimEnd('\0').ToUpperInvariant();
        _faces.TryAdd((family, bold, italic), compressed);
    }

    private static bool TryTakeBlock(ref Memory<byte> remaining, out ReadOnlyMemory<byte> block)
    {
        block = default;
        if (remaining.Length < sizeof(int)) return false;
        var size = BinaryPrimitives.ReadInt32LittleEndian(remaining.Span);
        if ((uint)size > remaining.Length - sizeof(int)) return false;
        block = remaining.Slice(sizeof(int), size);
        remaining = remaining[(sizeof(int) + size)..];
        return true;
    }

    /// <summary>Returns the font file for a matching face, or null when unavailable.</summary>
    public byte[]? Read(string family, bool bold, bool italic)
    {
        if (!_faces.TryGetValue((family.ToUpperInvariant(), bold, italic), out var compressed)) return null;
        try
        {
            return _budget.Inflate(compressed.ToArray(), "PCB font", "EmbeddedFonts6/Data");
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
