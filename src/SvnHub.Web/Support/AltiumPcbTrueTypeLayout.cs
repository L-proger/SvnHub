using System.Text;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Altium.Rendering.Svg;
using OriginalCircuit.Altium.Serialization.Readers;
using SkiaSharp;

namespace SvnHub.Web.Support;

internal sealed record PcbGlyphOutline(string Path, SKRect Bounds, double Bearing, double Advance)
{
    public static PcbGlyphOutline FromPath(SKPath path, double bearing, double advance) =>
        new(path.IsEmpty ? "" : path.ToSvgPathData(), path.TightBounds, bearing, advance);
}

/// <summary>Per-board TrueType sources and layout. All consumers receive the same local, Y-down geometry.</summary>
internal sealed class AltiumPcbTrueTypeLayout(PcbDocument board) : IDisposable
{
    private readonly AltiumSavedLetters _saved = new(board);
    private readonly PcbEmbeddedFonts _embedded = new(board);
    private readonly Dictionary<(string, bool, bool), Face> _faces = [];

    public IReadOnlyList<PositionedPcbGlyph> Layout(PcbText text, string content)
    {
        var height = text.Height.ToMils();
        if (height <= 0 || content.Length == 0) return [];
        string[] lines = content.ReplaceLineEndings("\n").Split('\n');
        var frame = PcbTextFrame.From(text);
        var alignment = (int)text.InvertedRectJustification - 1;
        var useFrame = frame.Active && alignment is >= 0 and < 9;
        var horizontal = useFrame ? alignment / 3 : (int)text.Justification % 3;
        var vertical = useFrame ? 2 - alignment % 3 : (int)text.Justification / 3;
        var inset = frame.Active ? text.InvertedRectTextOffset.ToMils() : 0;
        double width = frame.Active ? frame.WidthMils : 0, boxHeight = frame.Active ? frame.HeightMils : 0;
        Face? face = lines.Length > 1 ? GetFace(text) : null;
        double pitch = (face?.LineSpacing ?? 0) * height;

        var result = new List<PositionedPcbGlyph>();
        double top = double.PositiveInfinity, bottom = double.NegativeInfinity;
        for (int line = 0; line < lines.Length; line++)
        {
            int start = result.Count;
            double left = double.PositiveInfinity, right = double.NegativeInfinity, pen = 0;
            bool first = true;
            foreach (var rune in lines[line].EnumerateRunes())
            {
                double scale = 1;
                var glyph = _saved.Get(text.SourceRecordIndex, rune.Value);
                if (glyph is null)
                {
                    face ??= GetFace(text);
                    glyph = face.GetGlyph(rune.Value);
                    scale = height / face.UnitsPerEm;
                }
                // PlotText removes the first glyph's signed bearing once, then steps by advances.
                if (first) pen = -glyph.Bearing * scale;
                first = false;
                if (glyph.Path.Length > 0)
                {
                    double baseline = line * pitch;
                    result.Add(new(glyph.Path, pen, baseline, scale));
                    left = Math.Min(left, pen + glyph.Bounds.Left * scale);
                    right = Math.Max(right, pen + glyph.Bounds.Right * scale);
                    top = Math.Min(top, baseline + glyph.Bounds.Top * scale);
                    bottom = Math.Max(bottom, baseline + glyph.Bounds.Bottom * scale);
                }
                pen += glyph.Advance * scale;
            }
            if (start == result.Count) continue;
            double dx = Align(width, right - left, horizontal, inset);
            for (int i = start; i < result.Count; i++) result[i] = result[i] with { X = result[i].X + dx };
        }
        if (result.Count == 0) return result;
        // The bottom-line baseline is anchored using ink height. Its local descender/overshoot survives.
        double dy = -Align(boxHeight, bottom - top, vertical, inset) - (lines.Length - 1) * pitch;
        for (int i = 0; i < result.Count; i++) result[i] = result[i] with { Y = result[i].Y + dy };
        return result;
    }

    private static double Align(double box, double ink, int alignment, double inset) => alignment switch
    {
        1 => (box - ink) / 2,
        2 => box - ink - inset,
        _ => inset,
    };

    private Face GetFace(PcbText text)
    {
        var family = string.IsNullOrWhiteSpace(text.FontName) ? "Arial" : text.FontName;
        var key = (family.ToUpperInvariant(), text.FontBold, text.FontItalic);
        if (_faces.TryGetValue(key, out var existing)) return existing;
        var bytes = _embedded.Read(family, text.FontBold, text.FontItalic);
        using var data = bytes is null ? null : SKData.CreateCopy(bytes);
        var style = (text.FontBold, text.FontItalic) switch
        {
            (true, true) => SKFontStyle.BoldItalic,
            (true, false) => SKFontStyle.Bold,
            (false, true) => SKFontStyle.Italic,
            _ => SKFontStyle.Normal,
        };
        var typeface = (data is null ? null : SKTypeface.FromData(data)) ?? SKTypeface.FromFamilyName(family, style);
        if (typeface is not { UnitsPerEm: > 0 })
        {
            typeface?.Dispose();
            typeface = SKTypeface.FromFamilyName(null, style) ?? SKTypeface.Default;
        }
        return _faces[key] = new Face(typeface);
    }

    public void Dispose()
    {
        foreach (var face in _faces.Values) face.Dispose();
    }

    private sealed class Face(SKTypeface typeface) : IDisposable
    {
        private readonly SKFont _font = new(typeface, typeface.UnitsPerEm)
            { Hinting = SKFontHinting.None, LinearMetrics = true, Subpixel = true };
        private readonly Dictionary<ushort, PcbGlyphOutline> _glyphs = [];
        public int UnitsPerEm => typeface.UnitsPerEm;
        public double LineSpacing => _font.Spacing / UnitsPerEm;

        public PcbGlyphOutline GetGlyph(int codepoint)
        {
            var id = _font.GetGlyph(codepoint);
            if (_glyphs.TryGetValue(id, out var glyph)) return glyph;
            Span<float> widths = stackalloc float[1];
            _font.GetGlyphWidths([id], widths, Span<SKRect>.Empty);
            using var original = _font.GetGlyphPath(id);
            if (original is null || original.IsEmpty)
                return _glyphs[id] = new("", SKRect.Empty, 0, widths[0]);

            // Altium plots each native TT QSPLINE as PolyBezierTo(start, control, end).
            // GDI treats those three points as cubic controls/end, with current position at start.
            using var builder = new SKPathBuilder();
            using var it = original.CreateRawIterator();
            var points = new SKPoint[4];
            for (var verb = it.Next(points); verb != SKPathVerb.Done; verb = it.Next(points))
            {
                switch (verb)
                {
                    case SKPathVerb.Move: builder.MoveTo(points[0]); break;
                    case SKPathVerb.Line: builder.LineTo(points[1]); break;
                    case SKPathVerb.Quad: builder.CubicTo(points[0], points[1], points[2]); break;
                    case SKPathVerb.Cubic: builder.CubicTo(points[1], points[2], points[3]); break;
                    case SKPathVerb.Conic: builder.ConicTo(points[1], points[2], it.ConicWeight()); break;
                    case SKPathVerb.Close: builder.Close(); break;
                }
            }
            using var path = builder.Detach();
            return _glyphs[id] = PcbGlyphOutline.FromPath(path, original.Bounds.Left, widths[0]);
        }

        public void Dispose()
        {
            _font.Dispose();
            typeface.Dispose();
        }
    }
}
