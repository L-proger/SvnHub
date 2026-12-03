using System.Text;
using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

public enum RouteCoverage { Common, Before, After }

public sealed record RouteDrawing(string Path, double StrokeWidth, int Layer, int EndLayer, RouteCoverage Coverage,
    string Description, double? ViaCircumference = null)
{
    public bool IsVia => ViaCircumference.HasValue;
}

public sealed record PcbContextRoute(string Net, int Layer, int EndLayer, double StrokeWidth, string Path);

public sealed record PcbPadMarker(PcbNetPad Pad, RouteCoverage Coverage, bool MembershipChanged);

public sealed record PcbNetDifference(string Name, string? PreviousName, IReadOnlyList<RouteDrawing> Drawings,
    int AddedVias, int RemovedVias, int ModifiedVias, IReadOnlyList<PcbPadMarker> Pads,
    PcbPin[] AddedPins, PcbPin[] RemovedPins, PcbPin[] KeptPins)
{
    public IReadOnlyList<RouteDrawing> Changed { get; } = Drawings.Where(d => d.Coverage != RouteCoverage.Common).ToArray();
    public string TrackChange { get; } = (Drawings.Any(d => !d.IsVia && d.Coverage == RouteCoverage.Before),
        Drawings.Any(d => !d.IsVia && d.Coverage == RouteCoverage.After)) switch
    {
        (true, true) => "Tracks changed", (true, false) => "Tracks removed", (false, true) => "Tracks added", _ => ""
    };
}

public sealed record PcbRoutingComparison(IReadOnlyList<PcbNetDifference> Nets, int[] Layers, bool Incomplete)
{
    public IReadOnlyList<PcbContextRoute> Context { get; private init; } = [];
    public static string LayerName(int layer) => layer switch { 1 => "Top", 32 => "Bottom", _ => $"Mid {layer - 1}" };

    internal static PcbRoutingComparison Compare(PcbRoutingSnapshot? before, PcbRoutingSnapshot? after, bool showBoard, CancellationToken ct)
    {
        before ??= new();
        after ??= new();
        var layers = before.Layers.Union(after.Layers).Order().ToArray();
        var changes = new List<PcbNetDifference>();
        var unchanged = new List<(string Name, PcbNetRouting Net)>();
        var names = StringComparer.OrdinalIgnoreCase;
        var previous = PcbNetMatching.PreviousNames(before, after, ct);
        var oldOnly = before.Nets.Keys.Except(after.Nets.Keys, names).Except(previous.Values, names);
        foreach (var name in after.Nets.Keys.Concat(oldOnly).Order(names))
        {
            ct.ThrowIfCancellationRequested();
            var previousName = previous.GetValueOrDefault(name);
            var old = before.Nets.GetValueOrDefault(previousName ?? name) ?? new();
            var current = after.Nets.GetValueOrDefault(name) ?? new();
            var spans = CompareCurves(old, current, ct);
            var oldPins = old.Pads.Select(p => p.Pin).ToHashSet();
            var newPins = current.Pads.Select(p => p.Pin).ToHashSet();
            if (previousName == null && oldPins.SetEquals(newPins)
                && !spans.Any(s => s.Coverage != RouteCoverage.Common) && old.Vias.SetEquals(current.Vias))
            {
                unchanged.Add((name, current));
                continue;
            }

            var drawings = new List<RouteDrawing>();
            foreach (var (curve, span, coverage) in spans)
            {
                var width = curve.Width / Coord.UnitsPerMm;
                drawings.Add(new(curve.Draw(span), width, curve.Layer, curve.Layer, coverage,
                    FormattableString.Invariant($"{(curve is RouteCircle ? "Arc" : "Track")} · {LayerName(curve.Layer)} · {width:0.####} mm")));
            }
            var (added, removed, modified) = CompareVias(old.Vias, current.Vias, layers, drawings, ct);
            var pads = old.Pads.Intersect(current.Pads).Select(p => new PcbPadMarker(p, RouteCoverage.Common, false))
                .Concat(old.Pads.Except(current.Pads).Select(p => new PcbPadMarker(p, RouteCoverage.Before, !newPins.Contains(p.Pin))))
                .Concat(current.Pads.Except(old.Pads).Select(p => new PcbPadMarker(p, RouteCoverage.After, !oldPins.Contains(p.Pin))))
                .ToArray();
            changes.Add(new(name.Length == 0 ? "(No net)" : name, previousName, drawings, added, removed, modified, pads,
                Sort(newPins.Except(oldPins)), Sort(oldPins.Except(newPins)), Sort(oldPins.Intersect(newPins))));
        }
        return new(changes, layers, before.Incomplete || after.Incomplete)
        {
            Context = showBoard || changes.Count > 0 ? DrawContext(unchanged, ct) : []
        };
    }

