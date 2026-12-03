using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

public sealed record PcbSurfaceChange(PcbSurfaceShape? Before, PcbSurfaceShape? After)
{
    public string? RemovedEdge { get; private init; }
    public string? AddedEdge { get; private init; }
    private bool ShowExactLocation { get; init; }
    public PcbSurfaceShape Shape => (After ?? Before)!;
    public string Label
    {
        get
        {
            var kind = Shape.Kind switch
            {
                PcbSurfaceKind.CopperStroke => "Copper stroke",
                PcbSurfaceKind.KeepoutStroke => "Keepout stroke",
                PcbSurfaceKind.Pour => "Copper pour",
                _ => Shape.Kind.ToString()
            };
            return Shape.Name.Length == 0 ? kind : $"{Shape.Name} · {kind}";
        }
    }

    public string Describe()
    {
        var action = Before == null ? "Added" : After == null ? "Removed" : "Changed";
        var size = Before?.Size != null && After?.Size != null && Before.Size != After.Size
            ? $"{Before.Size} → {After.Size} mm" : Shape.Size == null ? null : $"{Shape.Size} mm";
        var layer = PcbRoutingComparison.LayerName(Shape.FirstLayer);
        if (Shape.LastLayer != Shape.FirstLayer) layer += "–" + PcbRoutingComparison.LayerName(Shape.LastLayer);
        var rotation = Before?.Rotation is double a && After?.Rotation is double b && a != b
            ? FormattableString.Invariant($"{a:R}° → {b:R}°") : null;
        return string.Join(" · ", new[] { action, size, rotation, layer, Shape.Component == null ? FormatLocation() : null }.OfType<string>());
    }

    private string FormatLocation() => ShowExactLocation
        ? FormattableString.Invariant($"({Shape.Location.X.ToMm():0.########}, {Shape.Location.Y.ToMm():0.########}) mm")
        : FormattableString.Invariant($"({Shape.Location.X.ToMm():0.###}, {Shape.Location.Y.ToMm():0.###}) mm");

    internal static (IReadOnlyList<PcbSurfaceShape> Common, IReadOnlyList<PcbSurfaceChange> Changes) Compare(
        PcbCopperSurface before, PcbCopperSurface after, CancellationToken ct)
    {
        // Pair named component pads across moves. For unlabelled geometry only pair edits
        // at the same anchor. Multiple candidates stay separate and independently selectable.
        static (PcbSurfaceKind, int, int, string, string?, CoordPoint?) Key(PcbSurfaceShape s, PcbCopperSurface snapshot)
        {
            var id = snapshot.Regions.GetValueOrDefault(s).Id;
            return (s.Kind, s.FirstLayer, s.LastLayer, s.Name, id, s.Component == null && string.IsNullOrEmpty(id) ? s.Location : null);
        }
        var common = after.Shapes.Intersect(before.Shapes).ToList();
        var old = before.Shapes.Except(after.Shapes).ToLookup(s => Key(s, before));
        var current = after.Shapes.Except(before.Shapes).ToLookup(s => Key(s, after));
        var changes = new List<PcbSurfaceChange>();
        foreach (var key in old.Select(g => g.Key).Union(current.Select(g => g.Key)))
        {
            ct.ThrowIfCancellationRequested();
            var removed = old[key];
            var added = current[key];
            if (removed.Count() == 1 && added.Count() == 1)
            {
                var a = removed.First();
                var b = added.First();
                var change = new PcbSurfaceChange(a, b);
                if (before.Regions.TryGetValue(a, out var first) && after.Regions.TryGetValue(b, out var second))
                {
                    var edges = PcbBoundaryComparison.Compare(first.Contours, second.Contours, ct);
                    change = change with { RemovedEdge = edges.GetValueOrDefault(RouteCoverage.Before), AddedEdge = edges.GetValueOrDefault(RouteCoverage.After) };
                    if (change.RemovedEdge == null && change.AddedEdge == null)
                    {
                        common.Add(b);
                        continue;
                    }
                }
                changes.Add(change);
            }
            else
            {
                changes.AddRange(removed.Select(s => new PcbSurfaceChange(s, null)));
                changes.AddRange(added.Select(s => new PcbSurfaceChange(null, s)));
            }
        }
        // Keep routine coordinates short, but distinguish separate sites that print at the same micron.
        var coincidentLabels = changes.Index().Where(c => c.Item.Shape.Component == null)
            .GroupBy(c => (c.Item.Shape.Kind, c.Item.Shape.Name, c.Item.Shape.FirstLayer, c.Item.Shape.LastLayer, c.Item.FormatLocation()));
        foreach (var group in coincidentLabels)
        {
            var first = group.First().Item.Shape.Location;
            if (group.All(c => c.Item.Shape.Location == first)) continue;
            foreach (var (index, change) in group) changes[index] = change with { ShowExactLocation = true };
        }
        return (common, changes.OrderBy(c => c.Shape.Kind).ThenBy(c => c.Shape.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Shape.FirstLayer).ThenBy(c => c.Shape.Location.X.ToRaw()).ThenBy(c => c.Shape.Location.Y.ToRaw()).ToArray());
    }
}
