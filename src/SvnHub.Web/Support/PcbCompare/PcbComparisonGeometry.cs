using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

public enum PcbPrecision { Normal, High, Full }

// Align only the decoded, request-local Before geometry to matching After geometry.
// Routing, surface comparison and SVG rendering then all consume the same coordinates.
internal sealed class PcbComparisonGeometry(PcbPrecision precision, CancellationToken ct)
{
    private readonly double radius = precision switch { PcbPrecision.Normal => .001 * Coord.UnitsPerMm, PcbPrecision.High => .0001 * Coord.UnitsPerMm, _ => 0 };
    private readonly double degrees = precision switch { PcbPrecision.Normal => .01, PcbPrecision.High => .001, _ => 0 };

    internal IReadOnlyList<CoordPoint> Align(PcbDocument before, PcbDocument after)
    {
        var outline = before.GetBoardOutline();
        if (precision == PcbPrecision.Full || ReferenceEquals(before, after)) return outline;
        AlignComponents(before, after);

        var pads = before.Pads.OfType<PcbPad>().ToArray();
        var newPads = after.Pads.OfType<PcbPad>().ToArray();
        var sites = Positions(pads.Select(p => p.Location), newPads.Select(p => p.Location));
        foreach (var p in pads) p.Location = sites.GetValueOrDefault(p.Location, p.Location);
        PairAtSite(pads, newPads, p => (p.Layer, p.Location, p.Designator), (p, q) =>
        {
            p.Rotation = Angle(p.Rotation, q.Rotation);
            p.HoleRotation = Angle(p.HoleRotation, q.HoleRotation);
        });

        var vias = before.Vias.OfType<PcbVia>().ToArray();
        sites = Positions(vias.Select(v => v.Location), after.Vias.OfType<PcbVia>().Select(v => v.Location));
        foreach (var v in vias) v.Location = sites.GetValueOrDefault(v.Location, v.Location);

        static IEnumerable<CoordPoint> Ends(IEnumerable<PcbTrack> tracks) => tracks.SelectMany(t => new[] { t.Start, t.End });
        var tracks = before.Tracks.OfType<PcbTrack>().ToArray();
        sites = Positions(Ends(tracks), Ends(after.Tracks.OfType<PcbTrack>()));
        foreach (var t in tracks)
        {
            t.Start = sites.GetValueOrDefault(t.Start, t.Start);
            t.End = sites.GetValueOrDefault(t.End, t.End);
        }

        var arcs = before.Arcs.OfType<PcbArc>().ToArray();
        var newArcs = after.Arcs.OfType<PcbArc>().ToArray();
        sites = Positions(arcs.Select(a => a.Center), newArcs.Select(a => a.Center));
        foreach (var a in arcs) a.Center = sites.GetValueOrDefault(a.Center, a.Center);
        PairAtSite(arcs, newArcs, a => (a.Center, a.Layer, a.Radius), (a, b) =>
        {
            a.StartAngle = Angle(a.StartAngle, b.StartAngle);
            a.EndAngle = Angle(a.EndAngle, b.EndAngle);
        }, (a, b) => NearAngle(a.StartAngle, b.StartAngle) && NearAngle(a.EndAngle, b.EndAngle)
            && Math.Abs(Sweep(a) - Sweep(b)) <= 2 * degrees);

        var fills = before.Fills.OfType<PcbFill>().ToArray();
        var newFills = after.Fills.OfType<PcbFill>().ToArray();
        sites = Positions(fills.Select(f => f.Corner1), newFills.Select(f => f.Corner1));
        foreach (var f in fills)
            if (sites.TryGetValue(f.Corner1, out var at)) f.Translate(at.X - f.Corner1.X, at.Y - f.Corner1.Y);
        PairAtSite(fills, newFills, f => (f.Layer, f.Corner1, f.Width, f.Height), (f, g) => f.Rotation = Angle(f.Rotation, g.Rotation));

        static IEnumerable<CoordPoint> Vertices(PcbRegion r) => r.Outline.Concat(r.Holes.SelectMany(h => h));
        var regions = before.Regions.OfType<PcbRegion>().ToArray();
        sites = Positions(regions.SelectMany(Vertices), after.Regions.OfType<PcbRegion>().SelectMany(Vertices));
        if (sites.Count > 0)
        {
            foreach (var r in regions)
            {
                ct.ThrowIfCancellationRequested();
                if (r.Outline.Any(sites.ContainsKey)) r.SetOutline(r.Outline.Select(p => sites.GetValueOrDefault(p, p)).ToArray());
                foreach (var hole in r.Holes)
                    for (var i = 0; i < hole.Count; i++) hole[i] = sites.GetValueOrDefault(hole[i], hole[i]);
            }
        }
        sites = Positions(outline, after.GetBoardOutline());
        return sites.Count == 0 ? outline : outline.Select(p => sites.GetValueOrDefault(p, p)).ToArray();
    }

