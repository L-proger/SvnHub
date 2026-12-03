using System.Globalization;
using OriginalCircuit.Altium.Models.Pcb;

namespace SvnHub.Web.Support;

[Flags]
public enum PcbPlacementChange
{
    None = 0, Added = 1, Removed = 2, Renamed = 4, Moved = 8, Rotated = 16,
    SideChanged = 32, FootprintChanged = 64, Unmatched = 128
}

public sealed record PcbPlacementPair(PcbPlacement? Before, PcbPlacement? After, PcbPlacementChange Change)
{
    public string Label => (After ?? Before!).Label;

    public string Describe()
    {
        if (Change == PcbPlacementChange.Unmatched)
            return Before == null ? "Unmatched after · ambiguous identity" : "Unmatched before · ambiguous identity";
        if (Before == null) return "Added · " + After!.Side;
        if (After == null) return "Removed · " + Before.Side;
        var details = new List<string>();
        if (Change.HasFlag(PcbPlacementChange.Renamed)) details.Add($"Renamed {Value(Before.Designator)} → {Value(After.Designator)}");
        if (Change.HasFlag(PcbPlacementChange.Moved)) details.Add($"Moved X {Distance(After.X - Before.X)}, Y {Distance(After.Y - Before.Y)} mm");
        if (Change.HasFlag(PcbPlacementChange.Rotated))
        {
            var format = Math.Round(Before.Rotation, 6) == Math.Round(After.Rotation, 6) ? "R" : "0.######";
            details.Add($"Rotated {Before.Rotation.ToString(format, CultureInfo.InvariantCulture)}° → {After.Rotation.ToString(format, CultureInfo.InvariantCulture)}°");
        }
        if (Change.HasFlag(PcbPlacementChange.SideChanged)) details.Add($"{Before.Side} → {After.Side}");
        if (Change.HasFlag(PcbPlacementChange.FootprintChanged)) details.Add($"Footprint {Value(Before.Footprint)} → {Value(After.Footprint)}");
        return string.Join(" · ", details);
    }

    private static string Value(string value) => value.Length == 0 ? "—" : value;
    private static string Distance(double mm) => mm.ToString(Math.Abs(mm) < .001 ? "+0.######;-0.######;0" : "+0.###;-0.###;0", CultureInfo.InvariantCulture);
}

public sealed record PcbBoardComparison(IReadOnlyDictionary<RouteCoverage, string> Outline, IReadOnlyList<PcbPlacementPair> Components,
    PcbRoutingComparison Routing)
{
    public PcbPrecision Precision { get; private init; }
    public bool OutlineChanged => Outline.ContainsKey(RouteCoverage.Before) || Outline.ContainsKey(RouteCoverage.After);
    public IReadOnlyList<PcbSurfaceShape> CommonSurface { get; private init; } = [];
    public IReadOnlyList<PcbSurfaceChange> SurfaceChanges { get; private init; } = [];

    internal static PcbBoardComparison Compare(PcbDocument? oldDoc, PcbDocument? newDoc, PcbPrecision precision, CancellationToken ct)
    {
        var geometry = new PcbComparisonGeometry(precision, ct);
        var outlineBefore = oldDoc != null && newDoc != null ? geometry.Align(oldDoc, newDoc) : oldDoc?.GetBoardOutline();
        var before = oldDoc == null ? null : PcbBoardSnapshot.Create(oldDoc, ct) with { Outline = outlineBefore! };
        var after = ReferenceEquals(oldDoc, newDoc) ? before : newDoc == null ? null : PcbBoardSnapshot.Create(newDoc, ct);
        var old = before?.Surface ?? new();
        var current = after?.Surface ?? new();
        var components = PcbPlacementComparison.Compare(before?.Placements ?? [], after?.Placements ?? [], geometry, ct);
        var outline = PcbBoundaryComparison.Compare([before?.Outline ?? []], [after?.Outline ?? []], ct);
        var (common, changes) = PcbSurfaceChange.Compare(old, current, ct);
        var showBoard = components.Any(p => p.Change != PcbPlacementChange.None) || changes.Count > 0 || outline.Keys.Any(v => v != RouteCoverage.Common);
        return new(outline, components,
            PcbRoutingComparison.Compare(before?.Routing, after?.Routing, showBoard, ct))
        {
            CommonSurface = common, SurfaceChanges = changes, Precision = precision
        };
    }
}

