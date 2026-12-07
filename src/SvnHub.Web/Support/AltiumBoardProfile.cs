using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;
using SkiaSharp;

namespace SvnHub.Web.Support;

internal static class AltiumBoardProfile
{
    // Work in board-centred millimetres in Skia's Y-down coordinates. The JSON rings are Y-up.
    public static IReadOnlyList<List<double[]>> Build(IReadOnlyList<CoordPoint> outline, CoordRect bounds,
        PcbBoardMilling milling, CancellationToken ct)
    {
        var center = bounds.Center;
        SKPoint Point(CoordPoint p) => new((float)(p.X - center.X).ToMm(), (float)(center.Y - p.Y).ToMm());
        using var board = new SKPathBuilder();
        if (outline.Count >= 3) board.AddPoly(outline.Select(Point).ToArray(), true);
        else
        {
            var w = (float)(bounds.Width.ToMm() / 2);
            var h = (float)(bounds.Height.ToMm() / 2);
            board.AddRect(new SKRect(-w, -h, w, h));
        }
        using var stock = board.Detach();
        if (milling.IsEmpty)
        {
            // Board6 can trace the same edge more than once. Resolve its non-zero winding
            // before handing simple boundary rings to the triangulators.
            using var outlinePath = stock.Simplify();
            return ReadRings(outlinePath);
        }

        // Subtract each tool with its own fill rule. Combining their raw contours
        // under one winding rule would fill islands inside even-odd region cuts.
        using var tools = new SKPath.OpBuilder();
        tools.Add(stock, SKPathOp.Union);
        using var stroke = new SKPaint { Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round };
        void Add(SKPathBuilder builder, Coord? width = null)
        {
            ct.ThrowIfCancellationRequested();
            using var path = builder.Detach();
            if (width is { } w)
            {
                stroke.StrokeWidth = (float)w.ToMm();
                using var tool = stroke.GetFillPath(path);
                tools.Add(tool, SKPathOp.Difference);
            }
            else tools.Add(path, SKPathOp.Difference);
        }
        foreach (var track in milling.Tracks)
        {
            using var tool = new SKPathBuilder();
            tool.MoveTo(Point(track.Start));
            tool.LineTo(Point(track.End));
            Add(tool, track.Width);
        }
        foreach (var arc in milling.Arcs)
        {
            using var tool = new SKPathBuilder();
            var c = Point(arc.Center);
            var r = (float)arc.Radius.ToMm();
            var oval = new SKRect(c.X - r, c.Y - r, c.X + r, c.Y + r);
            var sweep = arc.EndAngle - arc.StartAngle;
            if (sweep <= 0) sweep += 360;
            if (Math.Abs(sweep - 360) < 0.01) tool.AddOval(oval);
            else tool.AddArc(oval, (float)-arc.StartAngle, (float)-sweep);
            Add(tool, arc.Width);
        }
        foreach (var fill in milling.Fills)
        {
            using var tool = new SKPathBuilder();
            var p = Point(fill.Corner1);
            var q = Point(fill.Corner2);
            tool.AddRect(new SKRect(Math.Min(p.X, q.X), Math.Min(p.Y, q.Y), Math.Max(p.X, q.X), Math.Max(p.Y, q.Y)));
            using var rect = tool.Detach();
            if (fill.Rotation != 0)
                rect.Transform(SKMatrix.CreateRotationDegrees((float)-fill.Rotation, (p.X + q.X) / 2, (p.Y + q.Y) / 2));
            tools.Add(rect, SKPathOp.Difference);
            ct.ThrowIfCancellationRequested();
        }
        foreach (var region in milling.Regions)
        {
            using var tool = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
            tool.AddPoly(region.Outline.Select(Point).ToArray(), true);
            if (region.Holes is { } holes)
                foreach (var ring in holes)
                    if (ring.Count >= 3) tool.AddPoly(ring.Select(Point).ToArray(), true);
            Add(tool);
        }
        using var solid = new SKPath();
        if (!tools.Resolve(solid)) throw new InvalidDataException("Could not resolve the milled board outline.");
        return ReadRings(solid);
    }

    internal static List<List<double[]>> ReadRings(SKPath path)
    {
        // Preserve all line vertices and flatten only curves for Three.js triangulation.
        var rings = new List<List<double[]>>();
        using var iterator = path.CreateRawIterator();
        var p = new SKPoint[4];
        void Point(SKPoint v) => rings[^1].Add([v.X, -v.Y]);
        for (var verb = iterator.Next(p); verb != SKPathVerb.Done; verb = iterator.Next(p))
        {
            if (verb == SKPathVerb.Move) { rings.Add([]); Point(p[0]); }
            else if (verb == SKPathVerb.Line) Point(p[1]);
            else if (verb is SKPathVerb.Conic or SKPathVerb.Quad or SKPathVerb.Cubic)
            {
                using var segment = new SKPathBuilder();
                segment.MoveTo(p[0]);
                if (verb == SKPathVerb.Conic) segment.ConicTo(p[1], p[2], iterator.ConicWeight());
                else if (verb == SKPathVerb.Quad) segment.QuadTo(p[1], p[2]);
                else segment.CubicTo(p[1], p[2], p[3]);
                using var curve = segment.Detach();
                using var measure = new SKPathMeasure(curve, false, 16);
                // The round cutters and drill apertures yield circular arc segments of at
                // most a half turn. Bound chord error to 1 micron even for a large routed arc.
                var steps = Math.Max(16, (int)Math.Ceiling(Math.Sqrt(Math.PI * measure.Length / (8 * 0.001))));
                for (int i = 1; i < steps; i++) Point(measure.GetPosition(measure.Length * i / steps));
                Point(p[verb == SKPathVerb.Cubic ? 3 : 2]);
            }
        }
        return rings;
    }
}
