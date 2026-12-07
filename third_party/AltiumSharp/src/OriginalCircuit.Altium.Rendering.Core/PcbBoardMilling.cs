using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Altium.Rendering;

/// <summary>Through cuts from board and footprint primitives, in document coordinates.</summary>
public sealed record PcbBoardMilling(PcbTrack[] Tracks, PcbArc[] Arcs, PcbFill[] Fills, PcbRegion[] Regions)
{
    public bool IsEmpty => Tracks.Length + Arcs.Length + Fills.Length + Regions.Length == 0;

    public static PcbBoardMilling Read(PcbDocument board)
    {
        var parts = board.Components.OfType<PcbComponent>();
        return Select(board,
            board.Tracks.Concat(parts.SelectMany(p => p.Tracks)).OfType<PcbTrack>(),
            board.Arcs.Concat(parts.SelectMany(p => p.Arcs)).OfType<PcbArc>(),
            board.Fills.Concat(parts.SelectMany(p => p.Fills)).OfType<PcbFill>(),
            board.Regions.Concat(parts.SelectMany(p => p.Regions)).OfType<PcbRegion>());
    }

    internal static PcbBoardMilling Select(PcbDocument document, IEnumerable<PcbTrack> tracks,
        IEnumerable<PcbArc> arcs, IEnumerable<PcbFill> fills, IEnumerable<PcbRegion> regions)
    {
        var layers = MillingLayers(document);
        return new(
            layers.Count == 0 ? [] : tracks.Where(t => layers.Contains(t.Layer) && t.Width > Coord.Zero).Distinct().ToArray(),
            layers.Count == 0 ? [] : arcs.Where(a => layers.Contains(a.Layer) && a.Width > Coord.Zero && a.Radius > Coord.Zero).Distinct().ToArray(),
            layers.Count == 0 ? [] : fills.Where(f => layers.Contains(f.Layer)).Distinct().ToArray(),
            regions.Where(r => (r.IsBoardCutout == true || layers.Contains(r.Layer)) && r.Outline.Count >= 3).Distinct().ToArray());
    }

    // Mechanical layer ids designated for milling/routing (Board6 "LAYER{id}MECHKIND = RouteToolPath" or a
    // milling/rout kind). Geometry on these layers cuts through the board.
    private static HashSet<int> MillingLayers(PcbDocument document)
    {
        var layers = new HashSet<int>();
        if (document.BoardParameters is not { } bp) return layers;
        foreach (var (key, value) in bp)
        {
            if (!key.EndsWith("MECHKIND", StringComparison.OrdinalIgnoreCase)) continue;
            if (!(value.Contains("Rout", StringComparison.OrdinalIgnoreCase) ||
                  value.Contains("Mill", StringComparison.OrdinalIgnoreCase))) continue;
            // key forms like "LAYER64MECHKIND"; pull the plain layer id (the one matching primitive.Layer).
            var m = System.Text.RegularExpressions.Regex.Match(key, @"^LAYER(\d+)MECHKIND$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var id)) layers.Add(id);
        }
        return layers;
    }
}