internal static class PcbPlacementComparison
{
    internal static IReadOnlyList<PcbPlacementPair> Compare(IReadOnlyList<PcbPlacement> before, IReadOnlyList<PcbPlacement> after,
        PcbComparisonGeometry geometry, CancellationToken ct)
    {
        var matches = new Dictionary<int, int>();
        var taken = new HashSet<int>();
        MatchBy(p => p.Id, useDesignator: false);
        MatchBy(p => p.Designator, useDesignator: true);

        // Anonymous or duplicate records can reorder on save. Cancel identical placements as a multiset.
        static (string, string, string, double, double, double, bool) Signature(PcbPlacement p) =>
            (p.Id, p.Designator, p.Footprint, p.X, p.Y, p.Rotation, p.Bottom);
        var identical = after.Index().Where(p => !taken.Contains(p.Index)).GroupBy(p => Signature(p.Item))
            .ToDictionary(g => g.Key, g => new Queue<int>(g.Select(p => p.Index)));
        foreach (var (i, part) in before.Index())
        {
            if (!matches.ContainsKey(i) && identical.TryGetValue(Signature(part), out var queue) && queue.TryDequeue(out var j))
            {
                matches.Add(i, j);
                taken.Add(j);
            }
        }
        var oldKeys = before.Where((_, i) => !matches.ContainsKey(i)).Select(Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newKeys = after.Where((_, i) => !taken.Contains(i)).Select(Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pairs = new List<PcbPlacementPair>();
        foreach (var (i, old) in before.Index())
        {
            ct.ThrowIfCancellationRequested();
            if (matches.TryGetValue(i, out var j)) pairs.Add(new(old, after[j], Differences(old, after[j], geometry)));
            else pairs.Add(new(old, null, newKeys.Contains(Identity(old)) ? PcbPlacementChange.Unmatched : PcbPlacementChange.Removed));
        }
        foreach (var (i, part) in after.Index())
            if (!taken.Contains(i)) pairs.Add(new(null, part, oldKeys.Contains(Identity(part)) ? PcbPlacementChange.Unmatched : PcbPlacementChange.Added));
        return pairs.OrderBy(p => p.Label, StringComparer.OrdinalIgnoreCase).ToArray();

        void MatchBy(Func<PcbPlacement, string> key, bool useDesignator)
        {
            var oldKeys = before.Index().ToLookup(p => key(p.Item), StringComparer.OrdinalIgnoreCase);
            var newKeys = after.Index().ToLookup(p => key(p.Item), StringComparer.OrdinalIgnoreCase);
            foreach (var group in oldKeys)
            {
                ct.ThrowIfCancellationRequested();
                if (group.Key.Length == 0 || group.Count() != 1) continue;
                var candidates = newKeys[group.Key];
                if (candidates.Count() != 1) continue;
                var (i, a) = group.First();
                var (j, b) = candidates.First();
                if (matches.ContainsKey(i) || taken.Contains(j)) continue;
                // Different known IDs may be a replacement that reused the same reference.
                if (useDesignator && a.Id.Length != 0 && b.Id.Length != 0 && !StringComparer.OrdinalIgnoreCase.Equals(a.Id, b.Id)) continue;
                matches.Add(i, j);
                taken.Add(j);
            }
        }
    }

    private static string Identity(PcbPlacement p) => p.Id.Length > 0 ? "id/" + p.Id : "ref/" + p.Designator;

    private static PcbPlacementChange Differences(PcbPlacement a, PcbPlacement b, PcbComparisonGeometry geometry)
    {
        var change = PcbPlacementChange.None;
        if (a.Designator != b.Designator) change |= PcbPlacementChange.Renamed;
        if (!geometry.SamePlacementPosition(a, b)) change |= PcbPlacementChange.Moved;
        if (!geometry.NearAngle(a.Rotation, b.Rotation)) change |= PcbPlacementChange.Rotated;
        if (a.Bottom != b.Bottom) change |= PcbPlacementChange.SideChanged;
        if (a.Footprint != b.Footprint) change |= PcbPlacementChange.FootprintChanged;
        return change;
    }
}
