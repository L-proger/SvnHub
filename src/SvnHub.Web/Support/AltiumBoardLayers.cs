using System.Runtime.CompilerServices;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using OriginalCircuit.Altium.Rendering.Svg;

namespace SvnHub.Web.Support;

internal sealed class AltiumBoardLayers
{
    internal sealed record Layer(int Id, string Name, string Group, string Color, bool Available,
        double X, double Y, double Width, double Height, double? Z);

    private static readonly ConditionalWeakTable<PcbDocument, AltiumBoardLayers> Catalogs = new();
    public static AltiumBoardLayers For(PcbDocument board) => Catalogs.GetValue(board, b => new(b));
    public IReadOnlyList<Layer> Layers { get; }
    private readonly Dictionary<int, CoordRect> _bounds = [];

    private AltiumBoardLayers(PcbDocument board)
    {
        var outline = board.GetBoardBounds();
        var names = new Dictionary<int, string>();
        var stack = board.GetStackup();
        foreach (var entry in board.LayerStack?.Layers ?? [])
            names[entry.Index] = entry.Name;
        foreach (var (key, name) in board.BoardParameters ?? [])
            if (key.StartsWith("LAYER", StringComparison.OrdinalIgnoreCase) && key.EndsWith("NAME", StringComparison.OrdinalIgnoreCase)
                && key.Length > 9 && int.TryParse(key.AsSpan(5, key.Length - 9), out var id) && id > 0)
                names[id] = name;

        // The cache includes layers beyond the classic 82, including editor and extended mechanical layers.
        var parameters = board.BoardParameters;
        foreach (var (key, value) in parameters ?? [])
        {
            if (!key.EndsWith("LAYERID", StringComparison.OrdinalIgnoreCase)
                || !(key.StartsWith("V9_CACHE_LAYER") || key.StartsWith("LAYER_V8_") || key.StartsWith("LAYERV7_"))
                || !int.TryParse(value, out var packed) || packed <= 0) continue;
            if (parameters!.TryGetValue(key[..^7] + "NAME", out var name))
                names[PcbStackup.DecodeLayerId(packed)] = name;
        }
        foreach (var entry in stack?.Layers ?? [])
            if (entry.Layer is int id) names[id] = entry.Name;

        void Add(int id, CoordRect box)
        {
            if (id > 0) _bounds[id] = _bounds.GetValueOrDefault(id, outline).Union(box);
        }
        foreach (var t in board.Tracks.OfType<PcbTrack>()) Add(t.ArtworkLayer, t.Bounds);
        foreach (var a in board.Arcs.OfType<PcbArc>()) Add(a.ArtworkLayer, a.Bounds);
        foreach (var r in board.Regions.OfType<PcbRegion>()) Add(r.ArtworkLayer, r.Bounds);
        foreach (var f in board.Fills.OfType<PcbFill>()) Add(f.ArtworkLayer, f.Bounds);
        foreach (var t in board.Texts.OfType<PcbText>()) Add(t.ArtworkLayer, t.Bounds);
        foreach (var b in board.ComponentBodies.OfType<PcbComponentBody>()) Add(b.ArtworkLayer, b.Bounds);
        foreach (var p in board.Pads.OfType<PcbPad>())
        {
            Add(p.ArtworkLayer, p.Bounds);
            if (names.ContainsKey(0x01030018) && p.Layer is 1 or 74) Add(0x01030018, p.Bounds);
            if (names.ContainsKey(0x01030019) && p.Layer is 32 or 74) Add(0x01030019, p.Bounds);
            if (p.Layer == 1 || p.IsTopPasteEnabled) Add(35, p.Bounds);
            if (p.Layer == 32 || p.IsBottomPasteEnabled) Add(36, p.Bounds);
            if (p.HoleSize > Coord.Zero) Add(81, p.Bounds);
        }
        foreach (var v in board.Vias.OfType<PcbVia>())
        {
            Add(74, v.Bounds);
            if (v.HoleSize > Coord.Zero) Add(82, v.Bounds);
        }
        if (_bounds.ContainsKey(81) || _bounds.ContainsKey(82))
            foreach (int id in new[] { 55, 73 }) Add(id, outline);

        var ids = names.Keys.Union(_bounds.Keys).Union([1, 32, 33, 34, 37, 38]).Order();
        Layers = ids.Select(id =>
        {
            var physical = stack?.ForLayer(id);
            var box = _bounds.GetValueOrDefault(id, outline);
            string group = id switch
            {
                1 or 32 or 33 or 34 or 37 or 38 => "Surface",
                >= 2 and <= 31 => "Internal copper",
                >= 39 and <= 54 => "Internal plane artwork",
                >= 0x01040000 and < 0x01050000 => "Dielectrics",
                >= 57 and <= 72 or >= 0x01020011 and < 0x01030000 => "Mechanical",
                35 or 36 or 55 or 56 or 73 or 74 or 81 or 82 or 0x01030018 or 0x01030019 => "Fabrication",
                _ => "Other"
            };
            bool active = (physical != null && (physical.Kind == PcbStackupLayerKind.Dielectric || PcbLayerGroups.IsCopper(id))) || _bounds.ContainsKey(id) || group == "Surface" ||
                (PcbLayerGroups.IsMidCopper(id) && int.TryParse(board.BoardParameters?.GetValueOrDefault($"LAYER{id}PREV"), out int prev) && prev > 0);
            string fallback = id switch { 1 => "Top Layer", 32 => "Bottom Layer", 33 => "Top Overlay", 34 => "Bottom Overlay",
                37 => "Top Solder", 38 => "Bottom Solder", 35 => "Top Paste", 36 => "Bottom Paste", 74 => "Multi-Layer", _ => $"Layer {id}" };
            return new Layer(id, names.GetValueOrDefault(id, fallback), group, $"#{LayerColors.GetColor(id) & 0xffffff:x6}", active,
                box.Center.X.ToMm() - outline.Center.X.ToMm(), box.Center.Y.ToMm() - outline.Center.Y.ToMm(),
                box.Width.ToMm(), box.Height.ToMm(), physical?.CenterZMm);
        }).ToArray();
    }

    public string Render(PcbDocument board, Layer layer, CancellationToken ct)
    {
        var bounds = _bounds.GetValueOrDefault(layer.Id, board.GetBoardBounds());
        using var layout = new AltiumPcbTrueTypeLayout(board);
        return new SvgRenderer { PcbTextLayout = layout.Layout }.RenderInspectionLayer(board, layer.Id, bounds, ct);
    }
}
