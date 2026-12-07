using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;

namespace OriginalCircuit.Altium.Rendering;

/// <summary>
/// Public facade for Altium's built-in PCB stroke-font geometry.
/// </summary>
public static class AltiumStrokeTextGeometry
{
    /// <summary>
    /// A stroke segment in normalized Altium glyph space, where text height is 1.0
    /// and +Y points upward from the baseline.
    /// </summary>
    public readonly record struct Segment(float X1, float Y1, float X2, float Y2);

    /// <summary>
    /// Built-in Altium stroke font style.
    /// </summary>
    public enum Style
    {
        Default = 1,
        SansSerif = 2,
        Serif = 3,
    }

    /// <summary>
    /// Lays out text into normalized stroke segments and returns the widest line advance.
    /// </summary>
    public static IReadOnlyList<Segment> Layout(string text, Style style, out float advanceWidth)
    {
        return AltiumStrokeFont.Layout(text, ToInternalStyle(style), out advanceWidth);
    }

    /// <summary>Positions glyphs relative to the PCB text origin, in units of its specified height.</summary>
    public static IReadOnlyList<Segment> Layout(PcbText text, string content)
    {
        if (text.Height <= Coord.Zero || string.IsNullOrEmpty(content)) return [];

        var style = AltiumStrokeFont.FromStrokeFont(text.StrokeFont);
        var frame = PcbTextFrame.From(text);
        var framed = frame.Active;
        var legacy = (int)text.Justification;
        if (!framed && legacy == 0)
            return AltiumStrokeFont.Layout(content, style, out _);

        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var height = text.Height.ToMils();
        var width = framed ? frame.WidthMils / height : 0;
        var boxHeight = framed ? frame.HeightMils / height : 0;
        var pen = text.StrokeWidth.ToMils() / height;
        var margin = framed ? text.InvertedRectTextOffset.ToMils() / height : 0;
        var inset = framed ? pen + margin : 0;
        var alignment = (int)text.InvertedRectJustification - 1;
        bool useFrameAlignment = framed && alignment is >= 0 and < 9;
        var horizontal = useFrameAlignment ? alignment / 3 : legacy % 3;
        var vertical = useFrameAlignment ? 2 - alignment % 3 : legacy / 3;

        // A text frame aligns a stack of measured lines. Altium uses E for empty
        // rows and leaves 20% of its measured height between consecutive rows.
        var reference = framed
            ? VerticalExtents(AltiumStrokeFont.Layout("E", style, out _), pen)
            : (Ascent: 1d, Descent: 0d);
        var gap = framed
            ? 0.2 * (reference.Ascent + reference.Descent)
            : AltiumStrokeFont.MultilineSpacingFactor - 1d;
        var rows = new (List<Segment> Segments, float Dx, double BaselineFromTop)[lines.Length];
        double blockHeight = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var segments = AltiumStrokeFont.Layout(line, style, out var advance);
            var extents = framed && segments.Count > 0 ? VerticalExtents(segments, pen) : reference;
            // Frame alignment uses the drawn width. The advance includes space for the next glyph.
            double left = 0, right = advance;
            if (framed && segments.Count > 0)
            {
                left = char.IsWhiteSpace(line[0]) ? 0 : segments.Min(s => Math.Min(s.X1, s.X2));
                right = char.IsWhiteSpace(line[^1]) ? advance : segments.Max(s => Math.Max(s.X1, s.X2));
            }
            var dx = (float)(horizontal switch
            {
                1 => (width - right - left) / 2,
                2 => width - inset - right,
                _ => inset - left,
            });
            if (i > 0) blockHeight += gap;
            rows[i] = (segments, dx, blockHeight + extents.Ascent);
            blockHeight += extents.Ascent + extents.Descent;
        }

        var freeHeight = boxHeight - blockHeight - 2 * margin;
        if (framed) freeHeight = Math.Max(0, freeHeight);
        var top = blockHeight + margin + (vertical switch
        {
            1 => freeHeight / 2,
            2 => freeHeight,
            _ => 0,
        });
        var result = new List<Segment>();
        foreach (var (segments, dx, baselineFromTop) in rows)
        {
            var dy = (float)(top - baselineFromTop);
            foreach (var s in segments)
                result.Add(new Segment(s.X1 + dx, s.Y1 + dy, s.X2 + dx, s.Y2 + dy));
        }
        return result;
    }

    private static (double Ascent, double Descent) VerticalExtents(List<Segment> segments, double pen)
    {
        // Altium's layout bounds include a full stroke width beyond the
        // centerlines. The radius used to draw the strokes is still half that.
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var s in segments)
        {
            min = Math.Min(min, Math.Min(s.Y1, s.Y2));
            max = Math.Max(max, Math.Max(s.Y1, s.Y2));
        }
        return (Math.Max(0, max + pen), Math.Max(0, pen - min));
    }

    internal static void Draw(IRenderContext context, PcbText text, CoordTransform transform, uint color)
    {
        var height = transform.ScaleValue(text.Height);
        var pen = transform.ScaleValue(text.StrokeWidth);
        foreach (var s in Layout(text, text.Text))
            context.DrawLine(s.X1 * height, -s.Y1 * height, s.X2 * height, -s.Y2 * height, color, pen);
    }

    /// <summary>
    /// Measures the widest line advance in normalized glyph units.
    /// </summary>
    public static float MeasureWidth(string text, Style style) =>
        AltiumStrokeFont.MeasureWidth(text, ToInternalStyle(style));

    private static AltiumStrokeFont.Style ToInternalStyle(Style style) => style switch
    {
        Style.SansSerif => AltiumStrokeFont.Style.SansSerif,
        Style.Serif => AltiumStrokeFont.Style.Serif,
        _ => AltiumStrokeFont.Style.Default,
    };
}
