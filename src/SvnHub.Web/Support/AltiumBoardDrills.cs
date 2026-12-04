using System.Text;
using System.Text.Json.Serialization;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Altium.Rendering.Svg;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using SkiaSharp;

namespace SvnHub.Web.Support;

internal sealed class AltiumBoardDrills
{
    // The scene uses PadHoleType values 0–2 for pad drills and 3 for a round via.
    private const int ViaBoreKind = 3;
    private readonly CoordPoint _origin;
    private readonly StringBuilder _through = new(), _top = new(), _bottom = new();
    public List<Bore> Holes { get; } = [];

    // A cap is absent for an open end, true for a complete membrane, or a set of boundary
    // rings for partial coverage. Only externally visible bores need geometry in the mesh.
    internal sealed record Bore(double[] Position, double Diameter, int Kind, double Length, double Rotation, bool Plated,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? TopCap,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? BottomCap,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FloorZ,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CeilingZ);

    public PcbDrillArtwork Artwork(PcbViewSide side) =>
        new(_origin, _through.ToString(), (side == PcbViewSide.Top ? _top : _bottom).ToString());

    public AltiumBoardDrills(PcbDocument board, bool mesh, CancellationToken cancellationToken)
    {
        _origin = board.GetBoardBounds().Center;
        var colors = new AltiumBoardColors(board);
        Mask Side(PcbViewSide side)
        {
            var transform = new CoordTransform
            {
                CenterX = _origin.X.ToRaw(), CenterY = _origin.Y.ToRaw(), Scale = 1 / Coord.UnitsPerMm
            };
            var renderer = new PcbRealisticRenderer(transform, colors.ForSide(side));
            return new Mask(renderer.GetMaskOpenings(board));
        }
        var topMask = Side(PcbViewSide.Top);
        var bottomMask = Side(PcbViewSide.Bottom);
        var translucentTop = mesh && colors.SolderMaskOpacity(PcbViewSide.Top) < 1;
        var translucentBottom = mesh && colors.SolderMaskOpacity(PcbViewSide.Bottom) < 1;
        var stack = mesh ? board.GetStackup() : null;
        var drills = board.Pads.OfType<PcbPad>().Where(p => p.HoleSize > Coord.Zero)
            .Select(p => (Drill: new Drill(p.Location, p.HoleSize, p.HoleType, Coord.FromRaw(p.HoleSlotLength),
                p.Rotation + p.HoleRotation, 1, 32, p.IsPlated), IsVia: false))
            .Concat(board.Vias.OfType<PcbVia>().Where(v => v.HoleSize > Coord.Zero)
                .Select(v => (Drill: new Drill(v.Location, v.HoleSize, PadHoleType.Round, Coord.Zero, 0,
                    Math.Min(v.StartLayer, v.EndLayer), Math.Max(v.StartLayer, v.EndLayer), v.IsPlated), IsVia: true)));
        // Query openings in sweep order; each mask keeps only contours in the current X interval.
        foreach (var (drill, isVia) in drills.Where(d => d.Drill.Top || d.Drill.Bottom)
                     .DistinctBy(d => d.Drill).OrderBy(d => d.Drill.Left))
        {
            cancellationToken.ThrowIfCancellationRequested();
            double x = drill.Center.X.ToMm() - _origin.X.ToMm(), y = drill.Center.Y.ToMm() - _origin.Y.ToMm();
            using var bore = drill.Path(x, -y);
            float left = (float)(drill.Left - _origin.X.ToMm());
            using var top = drill.Top ? topMask.Expose(bore, left) : new SKPath();
            using var bottom = drill.Bottom ? bottomMask.Expose(bore, left) : new SKPath();
            var visibleThroughMask = drill.Top && translucentTop || drill.Bottom && translucentBottom;
            if (top.IsEmpty && bottom.IsEmpty && !visibleThroughMask) continue;
            bool blind = !drill.Top || !drill.Bottom;
            var landing = blind ? stack?.ForLayer(drill.Top ? drill.EndLayer : drill.StartLayer) : null;
            double? stop = landing is { IsCopper: true, ThicknessMm: > 0 }
                ? (drill.Top ? landing.Z1Mm : landing.Z0Mm) : null;
            if (mesh && (!blind || (stop > 0 && stop < stack?.TotalThicknessMm)))
            {
                Holes.Add(new Bore([x, y], drill.Diameter.ToMm(), isVia ? ViaBoreKind : (int)drill.Kind, drill.Length.ToMm(),
                    drill.Rotation, drill.Plated, drill.Top ? Cap(bore, top) : null, drill.Bottom ? Cap(bore, bottom) : null,
                    drill.Top ? stop : null, drill.Bottom ? stop : null));
            }
            else if (blind)
            {
                // 2D, or a board without a known landing depth: only show the exposed recess.
                Append(_top, top, bore, drill);
                Append(_bottom, bottom, bore, drill);
            }
            else
            {
                using var through = top.Op(bottom, SKPathOp.Intersect);
                using var topRecess = top.Op(through, SKPathOp.Difference);
                using var bottomRecess = bottom.Op(through, SKPathOp.Difference);
                Append(_through, through, bore, drill);
                Append(_top, topRecess, bore, drill);
                Append(_bottom, bottomRecess, bore, drill);
            }
        }
    }

