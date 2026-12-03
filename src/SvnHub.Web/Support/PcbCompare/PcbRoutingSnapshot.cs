using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

internal sealed class PcbRoutingSnapshot
{
    internal Dictionary<string, PcbNetRouting> Nets { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<int> Layers { get; } = [];
    internal bool Incomplete { get; private set; }

    internal static PcbRoutingSnapshot Read(PcbDocument board, IReadOnlyList<PcbPlacement> parts, CancellationToken ct)
    {
        var snapshot = new PcbRoutingSnapshot
        {
            Incomplete = board.Diagnostics.Any(d => d.StreamName is "Tracks6" or "Arcs6" or "Vias6" or "Nets6" or "Pads6" or "Components6")
        };
        if (board.GetStackup() is { } stack)
            foreach (var layer in stack.CopperLayers)
                if (layer.Layer is int id) snapshot.Layers.Add(id);
        PcbNetRouting Net(ushort index, string? fallback)
        {
            var name = index < board.Nets.Count ? board.Nets[index].Name : fallback;
            name ??= "";
            if (!snapshot.Nets.TryGetValue(name, out var net)) snapshot.Nets.Add(name, net = new());
            return net;
        }
        foreach (var net in board.Nets)
            if (!string.IsNullOrWhiteSpace(net.Name)) snapshot.Nets.TryAdd(net.Name, new());
        var owners = parts.GroupBy(p => p.OwnerKey).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
        foreach (var pad in board.Pads.OfType<PcbPad>())
        {
            ct.ThrowIfCancellationRequested();
            if ((uint)pad.ComponentIndex >= parts.Count || string.IsNullOrWhiteSpace(pad.Designator)) continue;
            var part = parts[pad.ComponentIndex];
            if (part.Designator.Length == 0 || (pad.NetIndex >= board.Nets.Count && string.IsNullOrEmpty(pad.Net))) continue;
            var owner = part.OwnerKey;
            var pin = new PcbPin(part.Designator, pad.Designator.Trim());
            if (pad.Layer is >= 1 and <= 32) snapshot.Layers.Add(pad.Layer);
            Net(pad.NetIndex, pad.Net).Pads.Add(new(pin, owners.Contains(owner) ? owner : null,
                pad.Location.X.ToMm(), pad.Location.Y.ToMm(), pad.Layer));
        }
        foreach (var t in board.Tracks.OfType<PcbTrack>())
        {
            ct.ThrowIfCancellationRequested();
            if (t.Layer is < 1 or > 32 || t.IsKeepout || t.PolygonOutline || t.PolygonIndex != ushort.MaxValue || t.ComponentIndex >= 0) continue;
            snapshot.Layers.Add(t.Layer);
            RouteLine.Add(Net(t.NetIndex, t.Net), t);
        }
        foreach (var a in board.Arcs.OfType<PcbArc>())
        {
            ct.ThrowIfCancellationRequested();
            if (a.Layer is < 1 or > 32 || a.IsKeepout || a.PolygonOutline || a.PolygonIndex != ushort.MaxValue || a.ComponentIndex >= 0) continue;
            if (a.Radius <= Coord.Zero || !double.IsFinite(a.StartAngle) || !double.IsFinite(a.EndAngle))
            {
                snapshot.Incomplete = true;
                continue;
            }
            snapshot.Layers.Add(a.Layer);
            RouteCircle.Add(Net(a.NetIndex, a.Net), a);
        }
        var vias = board.Vias.OfType<PcbVia>().Where(v => v.ComponentIndex < 0 && !v.IsKeepout && !v.PolygonOutline);
        foreach (var via in vias)
        {
            if (via.StartLayer is >= 1 and <= 32) snapshot.Layers.Add(via.StartLayer);
            if (via.EndLayer is >= 1 and <= 32) snapshot.Layers.Add(via.EndLayer);
        }
        foreach (var via in vias)
        {
            ct.ThrowIfCancellationRequested();
            if (via.StartLayer is < 1 or > 32 || via.EndLayer is < 1 or > 32)
            {
                snapshot.Incomplete = true;
                continue;
            }
            Net(via.NetIndex, via.Net).Vias.Add(RouteVia.From(via, snapshot.Layers));
        }
        return snapshot;
    }
}

internal sealed class PcbNetRouting
{
    internal HashSet<PcbNetPad> Pads { get; } = [];
    internal Dictionary<RouteCurve, List<RouteSpan>> Curves { get; } = [];
    internal HashSet<RouteVia> Vias { get; } = [];

