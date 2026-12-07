using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;
using SkiaSharp;

namespace SvnHub.Web.Support;

internal static class AltiumBoardProfile
{
    internal sealed record NormalRun(int Ring, int Start, List<float> Normals);
    internal sealed record Profile(List<List<double[]>> Rings, List<NormalRun> Curves);
    private readonly record struct Chord(SKPoint A, SKPoint B, SKPoint Center)
    {
        // Skia can split a sampled arc chord at a milling intersection.
        public bool Contains(SKPoint p)
        {
            double dx = B.X - A.X, dy = B.Y - A.Y, x = p.X - A.X, y = p.Y - A.Y;
            var length2 = dx * dx + dy * dy;
            if (length2 == 0) return false;
            var t = Math.Clamp((x * dx + y * dy) / length2, 0, 1);
            var ex = x - t * dx;
            var ey = y - t * dy;
            // Four single-precision ULPs at the magnitude of the input coordinates.
            var size = Math.Max(1f, Math.Max(Math.Max(Math.Abs(A.X), Math.Abs(A.Y)), Math.Max(Math.Abs(B.X), Math.Abs(B.Y))));
            double tolerance = 4 * (MathF.BitIncrement(size) - size);
            return ex * ex + ey * ey <= tolerance * tolerance;
        }
    }

    // Work in board-centred millimetres in Skia's Y-down coordinates. The JSON rings are Y-up.
    public static Profile Build(PcbDocument document, CoordRect bounds,
        PcbBoardMilling milling, CancellationToken ct)
    {
        var center = bounds.Center;
        SKPoint Point(CoordPoint p) => new((float)(p.X - center.X).ToMm(), (float)(center.Y - p.Y).ToMm());
        var outline = document.GetBoardOutline();
        var chords = new List<Chord>();
        void AddArcChords(IReadOnlyList<CoordPoint> points, IEnumerable<PcbOutlineArc> arcs)
        {
            foreach (var arc in arcs)
            {
                var c = Point(arc.Center);
                for (var j = 0; j < arc.EdgeCount; j++)
                {
                    var i = (arc.FirstEdge + j) % points.Count;
                    chords.Add(new(Point(points[i]), Point(points[(i + 1) % points.Count]), c));
                }
            }
        }
        AddArcChords(outline, document.GetBoardOutlineArcs());
        Profile Finish(SKPath path)
        {
            // Query by the middle of the surviving edge. Clipping can reverse it or
            // split it, but both ends still lie on the same original chord.
            var cellSize = Math.Max(0.001, Math.Max(bounds.Width.ToMm(), bounds.Height.ToMm()) / Math.Sqrt(Math.Max(1, chords.Count)));
            int Cell(float value) => (int)Math.Floor(value / cellSize);
            var cells = new Dictionary<(int, int), List<Chord>>();
            foreach (var chord in chords)
            {
                for (int x = Cell(Math.Min(chord.A.X, chord.B.X)); x <= Cell(Math.Max(chord.A.X, chord.B.X)); x++)
                    for (int y = Cell(Math.Min(chord.A.Y, chord.B.Y)); y <= Cell(Math.Max(chord.A.Y, chord.B.Y)); y++)
                    {
                        if (!cells.TryGetValue((x, y), out var edges)) cells[(x, y)] = edges = [];
                        edges.Add(chord);
                    }
            }
            SKPoint? CenterOf(SKPoint a, SKPoint b)
            {
                if (cells.TryGetValue((Cell((a.X + b.X) / 2), Cell((a.Y + b.Y) / 2)), out var edges))
                    foreach (var chord in edges)
                        if (chord.Contains(a) && chord.Contains(b)) return chord.Center;
                return null;
            }
            var runs = new List<NormalRun>();
            return new(ReadRings(path, runs, CenterOf), runs);
        }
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
            return Finish(outlinePath);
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
            AddArcChords(region.Outline, region.GetOutlineArcs());
            tool.AddPoly(region.Outline.Select(Point).ToArray(), true);
            if (region.Holes is { } holes)
                foreach (var ring in holes)
                    if (ring.Count >= 3) tool.AddPoly(ring.Select(Point).ToArray(), true);
            Add(tool);
        }
        using var solid = new SKPath();
        if (!tools.Resolve(solid)) throw new InvalidDataException("Could not resolve the milled board outline.");
        return Finish(solid);
    }

    internal static List<List<double[]>> ReadRings(SKPath path)
        => ReadRings(path, null, null);

    private static List<List<double[]>> ReadRings(SKPath path, List<NormalRun>? runs, Func<SKPoint, SKPoint, SKPoint?>? centerOf)
    {
        // Preserve all line vertices and flatten only curves for Three.js triangulation.
        var rings = new List<List<double[]>>();
        using var iterator = path.CreateRawIterator();
        var p = new SKPoint[4];
        void Point(SKPoint v) => rings[^1].Add([v.X, -v.Y]);
        var first = default(SKPoint);
        var last = default(SKPoint);
        void AddLineNormals(SKPoint a, SKPoint b)
        {
            if (runs is null || a == b || centerOf?.Invoke(a, b) is not { } center) return;
            var na = SKPoint.Normalize(a - center);
            var nb = SKPoint.Normalize(b - center);
            var ring = rings.Count - 1;
            var start = rings[^1].Count - 1;
            var prev = runs.Count == 0 ? null : runs[^1];
            if (prev?.Ring == ring &&
                prev.Start + prev.Normals.Count / 2 - 1 == start &&
                prev.Normals[^2] == na.X && prev.Normals[^1] == -na.Y)
            {
                prev.Normals.Add(nb.X);
                prev.Normals.Add(-nb.Y);
            }
            else runs.Add(new(ring, start, [na.X, -na.Y, nb.X, -nb.Y]));
        }
        for (var verb = iterator.Next(p); verb != SKPathVerb.Done; verb = iterator.Next(p))
        {
            if (verb == SKPathVerb.Move) { rings.Add([]); Point(p[0]); first = last = p[0]; }
            else if (verb == SKPathVerb.Line) { AddLineNormals(p[0], p[1]); Point(p[1]); last = p[1]; }
            else if (verb == SKPathVerb.Close) AddLineNormals(last, first);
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
                if (runs is not null)
                {
                    var normals = new List<float>(2 * (steps + 1));
                    for (int i = 0; i <= steps; i++)
                    {
                        var tangent = measure.GetTangent(measure.Length * i / steps);
                        normals.Add(tangent.Y);
                        normals.Add(tangent.X);
                    }
                    runs.Add(new(rings.Count - 1, rings[^1].Count - 1, normals));
                }
                for (int i = 1; i < steps; i++) Point(measure.GetPosition(measure.Length * i / steps));
                last = p[verb == SKPathVerb.Cubic ? 3 : 2];
                Point(last);
            }
        }
        return rings;
    }
}
