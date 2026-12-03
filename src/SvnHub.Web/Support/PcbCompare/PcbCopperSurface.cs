using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

public enum PcbSurfaceKind { Pour, CopperStroke, Pad, Drill, Cutout, Keepout, KeepoutStroke }

public sealed record PcbSurfaceShape(PcbSurfaceKind Kind, int FirstLayer, int LastLayer, string Path,
    string Name, CoordPoint Location, string? Component = null, double Width = 0, string? Size = null, int? ViaDrillRaw = null,
    double? Rotation = null);

internal sealed class PcbCopperSurface
{
    internal HashSet<PcbSurfaceShape> Shapes { get; } = [];
    internal Dictionary<PcbSurfaceShape, (string? Id, IReadOnlyList<CoordPoint>[] Contours)> Regions { get; } = [];

    internal static PcbCopperSurface Read(PcbDocument board, IReadOnlyList<PcbPlacement> parts,
        HashSet<int> layers, CancellationToken ct)
    {
        var surface = new PcbCopperSurface();
        var shapes = surface.Shapes;
        static bool Copper(int layer) => layer is >= 1 and <= 32;
        string Net(ushort index, string? fallback) => index < board.Nets.Count ? board.Nets[index].Name : fallback ?? "";
        void Add(PcbSurfaceKind kind, int layer, string path, string name, CoordPoint location, double width = 0,
            PcbRegion? region = null, double? rotation = null)
        {
            if (path.Length == 0) return;
            if (Copper(layer)) layers.Add(layer);
            var shape = new PcbSurfaceShape(kind, Copper(layer) ? layer : 1, Copper(layer) ? layer : 32, path, name, location, Width: width, Rotation: rotation);
            shapes.Add(shape);
            if (region != null) surface.Regions[shape] = (region.UniqueId, [region.Outline, ..region.Holes.Where(h => h.Count >= 3)]);
        }

        // Regions6 contains the saved poured islands and their negative contours. A polygon's
        // editable boundary can enclose unpoured space and is never used as copper here.
        foreach (var r in board.Regions.OfType<PcbRegion>())
        {
            ct.ThrowIfCancellationRequested();
            if (!r.Enabled || r.Outline.Count < 3) continue;
            bool cutout = r.IsBoardCutout == true;
            bool keepout = r.IsKeepout || r.Layer == 56 || r.BoardRegionKeepout == true;
            if (!cutout && !Copper(r.Layer) && r.Layer != 56) continue;
            var kind = cutout || r.Kind == 1 ? PcbSurfaceKind.Cutout : keepout ? PcbSurfaceKind.Keepout : PcbSurfaceKind.Pour;
            if (kind == PcbSurfaceKind.Pour && (r.Kind != 0 || r.PolygonOutline)) continue;
            Add(kind, cutout ? 0 : r.Layer, Contour(r.Outline) + string.Concat(r.Holes.Where(h => h.Count >= 3).Select(Contour)),
                kind == PcbSurfaceKind.Pour ? Net(r.NetIndex, r.Net) : "", r.Outline.MinBy(p => (p.X.ToRaw(), p.Y.ToRaw())), region: r);
        }
        foreach (var f in board.Fills.OfType<PcbFill>())
        {
            ct.ThrowIfCancellationRequested();
            if (!f.Enabled || (!Copper(f.Layer) && f.Layer != 56) || f.PolygonOutline) continue;
            double x = f.Corner1.X.ToMm(), y = f.Corner1.Y.ToMm(), x2 = f.Corner2.X.ToMm(), y2 = f.Corner2.Y.ToMm();
            var path = PadOutline((x + x2) / 2, (y + y2) / 2, Math.Abs(x2 - x), Math.Abs(y2 - y), f.Rotation, PadShape.Rectangular, 0);
            Add(f.IsKeepout || f.Layer == 56 ? PcbSurfaceKind.Keepout : PcbSurfaceKind.Pour, f.Layer, path, Net(f.NetIndex, f.Net), f.Corner1, rotation: f.Rotation);
        }
        foreach (var t in board.Tracks.OfType<PcbTrack>())
        {
            ct.ThrowIfCancellationRequested();
            var keepout = t.IsKeepout || t.Layer == 56;
            if (!t.Enabled || (!Copper(t.Layer) && t.Layer != 56) || t.PolygonOutline ||
                (!keepout && t.PolygonIndex == ushort.MaxValue && t.ComponentIndex < 0)) continue;
            Add(keepout ? PcbSurfaceKind.KeepoutStroke : PcbSurfaceKind.CopperStroke, t.Layer,
                $"M{Point(t.Start)}L{Point(t.End)}", Net(t.NetIndex, t.Net), t.Start, t.Width.ToMm());
        }
        foreach (var a in board.Arcs.OfType<PcbArc>())
        {
            ct.ThrowIfCancellationRequested();
            var keepout = a.IsKeepout || a.Layer == 56;
            if (!a.Enabled || (!Copper(a.Layer) && a.Layer != 56) || a.PolygonOutline ||
                (!keepout && a.PolygonIndex == ushort.MaxValue && a.ComponentIndex < 0)) continue;
            Add(keepout ? PcbSurfaceKind.KeepoutStroke : PcbSurfaceKind.CopperStroke, a.Layer,
                Arc(a), Net(a.NetIndex, a.Net), a.Center, a.Width.ToMm());
        }
        // Collect the complete set before expanding multilayer pads, including free SMD pads.
        foreach (var pad in board.Pads.OfType<PcbPad>())
            if (Copper(pad.Layer)) layers.Add(pad.Layer);
        if (board.Pads.OfType<PcbPad>().Any(p => p.Layer == 74)) layers.UnionWith([1, 32]);
        foreach (var p in board.Pads.OfType<PcbPad>())
        {
            ct.ThrowIfCancellationRequested();
            if (!p.Enabled || (!Copper(p.Layer) && p.Layer is not (74 or 56))) continue;
            string? part = (uint)p.ComponentIndex < parts.Count ? parts[p.ComponentIndex].Designator : null;
            var name = string.IsNullOrEmpty(part) ? p.Designator ?? "Pad" : $"{part}.{p.Designator}";
            // Component pin assignments are compared by the routing layer. A net rename
            // does not alter a pin's copper or its drill. Free pads have no routing entry.
            var copperName = name;
            if (string.IsNullOrEmpty(part) || string.IsNullOrWhiteSpace(p.Designator))
            {
                var net = Net(p.NetIndex, p.Net);
                if (net.Length > 0) copperName += " · " + net;
            }
            foreach (var layer in layers)
            {
                if (p.Layer is not (74 or 56) && p.Layer != layer) continue;
                var path = Pad(p, layer, out var padSize);
                var kind = p.IsKeepout || p.Layer == 56 ? PcbSurfaceKind.Keepout : PcbSurfaceKind.Pad;
                if (path.Length > 0) shapes.Add(new(kind, layer, layer, path, copperName, p.Location, part, Size: padSize, Rotation: p.Rotation));
            }
            if (p.HoleSize <= Coord.Zero || p.IsKeepout || p.Layer == 56) continue;
            var size = p.HoleSize.ToMm();
            var length = p.HoleType == PadHoleType.Slot ? Math.Max(size, Coord.FromRaw(p.HoleSlotLength).ToMm()) : size;
            var drillAngle = p.HoleType is PadHoleType.Slot or PadHoleType.Square ? p.Rotation + p.HoleRotation : 0;
            var drill = PadOutline(p.Location.X.ToMm(), p.Location.Y.ToMm(), length, size, drillAngle,
                p.HoleType == PadHoleType.Square ? PadShape.Rectangular : PadShape.Round, 0);
            var drillSize = p.HoleType switch
            {
                PadHoleType.Slot => FormattableString.Invariant($"slot {length:0.####} × {size:0.####}"),
                PadHoleType.Square => FormattableString.Invariant($"square {size:0.####}"),
                _ => FormattableString.Invariant($"Ø {size:0.####}")
            };
            shapes.Add(new(PcbSurfaceKind.Drill, 1, 32, drill, name, p.Location, part, Size: drillSize, Rotation: drillAngle));
        }
        foreach (var v in board.Vias.OfType<PcbVia>())
        {
            ct.ThrowIfCancellationRequested();
            if (v.IsKeepout || v.HoleSize <= Coord.Zero || !Copper(v.StartLayer) || !Copper(v.EndLayer)) continue;
            var path = PadOutline(v.Location.X.ToMm(), v.Location.Y.ToMm(), v.HoleSize.ToMm(), v.HoleSize.ToMm(), 0, PadShape.Round, 0);
            shapes.Add(new(PcbSurfaceKind.Drill, Math.Min(v.StartLayer, v.EndLayer), Math.Max(v.StartLayer, v.EndLayer), path, "Via", v.Location,
                Size: FormattableString.Invariant($"Ø {v.HoleSize.ToMm():0.####}"), ViaDrillRaw: v.HoleSize.ToRaw()));
        }
        return surface;
    }

