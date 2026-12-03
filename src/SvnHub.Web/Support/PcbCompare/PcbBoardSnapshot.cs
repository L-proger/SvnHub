using System.Globalization;
using System.Text;
using OriginalCircuit.Altium;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

public sealed record PcbPlacement(string Id, string Designator, string Footprint, double X, double Y,
    double Rotation, bool Bottom, string Drawing)
{
    public string SilkDrawing { get; init; } = "";
    public string Side => Bottom ? "Bottom" : "Top";
    public int CopperLayer => Bottom ? 32 : 1;
    public string OwnerKey => Id.Length > 0 ? "id/" + Id : "ref/" + Designator;
    public string Label => Designator.Length > 0 ? Designator : Footprint.Length > 0 ? Footprint : "Unnamed component";
}

// Each revision is decoded once. All comparison layers use absolute board coordinates in mm.
public sealed record PcbBoardSnapshot(IReadOnlyList<CoordPoint> Outline, IReadOnlyList<PcbPlacement> Placements)
{
    internal PcbRoutingSnapshot Routing { get; init; } = new();
    internal PcbCopperSurface Surface { get; init; } = new();
    internal static PcbDocument Decode(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var board = new PcbDocReader(new AltiumReaderOptions { ReadEmbeddedPayloads = false }).Read(stream, ct);
        if (board.BoardParameters == null && board.FileGuid == null && board.Components.Count == 0)
            throw new InvalidDataException("Missing PCB document data.");
        return board;
    }
    internal static PcbBoardSnapshot Create(PcbDocument board, CancellationToken ct)
    {
        var silk = board.Tracks.OfType<PcbTrack>().Where(t => t.ComponentIndex >= 0 && t.Layer is 33 or 34)
            .ToLookup(t => t.ComponentIndex);
        var arcs = board.Arcs.OfType<PcbArc>().Where(a => a.ComponentIndex >= 0 && a.Layer is 33 or 34)
            .ToLookup(a => a.ComponentIndex);
        var designators = board.Texts.OfType<PcbText>().Where(t => t.IsDesignator && !string.IsNullOrWhiteSpace(t.Text)
            && !t.Text.StartsWith('.') && t.Text.Trim() is not ("*" or "?")).ToLookup(t => t.ComponentIndex, t => t.Text.Trim());
        var parts = new List<PcbPlacement>(board.Components.Count);
        foreach (var (index, component) in board.Components.OfType<PcbComponent>().Index())
        {
            ct.ThrowIfCancellationRequested();
            var rotation = component.Rotation;
            if (!double.IsFinite(rotation)) throw new InvalidDataException("Invalid component rotation.");
            rotation %= 360;
            if (rotation < 0) rotation += 360;
            var name = designators[index].FirstOrDefault() ?? component.SourceDesignator?.Trim() ?? "";
            var bottom = component.Layer == 32 || (component.Layer != 1 && component.FlippedOnLayer);
            var silkDrawing = DrawSilk(silk[index], arcs[index]);
            parts.Add(new PcbPlacement(component.UniqueId?.Trim() ?? "", name, (component.Pattern ?? component.Name).Trim(),
                component.X.ToMm(), component.Y.ToMm(), rotation, bottom, Draw(component, silkDrawing, bottom, rotation)) { SilkDrawing = silkDrawing });
        }
        var routing = PcbRoutingSnapshot.Read(board, parts, ct);
        return new(board.GetBoardOutline(), parts) { Routing = routing, Surface = PcbCopperSurface.Read(board, parts, routing.Layers, ct) };
    }

    // SVG's Y axis points down. Only drawing coordinates are reflected; reported deltas stay in PCB coordinates.
    private static string Point(double x, double y) => string.Create(CultureInfo.InvariantCulture, $"{x:0.######},{-y:0.######}");

    private static string DrawSilk(IEnumerable<PcbTrack> silk, IEnumerable<PcbArc> arcs)
    {
        var drawing = new StringBuilder();
        foreach (var t in silk)
            drawing.Append('M').Append(Point(t.Start.X.ToMm(), t.Start.Y.ToMm()))
                .Append('L').Append(Point(t.End.X.ToMm(), t.End.Y.ToMm()));
        foreach (var arc in arcs) drawing.Append(PcbCopperSurface.Arc(arc));
        return drawing.ToString();
    }

    private static string Draw(PcbComponent component, string silk, bool bottom, double rotation)
    {
        var drawing = new StringBuilder(silk);
        foreach (var pad in component.Pads.OfType<PcbPad>())
            drawing.Append(PcbCopperSurface.Pad(pad, bottom ? 32 : 1));
        var x = component.X.ToMm();
        var y = component.Y.ToMm();
        var (dy, dx) = Math.SinCos(rotation * Math.PI / 180);
        return drawing.Append('M').Append(Point(x - dy * .3, y + dx * .3)).Append('L').Append(Point(x, y))
            .Append('L').Append(Point(x + dx * .8, y + dy * .8)).ToString();
    }
}