    // Batch subpaths of equal width per net and layer. A dense board still has a small
    // number of filterable SVG elements, each with the net name available on hover.
    private static List<PcbContextRoute> DrawContext(List<(string Name, PcbNetRouting Net)> unchanged, CancellationToken ct)
    {
        var result = new List<PcbContextRoute>();
        foreach (var (name, net) in unchanged)
        {
            ct.ThrowIfCancellationRequested();
            var paths = new Dictionary<(int Layer, int End, double Width), StringBuilder>();
            StringBuilder Path(int layer, int end, double width)
            {
                if (!paths.TryGetValue((layer, end, width), out var path)) paths.Add((layer, end, width), path = new());
                return path;
            }
            foreach (var (curve, spans) in net.Curves)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path(curve.Layer, curve.Layer, curve.Width / Coord.UnitsPerMm);
                foreach (var span in spans) path.Append(curve.Draw(span));
            }
            foreach (var via in net.Vias)
            {
                ct.ThrowIfCancellationRequested();
                for (var band = via.Diameters; band != null; band = band.Next)
                {
                    var ring = ViaRing(via, band);
                    Path(band.Layer, band.EndLayer, ring.Width).Append(ring.Path);
                }
            }
            foreach (var (key, path) in paths)
                result.Add(new(name.Length == 0 ? "(No net)" : name, key.Layer, key.End, key.Width, path.ToString()));
        }
        return result;
    }

    private static PcbPin[] Sort(IEnumerable<PcbPin> pins) =>
        pins.OrderBy(p => p.Component, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Number, StringComparer.OrdinalIgnoreCase).ToArray();

    private static (int Added, int Removed, int Modified) CompareVias(HashSet<RouteVia> before, HashSet<RouteVia> after, int[] layers,
        List<RouteDrawing> drawings, CancellationToken ct)
    {
        void Draw(RouteVia via, RouteCoverage coverage)
        {
            for (var band = via.Diameters; band != null; band = band.Next)
                drawings.Add(DrawVia(via, band, coverage));
        }
        foreach (var via in before.Intersect(after)) Draw(via, RouteCoverage.Common);
        var oldAt = before.Except(after).ToLookup(v => (v.X, v.Y));
        var newAt = after.Except(before).ToLookup(v => (v.X, v.Y));
        int added = 0, removed = 0, modified = 0;
        foreach (var position in oldAt.Select(g => g.Key).Union(newAt.Select(g => g.Key)))
        {
            ct.ThrowIfCancellationRequested();
            var old = oldAt[position];
            var current = newAt[position];
            if (old.Count() == 1 && current.Count() == 1)
            {
                modified++;
                var a = old.First();
                var b = current.First();
                if ((a.Drill, a.StartLayer, a.EndLayer) == (b.Drill, b.StartLayer, b.EndLayer))
                {
                    CompareViaDiameters(a, b, layers, drawings);
                    continue;
                }
            }
            else
            {
                added += current.Count();
                removed += old.Count();
            }
            foreach (var v in old) Draw(v, RouteCoverage.Before);
            foreach (var v in current) Draw(v, RouteCoverage.After);
        }
        return (added, removed, modified);
    }

    private static void CompareViaDiameters(RouteVia a, RouteVia b, int[] layers, List<RouteDrawing> drawings)
    {
        // At most 32 copper layers. Adjacent equal diameter pairs are emitted as a single selectable band.
        var x = a.Diameters;
        var y = b.Diameters;
        for (int i = 0; i < layers.Length;)
        {
            var first = layers[i++];
            if (first < a.StartLayer || first > a.EndLayer) continue;
            while (x != null && x.EndLayer < first) x = x.Next;
            while (y != null && y.EndLayer < first) y = y.Next;
            bool inX = x != null && x.Layer <= first, inY = y != null && y.Layer <= first;
            var lastX = inX ? x!.EndLayer : (x?.Layer - 1 ?? a.EndLayer);
            var lastY = inY ? y!.EndLayer : (y?.Layer - 1 ?? b.EndLayer);
            var last = first;
            while (i < layers.Length && layers[i] <= Math.Min(lastX, lastY)) last = layers[i++];
            var common = inX && inY && x!.Size == y!.Size;
            if (inX) drawings.Add(DrawVia(a, x! with { Layer = first, EndLayer = last }, common ? RouteCoverage.Common : RouteCoverage.Before));
            if (inY && !common) drawings.Add(DrawVia(b, y! with { Layer = first, EndLayer = last }, RouteCoverage.After));
        }
    }

    private static (string Path, double Width) ViaRing(RouteVia via, ViaDiameter band)
    {
        var diameter = band.Size / Coord.UnitsPerMm;
        var drill = via.Drill / Coord.UnitsPerMm;
        var rawRadius = (band.Size + (double)via.Drill) / 4;
        var radius = rawRadius / Coord.UnitsPerMm;
        var left = RouteCurve.Point(via.X - rawRadius, via.Y);
        var right = RouteCurve.Point(via.X + rawRadius, via.Y);
        var arc = FormattableString.Invariant($"A{radius:0.######},{radius:0.######} 0 0 1 ");
        return ($"M{left}{arc}{right}{arc}{left}Z", Math.Max(0, (diameter - drill) / 2));
    }

    private static RouteDrawing DrawVia(RouteVia via, ViaDiameter band, RouteCoverage coverage)
    {
        var (path, width) = ViaRing(via, band);
        var span = $"{LayerName(via.StartLayer)}–{LayerName(via.EndLayer)}";
        var layers = band.Layer == band.EndLayer ? LayerName(band.Layer) : $"{LayerName(band.Layer)}–{LayerName(band.EndLayer)}";
        var size = FormattableString.Invariant($"Ø {band.Size / Coord.UnitsPerMm:0.####} mm · drill {via.Drill / Coord.UnitsPerMm:0.####} mm");
        var description = layers == span ? $"Via · {span} · {size}" : $"Via · {span} · {layers}: {size}";
        var circumference = Math.PI * (band.Size + (double)via.Drill) / (2 * Coord.UnitsPerMm);
        return new(path, width, band.Layer, band.EndLayer, coverage, description, circumference);
    }

    internal static List<(RouteCurve Curve, RouteSpan Span, RouteCoverage Coverage)> CompareCurves(
        PcbNetRouting before, PcbNetRouting after, CancellationToken ct)
    {
        var spans = new List<(RouteCurve, RouteSpan, RouteCoverage)>();
        foreach (var curve in before.Curves.Keys.Union(after.Curves.Keys))
        {
            ct.ThrowIfCancellationRequested();
            CompareCoverage(curve, before.Curves.GetValueOrDefault(curve) ?? [], after.Curves.GetValueOrDefault(curve) ?? [], spans);
        }
        return spans;
    }

    // Sweep over endpoints on one line or circle. Only a change of coverage ends a displayed span.
    private static void CompareCoverage(RouteCurve curve, List<RouteSpan> before, List<RouteSpan> after,
        List<(RouteCurve, RouteSpan, RouteCoverage)> output)
    {
        if (before.Count == 1 && after.Count == 1 && before[0] == after[0])
        {
            output.Add((curve, before[0], RouteCoverage.Common));
            return;
        }
        var events = new List<(long Position, int Old, int New)>(2 * (before.Count + after.Count));
        foreach (var s in before)
        {
            events.Add((s.Start, 1, 0));
            events.Add((s.End, -1, 0));
        }
        foreach (var s in after)
        {
            events.Add((s.Start, 0, 1));
            events.Add((s.End, 0, -1));
        }
        events.Sort((a, b) => a.Position.CompareTo(b.Position));
        int old = 0, current = 0;
        long start = 0;
        RouteCoverage? previous = null;
        for (var i = 0; i < events.Count;)
        {
            var position = events[i].Position;
            do
            {
                old += events[i].Old;
                current += events[i].New;
                i++;
            } while (i < events.Count && events[i].Position == position);
            RouteCoverage? coverage = (old > 0, current > 0) switch
            {
                (true, true) => RouteCoverage.Common, (true, false) => RouteCoverage.Before,
                (false, true) => RouteCoverage.After, _ => null
            };
            if (coverage == previous) continue;
            if (previous.HasValue) output.Add((curve, new(start, position), previous.Value));
            previous = coverage;
            start = position;
        }
    }
}
