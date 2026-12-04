using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Altium.Rendering;

/// <summary>Physical dimensions and polarity of a PCB text frame, including legacy records.</summary>
public readonly record struct PcbTextFrame(bool Active, bool Inverted, double WidthMils, double HeightMils)
{
    /// <summary>Reads the frame used by both the text layout and the background painter.</summary>
    public static PcbTextFrame From(PcbText text)
    {
        var width = text.InvertedRectWidth > Coord.Zero ? text.InvertedRectWidth : text.InvRectWidth;
        var height = text.InvertedRectHeight > Coord.Zero ? text.InvertedRectHeight : text.InvRectHeight;
        var inverted = text.UseInvertedRectangle || text.Inverted || text.IsInverted;
        var active = width > Coord.Zero && height > Coord.Zero && (text.IsFrame || inverted);
        return new(active, active && inverted, width.ToMils(), height.ToMils());
    }
}