    internal static string Pad(PcbPad p, int layer) => Pad(p, layer, out _);

    private static string Pad(PcbPad p, int layer, out string dimensions)
    {
        int index = layer - 1;
        var stackLayer = p.Mode == 0 ? 1 : layer;
        var (size, shape) = stackLayer switch { 1 => (p.SizeTop, p.ShapeTop), 32 => (p.SizeBottom, p.ShapeBottom), _ => (p.SizeMiddle, p.ShapeMiddle) };
        if (p.Mode == 2 && layer >= 2 && layer - 2 < p.LayerXSizes.Length)
        {
            int i = layer - 2;
            if (p.LayerXSizes[i] > 0 && p.LayerYSizes[i] > 0)
                size = new(Coord.FromRaw(p.LayerXSizes[i]), Coord.FromRaw(p.LayerYSizes[i]));
            if (p.InternalLayerShapes[i] != 0) shape = (PadShape)p.InternalLayerShapes[i];
        }
        dimensions = FormattableString.Invariant($"{size.X.ToMm():0.####} × {size.Y.ToMm():0.####}");
        int percent = p.CornerRadiusPercentage;
        if (p.HasRoundedRectByte != 0 && p.PerLayerShapes[stackLayer - 1] != 0)
        {
            shape = (PadShape)p.PerLayerShapes[stackLayer - 1];
            percent = p.PerLayerCornerRadii[stackLayer - 1];
        }
        var (sin, cos) = Math.SinCos(p.Rotation * Math.PI / 180);
        var dx = Coord.FromRaw(p.OffsetXFromHoleCenter[index]).ToMm();
        var dy = Coord.FromRaw(p.OffsetYFromHoleCenter[index]).ToMm();
        return PadOutline(p.Location.X.ToMm() + dx * cos - dy * sin, p.Location.Y.ToMm() + dx * sin + dy * cos,
            size.X.ToMm(), size.Y.ToMm(), p.Rotation, shape, percent);
    }

