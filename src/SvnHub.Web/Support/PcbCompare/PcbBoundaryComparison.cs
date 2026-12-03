using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

internal static class PcbBoundaryComparison
{
    internal static IReadOnlyDictionary<RouteCoverage, string> Compare(IEnumerable<IReadOnlyList<CoordPoint>> before,
        IEnumerable<IReadOnlyList<CoordPoint>> after, CancellationToken ct)
    {
        return PcbRoutingComparison.CompareCurves(Edges(before), Edges(after), ct)
            .GroupBy(s => s.Coverage).ToDictionary(g => g.Key, g => string.Concat(g.Select(s => s.Curve.Draw(s.Span))));

        PcbNetRouting Edges(IEnumerable<IReadOnlyList<CoordPoint>> contours)
        {
            var edges = new PcbNetRouting();
            foreach (var points in contours)
            {
                ct.ThrowIfCancellationRequested();
                for (var i = 0; i < points.Count; i++)
                    RouteLine.Add(edges, points[i], points[(i + 1) % points.Count], 0, 0);
            }
            return edges;
        }
    }
}
