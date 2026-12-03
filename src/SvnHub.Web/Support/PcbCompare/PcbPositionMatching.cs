using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

internal static class PcbPositionMatching
{
    // Exact sites take precedence. Match remaining sites only where the Euclidean
    // distance gives one candidate in both directions, even across cell boundaries.
    internal static Dictionary<CoordPoint, CoordPoint> Match(IEnumerable<CoordPoint> before,
        IEnumerable<CoordPoint> after, double radius, CancellationToken ct)
    {
        var cellSize = Math.Ceiling(radius);
        (int, int) Cell(CoordPoint p) =>
            ((int)Math.Floor(p.X.ToRaw() / cellSize), (int)Math.Floor(p.Y.ToRaw() / cellSize));
        var oldSites = before.ToHashSet();
        var newSites = after.ToHashSet();
        var old = oldSites.Where(p => !newSites.Contains(p)).ToLookup(Cell);
        var pairs = new Dictionary<CoordPoint, CoordPoint>();
        if (old.Count == 0) return pairs;
        var current = newSites.Where(p => !oldSites.Contains(p)).ToLookup(Cell);
        if (current.Count == 0) return pairs;

        bool UniqueNeighbor(CoordPoint p, ILookup<(int, int), CoordPoint> index, out CoordPoint neighbor)
        {
            var (x, y) = Cell(p);
            neighbor = default;
            var found = false;
            for (var i = x - 1; i <= x + 1; i++)
            for (var j = y - 1; j <= y + 1; j++)
            foreach (var candidate in index[(i, j)])
            {
                long dx = (long)p.X.ToRaw() - candidate.X.ToRaw(), dy = (long)p.Y.ToRaw() - candidate.Y.ToRaw();
                if (dx * dx + dy * dy > radius * radius) continue;
                if (found) return false;
                neighbor = candidate;
                found = true;
            }
            return found;
        }

        foreach (var bucket in old)
        foreach (var site in bucket)
        {
            ct.ThrowIfCancellationRequested();
            if (UniqueNeighbor(site, current, out var match) && UniqueNeighbor(match, old, out _))
                pairs.Add(site, match);
        }
        return pairs;
    }
}