    private static void Append(StringBuilder paths, SKPath path, SKPath bore, Drill drill)
    {
        if (path.IsEmpty) return;
        if (drill.Kind == PadHoleType.Round)
        {
            using var missing = bore.Op(path, SKPathOp.Difference);
            if (missing.IsEmpty)
            {
                // Two SVG arcs describe the manufactured circle exactly. Serializing the Skia
                // conics would send dozens of quadratic segments for each ordinary hole.
                var bounds = bore.Bounds;
                double diameter = drill.Diameter.ToMm(), radius = diameter / 2;
                paths.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"M{bounds.MidX - radius:0.######} {bounds.MidY:0.######}a{radius:0.######} {radius:0.######} 0 1 0 {diameter:0.######} 0a{radius:0.######} {radius:0.######} 0 1 0 {-diameter:0.######} 0Z");
                return;
            }
        }
        paths.Append(path.ToSvgPathData());
    }

    private sealed record Drill(CoordPoint Center, Coord Diameter, PadHoleType Kind, Coord Length, double Rotation,
        int StartLayer, int EndLayer, bool Plated)
    {
        public bool Top => StartLayer == 1;
        public bool Bottom => EndLayer == 32;
        // Conservative left bound, including rotated squares and slots.
        public double Left => Center.X.ToMm() - Math.Max(Diameter.ToMm(), Length.ToMm());

        public SKPath Path(double x, double y)
        {
            var r = (float)(Diameter.ToMm() / 2);
            var half = Kind == PadHoleType.Slot ? Math.Max(r, (float)(Length.ToMm() / 2)) : r;
            var rect = new SKRect(-half, -r, half, r);
            using var builder = new SKPathBuilder();
            if (Kind == PadHoleType.Square) builder.AddRect(rect);
            else if (half > r) builder.AddRoundRect(rect, r, r);
            else builder.AddOval(rect);
            var path = builder.Detach();
            path.Transform(SKMatrix.CreateRotationDegrees((float)-Rotation));
            path.Offset((float)x, (float)y);
            return path;
        }
    }

    private static object? Cap(SKPath bore, SKPath exposed)
    {
        if (exposed.IsEmpty) return true;
        using var covered = bore.Op(exposed, SKPathOp.Difference);
        if (covered.IsEmpty) return null;
        // Preserve all line vertices and flatten only curves for Three.js triangulation.
        var rings = new List<List<double[]>>();
        using var iterator = covered.CreateRawIterator();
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
                const int steps = 16;
                for (int i = 1; i < steps; i++) Point(measure.GetPosition(measure.Length * i / steps));
                Point(p[verb == SKPathVerb.Cubic ? 3 : 2]);
            }
        }
        return rings;
    }

    private sealed class Mask
    {
        private sealed record Contour(SKPoint[] Points, SKRect Bounds);
        private readonly Contour[] _ordered;
        private readonly List<Contour> _active = [];
        private int _next;

        public Mask(List<(double[] X, double[] Y)> contours)
        {
            _ordered = contours.Where(c => c.X.Length >= 3).Select(c =>
            {
                var points = new SKPoint[c.X.Length];
                for (int i = 0; i < points.Length; i++) points[i] = new((float)c.X[i], (float)c.Y[i]);
                return new Contour(points, new SKRect((float)c.X.Min(), (float)c.Y.Min(), (float)c.X.Max(), (float)c.Y.Max()));
            }).OrderBy(c => c.Bounds.Left).ToArray();
        }

        public SKPath Expose(SKPath drill, float sweepLeft)
        {
            var bounds = drill.Bounds;
            _active.RemoveAll(c => c.Bounds.Right < sweepLeft);
            while (_next < _ordered.Length && _ordered[_next].Bounds.Left <= bounds.Right)
            {
                var contour = _ordered[_next++];
                if (contour.Bounds.Right >= sweepLeft) _active.Add(contour);
            }
            using var builder = new SKPathBuilder { FillType = SKPathFillType.Winding };
            foreach (var contour in _active)
                if (contour.Bounds.IntersectsWith(bounds)) builder.AddPoly(contour.Points, true);
            using var aperture = builder.Detach();
            return aperture.IsEmpty ? new SKPath() : drill.Op(aperture, SKPathOp.Intersect);
        }
    }
}
