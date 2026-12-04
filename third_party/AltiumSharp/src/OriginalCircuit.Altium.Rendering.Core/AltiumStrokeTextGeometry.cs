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
        var inset = framed ? (text.StrokeWidth + text.InvertedRectTextOffset).ToMils() / height : 0;
        var alignment = (int)text.InvertedRectJustification - 1;
        bool useFrameAlignment = framed && alignment is >= 0 and < 9;
        var horizontal = useFrameAlignment ? alignment / 3 : legacy % 3;
        var vertical = useFrameAlignment ? 2 - alignment % 3 : legacy / 3;

        // An auto-sized frame encloses the cap height and the saved baseline span,
        // with one pen width of clearance at each edge. Editable boxes can be any size.
        double pitch = AltiumStrokeFont.MultilineSpacingFactor;
        var baselineSpan = boxHeight - 2 * inset - 1;
        if (framed && !text.CanEditMultilineRectSize && lines.Length > 1 && baselineSpan > 0)
            pitch = baselineSpan / (lines.Length - 1);
        var blockHeight = 1 + pitch * (lines.Length - 1);
        var bottom = vertical switch
        {
            1 => (boxHeight - blockHeight) / 2,
            2 => boxHeight - inset - blockHeight,
            _ => inset,
        };

        var result = new List<Segment>();
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var segments = AltiumStrokeFont.Layout(line, style, out var advance);
            if (segments.Count == 0) continue;
            // Frame alignment uses the drawn width. The advance includes space for the next glyph.
            double left = 0, right = advance;
            if (framed)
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
            var dy = (float)(bottom + (lines.Length - 1 - i) * pitch);
            foreach (var s in segments)
                result.Add(new Segment(s.X1 + dx, s.Y1 + dy, s.X2 + dx, s.Y2 + dy));
        }
        return result;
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