    private static string PadOutline(double x, double y, double width, double height, double angle, PadShape shape, int percent)
    {
        if (width <= 0 || height <= 0 || !double.IsFinite(angle)) return "";
        double w = width / 2, h = height / 2;
        var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
        string P(double u, double v) => Point(x + u * cos - v * sin, y + u * sin + v * cos);
        if (shape == PadShape.Octagonal)
        {
            double a = w / 3, b = h / 3;
            return $"M{P(-w + a, -h)}L{P(w - a, -h)}L{P(w, -h + b)}L{P(w, h - b)}" +
                $"L{P(w - a, h)}L{P(-w + a, h)}L{P(-w, h - b)}L{P(-w, -h + b)}Z";
        }
        var r = Math.Min(w, h);
        if (shape == PadShape.RoundedRectangle) r = Math.Min(r, 2 * r * Math.Clamp(percent, 0, 100) / 100);
        if (shape == PadShape.Rectangular || r <= 0) return $"M{P(-w, -h)}L{P(w, -h)}L{P(w, h)}L{P(-w, h)}Z";
        var arc = FormattableString.Invariant($"A{r:0.######},{r:0.######} 0 0 0 ");
        return $"M{P(-w + r, -h)}L{P(w - r, -h)}{arc}{P(w, -h + r)}L{P(w, h - r)}{arc}{P(w - r, h)}" +
            $"L{P(-w + r, h)}{arc}{P(-w, h - r)}L{P(-w, -h + r)}{arc}{P(-w + r, -h)}Z";
    }

    internal static string Arc(PcbArc a)
    {
        var sweep = (a.EndAngle - a.StartAngle) % 360;
        double r = a.Radius.ToMm();
        if (r <= 0 || !double.IsFinite(sweep)) return "";
        if (sweep <= 0) sweep += 360;
        string At(double angle)
        {
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            return Point(a.Center.X.ToMm() + r * cos, a.Center.Y.ToMm() + r * sin);
        }
        var arc = FormattableString.Invariant($"A{r:0.######},{r:0.######} 0 0 0 ");
        return $"M{At(a.StartAngle)}{arc}{At(a.StartAngle + sweep / 2)}{arc}{At(a.StartAngle + sweep)}";
    }

    private static string Contour(IReadOnlyList<CoordPoint> points) => "M" + string.Join("L", points.Select(Point)) + "Z";
    private static string Point(CoordPoint p) => Point(p.X.ToMm(), p.Y.ToMm());
    private static string Point(double x, double y) => FormattableString.Invariant($"{x:0.######},{-y:0.######}");
}