    private Dictionary<CoordPoint, CoordPoint> Positions(IEnumerable<CoordPoint> before, IEnumerable<CoordPoint> after) =>
        PcbPositionMatching.Match(before, after, radius, ct);

    private void AlignComponents(PcbDocument before, PcbDocument after)
    {
        var oldParts = before.Components.OfType<PcbComponent>().ToList();
        var newParts = after.Components.OfType<PcbComponent>().ToList();
        var matched = new HashSet<PcbComponent>();
        void AlignPlacement(PcbComponent a, PcbComponent b)
        {
            matched.Add(a);
            matched.Add(b);
            var delta = Math.IEEERemainder(b.Rotation - a.Rotation, 360);
            if (delta != 0 && Math.Abs(delta) <= degrees) a.RotateBy(delta);
            double dx = (long)b.X.ToRaw() - a.X.ToRaw(), dy = (long)b.Y.ToRaw() - a.Y.ToRaw();
            if ((dx != 0 || dy != 0) && dx * dx + dy * dy <= radius * radius) a.MoveTo(new(b.X, b.Y));
        }
        PairAtSite(oldParts.Where(p => !string.IsNullOrEmpty(p.UniqueId)), newParts.Where(p => !string.IsNullOrEmpty(p.UniqueId)),
            p => p.UniqueId!, AlignPlacement);
        PairAtSite(oldParts.Where(p => !matched.Contains(p) && !string.IsNullOrEmpty(p.SourceDesignator)),
            newParts.Where(p => !matched.Contains(p) && !string.IsNullOrEmpty(p.SourceDesignator)),
            p => p.SourceDesignator!, AlignPlacement, (a, b) => string.IsNullOrEmpty(a.UniqueId) || string.IsNullOrEmpty(b.UniqueId));
    }

    internal bool SamePlacementPosition(PcbPlacement a, PcbPlacement b)
    {
        var dx = (b.X - a.X) * Coord.UnitsPerMm;
        var dy = (b.Y - a.Y) * Coord.UnitsPerMm;
        return dx * dx + dy * dy <= radius * radius;
    }
    internal bool NearAngle(double a, double b) => Math.Abs(Math.IEEERemainder(a - b, 360)) <= degrees;
    private double Angle(double a, double b) => NearAngle(a, b) ? b : a;
    private static double Sweep(PcbArc a)
    {
        var sweep = a.SweepAngle % 360;
        return sweep <= 0 ? sweep + 360 : sweep;
    }

    private void PairAtSite<T, TKey>(IEnumerable<T> before, IEnumerable<T> after, Func<T, TKey> key,
        Action<T, T> align, Func<T, T, bool>? compatible = null) where T : class where TKey : notnull
    {
        var old = before.ToLookup(key);
        var current = after.ToLookup(key);
        foreach (var group in old)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = current[group.Key];
            if (group.Count() == 1 && candidates.Count() == 1)
            {
                var a = group.First();
                var b = candidates.First();
                if (compatible == null || compatible(a, b)) align(a, b);
            }
            else if (compatible != null && candidates.Any())
            {
                var pairs = new List<(T Before, T After)>();
                foreach (var a in group)
                {
                    ct.ThrowIfCancellationRequested();
                    var matches = candidates.Where(b => compatible(a, b)).Take(2).ToArray();
                    if (matches.Length == 1 && group.Count(v => compatible(v, matches[0])) == 1)
                        pairs.Add((a, matches[0]));
                }
                foreach (var (a, b) in pairs) align(a, b);
            }
        }
    }
}
