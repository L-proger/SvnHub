using System.Globalization;
using System.Text;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Primitives;
using SkiaSharp;

namespace SvnHub.Web.Support;

internal static class AltiumPcbTextGeometryRenderer
{
    public static RenderedTextGeometry? Render(PcbText text, string content, AltiumPcbTrueTypeLayout trueType)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        if (text.TextKind == PcbTextKind.BarCode)
        {
            return RenderBarcode(text);
        }

        if (text.IsTrueType || text.TextKind == PcbTextKind.TrueType || text.UseTTFonts)
        {
            return RenderTrueType(text, content, trueType);
        }

        return RenderStroke(text, content);
    }

    private static RenderedTextGeometry? RenderBarcode(PcbText text)
    {
        var layout = AltiumBarcodeTextGeometry.TryBuild(text);
        if (layout is null || layout.Foreground.Count == 0)
        {
            return null;
        }

        var path = new StringBuilder(layout.Foreground.Count * 80);
        foreach (var quad in layout.Foreground)
        {
            AppendPolygon(path, quad.Select(ToIbomTuple));
        }

        return path.Length == 0
            ? null
            : new RenderedTextGeometry(path.ToString(), null);
    }

    private static RenderedTextGeometry? RenderStroke(PcbText text, string content)
    {
        var height = text.Height.ToMils();
        var strokeWidth = text.StrokeWidth.ToMils();
        var segments = AltiumStrokeTextGeometry.Layout(text, content);
        if (segments.Count == 0)
        {
            return null;
        }

        var frame = PcbTextFrame.From(text);
        var origin = ToIbomTuple(text.Location);
        var angle = -text.Rotation * Math.PI / 180.0;
        var mirrored = text.IsMirrored || text.MirrorFlag;
        var path = new StringBuilder(segments.Count * 44);

        if (frame.Inverted)
        {
            AppendTransformedRectangle(path, origin, angle, mirrored, 0, 0, frame.WidthMils, frame.HeightMils);
        }

        foreach (var segment in segments)
        {
            var x1 = segment.X1 * height;
            var y1 = -segment.Y1 * height;
            var x2 = segment.X2 * height;
            var y2 = -segment.Y2 * height;

            if (frame.Inverted)
            {
                AppendTransformedSegmentOutline(path, origin, angle, mirrored, x1, y1, x2, y2, strokeWidth);
                continue;
            }

            var start = Transform(origin, angle, mirrored, x1, y1);
            var end = Transform(origin, angle, mirrored, x2, y2);

            path.Append(CultureInfo.InvariantCulture, $"M {start.X:0.######} {start.Y:0.######} ");
            path.Append(CultureInfo.InvariantCulture, $"L {end.X:0.######} {end.Y:0.######} ");
        }

        return path.Length == 0
            ? null
            : new RenderedTextGeometry(path.ToString(), frame.Inverted ? null : Round(strokeWidth));
    }

    private static RenderedTextGeometry? RenderTrueType(PcbText text, string content, AltiumPcbTrueTypeLayout trueType)
    {
        var glyphs = trueType.Layout(text, content);
        var frame = PcbTextFrame.From(text);
        var origin = ToIbomTuple(text.Location);
        var angle = -text.Rotation * Math.PI / 180.0;
        var mirrored = text.IsMirrored || text.MirrorFlag;
        var mirror = mirrored ? -1 : 1;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        using var builder = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        foreach (var glyph in glyphs)
        {
            var point = Transform(origin, angle, mirrored, glyph.X, glyph.Y);
            var matrix = new SKMatrix((float)(mirror * cos * glyph.Scale), (float)(-sin * glyph.Scale), (float)point.X,
                (float)(mirror * sin * glyph.Scale), (float)(cos * glyph.Scale), (float)point.Y, 0, 0, 1);
            using var path = SKPath.ParseSvgPathData(glyph.PathData);
            builder.AddPath(path, matrix);
        }
        using var outlines = builder.Detach();
        var data = outlines.IsEmpty ? "" : outlines.ToSvgPathData();
        if (frame.Inverted)
            data = CreateTransformedRectanglePath(origin, angle, mirrored, 0, 0, frame.WidthMils, frame.HeightMils) + data;
        return data.Length == 0 ? null : new RenderedTextGeometry(data, null);
    }

    private static (double X, double Y) Transform(
        (double X, double Y) origin,
        double angle,
        bool mirrored,
        double x,
        double y)
    {
        if (mirrored)
        {
            x = -x;
        }

        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        return (
            Round(origin.X + x * cos - y * sin),
            Round(origin.Y + x * sin + y * cos));
    }

    private static void AppendPolygon(StringBuilder path, IEnumerable<(double X, double Y)> points)
    {
        var array = points.ToArray();
        if (array.Length < 3)
        {
            return;
        }

        path.Append(CultureInfo.InvariantCulture, $"M {array[0].X:0.######} {array[0].Y:0.######} ");
        for (var i = 1; i < array.Length; i++)
        {
            path.Append(CultureInfo.InvariantCulture, $"L {array[i].X:0.######} {array[i].Y:0.######} ");
        }

        path.Append("Z ");
    }

    private static void AppendTransformedRectangle(
        StringBuilder path,
        (double X, double Y) origin,
        double angle,
        bool mirrored,
        double x,
        double y,
        double width,
        double height)
    {
        path.Append(CreateTransformedRectanglePath(origin, angle, mirrored, x, y, width, height));
    }

    private static string CreateTransformedRectanglePath(
        (double X, double Y) origin,
        double angle,
        bool mirrored,
        double x,
        double y,
        double width,
        double height)
    {
        var path = new StringBuilder(96);
        AppendPolygon(path, new[]
        {
            Transform(origin, angle, mirrored, x, y),
            Transform(origin, angle, mirrored, x + width, y),
            Transform(origin, angle, mirrored, x + width, y - height),
            Transform(origin, angle, mirrored, x, y - height),
        });
        return path.ToString();
    }

    private static void AppendTransformedSegmentOutline(
        StringBuilder path,
        (double X, double Y) origin,
        double angle,
        bool mirrored,
        double x1,
        double y1,
        double x2,
        double y2,
        double width)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length <= 0.000001)
        {
            var r = width / 2.0;
            AppendPolygon(path, new[]
            {
                Transform(origin, angle, mirrored, x1 - r, y1 - r),
                Transform(origin, angle, mirrored, x1 + r, y1 - r),
                Transform(origin, angle, mirrored, x1 + r, y1 + r),
                Transform(origin, angle, mirrored, x1 - r, y1 + r),
            });
            return;
        }

        var nx = -dy / length * width / 2.0;
        var ny = dx / length * width / 2.0;
        AppendPolygon(path, new[]
        {
            Transform(origin, angle, mirrored, x1 + nx, y1 + ny),
            Transform(origin, angle, mirrored, x2 + nx, y2 + ny),
            Transform(origin, angle, mirrored, x2 - nx, y2 - ny),
            Transform(origin, angle, mirrored, x1 - nx, y1 - ny),
        });
    }

    private static (double X, double Y) ToIbomTuple(CoordPoint point) =>
        (Round(point.X.ToMils()), Round(-point.Y.ToMils()));

    private static double Round(double value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);
}

internal sealed record RenderedTextGeometry(string SvgPath, double? Thickness);