    internal void Add(RouteCurve curve, long start, long end)
    {
        if (start == end) return;
        if (!Curves.TryGetValue(curve, out var spans)) Curves.Add(curve, spans = []);
        spans.Add(new(Math.Min(start, end), Math.Max(start, end)));
    }
}

internal readonly record struct RouteSpan(long Start, long End);

internal abstract record RouteCurve(int Layer, int Width)
{
    internal abstract string Draw(RouteSpan span);
    internal static string Point(double rawX, double rawY) =>
        FormattableString.Invariant($"{rawX / Coord.UnitsPerMm:0.######},{-rawY / Coord.UnitsPerMm:0.######}");
}

// Primitive integer direction and cross product identify an infinite line, regardless of segment endpoints.
internal sealed record RouteLine(int Layer, int Width, long Dx, long Dy, Int128 Offset) : RouteCurve(Layer, Width)
{
    internal static void Add(PcbNetRouting net, PcbTrack track) =>
        Add(net, track.Start, track.End, track.Layer, track.Width.ToRaw());

    internal static void Add(PcbNetRouting net, CoordPoint start, CoordPoint end, int layer, int width)
    {
        long x = start.X.ToRaw(), y = start.Y.ToRaw();
        long endX = end.X.ToRaw(), endY = end.Y.ToRaw();
        long dx = endX - x, dy = endY - y;
        long a = Math.Abs(dx), b = Math.Abs(dy);
        while (b != 0) (a, b) = (b, a % b);
        if (a == 0) return;
        if (dx < 0 || (dx == 0 && dy < 0)) a = -a;
        dx /= a;
        dy /= a;
        var key = new RouteLine(layer, width, dx, dy, (Int128)dx * y - (Int128)dy * x);
        net.Add(key, dx == 0 ? y : x, dx == 0 ? endY : endX);
    }

    internal override string Draw(RouteSpan span)
    {
        string At(long t) => Dx == 0 ? Point((double)(-Offset / Dy), t) : Point(t, (double)((Offset + (Int128)Dy * t) / Dx));
        return $"M{At(span.Start)}L{At(span.End)}";
    }
}

internal sealed record RouteCircle(int Layer, int Width, int X, int Y, int Radius) : RouteCurve(Layer, Width)
{
    // Nonnegative IEEE doubles sort in the same order as their bit patterns.
    // Keep the exact angles while reusing the integer interval sweep used for tracks.
    private static readonly long Turn = BitConverter.DoubleToInt64Bits(360d);
    private static long Angle(double degrees)
    {
        var value = degrees % 360;
        if (value < 0) value += 360;
        return value == 0 || value == 360 ? 0 : BitConverter.DoubleToInt64Bits(value);
    }

    internal static void Add(PcbNetRouting net, PcbArc arc)
    {
        var key = new RouteCircle(arc.Layer, arc.Width.ToRaw(), arc.Center.X.ToRaw(), arc.Center.Y.ToRaw(), arc.Radius.ToRaw());
        var start = Angle(arc.StartAngle);
        var end = Angle(arc.EndAngle);
        if (start == end)
        {
            var sweep = (arc.EndAngle - arc.StartAngle) % 360;
            if (sweep <= 0) sweep += 360;
            if (sweep > 180) net.Add(key, 0, Turn);
        }
        else if (start < end) net.Add(key, start, end);
        else
        {
            net.Add(key, start, Turn);
            net.Add(key, 0, end);
        }
    }

    internal override string Draw(RouteSpan span)
    {
        string At(double t)
        {
            var (sin, cos) = Math.SinCos(t * (Math.PI / 180));
            return Point(X + Radius * cos, Y + Radius * sin);
        }
        var r = Radius / Coord.UnitsPerMm;
        var arc = FormattableString.Invariant($"A{r:0.######},{r:0.######} 0 0 0 ");
        var start = BitConverter.Int64BitsToDouble(span.Start);
        var end = BitConverter.Int64BitsToDouble(span.End);
        return $"M{At(start)}{arc}{At((start + end) * .5)}{arc}{At(end)}";
    }
}

internal sealed record ViaDiameter(int Layer, int EndLayer, int Size, ViaDiameter? Next = null);

internal readonly record struct RouteVia(int X, int Y, int Drill, int StartLayer, int EndLayer, ViaDiameter Diameters)
{
    internal static RouteVia From(PcbVia via, HashSet<int> copperLayers)
    {
        var start = Math.Min(via.StartLayer, via.EndLayer);
        var end = Math.Max(via.StartLayer, via.EndLayer);
        var nominal = via.Diameter.ToRaw();
        var bands = new ViaDiameter(start, end, nominal);
        if (via.Mode != 0)
        {
            // Compare effective diameters, so switching stack mode alone does not produce a change.
            ViaDiameter? next = null;
            for (var layer = end; layer >= start; layer--)
            {
                if (layer != start && layer != end && !copperLayers.Contains(layer)) continue;
                var size = via.Diameters[layer - 1].ToRaw();
                if (size <= 0) size = nominal;
                next = next?.Size == size ? next with { Layer = layer } : new(layer, layer, size, next);
            }
            bands = next!;
        }
        return new(via.Location.X.ToRaw(), via.Location.Y.ToRaw(), via.HoleSize.ToRaw(), start, end, bands);
    }
}
