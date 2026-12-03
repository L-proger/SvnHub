using OriginalCircuit.Altium;
using OriginalCircuit.Altium.Connectivity;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Project;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;

namespace SvnHub.Web.Support;

// PCB shapes use board-centred millimetres (Y down). Sheet shapes use the sheet SVG's viewBox.
// Component ids are shared. Net ids belong to the originating document until joined by mapped pins.
internal static class AltiumConnectionIndex
{
    public const string ContentType = "application/vnd.svnhub.connections+json";

    private sealed record Shape(string Kind, string Id, int Component, int Net, double[] Points, double Width = 0,
        double Height = 0, double Angle = 0, int Layer = 0, int EndLayer = 0, string? Number = null,
        int[]? Pads = null, bool Round = false);
    private sealed record PartInfo(string Name, string? Footprint, string? Value);

    public static object Build(ProjectHierarchy hierarchy, byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var board = new PcbDocReader(new AltiumReaderOptions { ReadEmbeddedPayloads = false }).Read(stream, ct);
        return BuildIndex(hierarchy, board, ct);
    }

    public static object BuildDocument(string path, byte[] bytes, CancellationToken ct)
    {
        if (AltiumPreviewFileClassifier.GetKind(path) == AltiumPreviewKind.PcbDocument)
            return Build(ProjectHierarchy.Build(null, [], null, ct), bytes, ct);

        using var stream = new MemoryStream(bytes, writable: false);
        var sheet = new SchDocReader().Read(stream, ct);
        sheet.FileName = Path.GetFileName(path);
        sheet.FilePath = path;
        return BuildIndex(ProjectHierarchy.Build(null, [sheet], null, ct), null, ct);
    }

    private static object BuildIndex(ProjectHierarchy hierarchy, PcbDocument? board, CancellationToken ct)
    {
        var netlist = ProjectNetlistBuilder.Build(hierarchy, cancellationToken: ct);
        var components = board?.Components.Cast<PcbComponent>().ToArray() ?? [];
        var owners = components.Select(c =>
        {
            var byId = c.SourceUniqueId is { Length: > 0 } id
                ? hierarchy.FindComponentByUniqueIdPath("\\" + id.Replace('/', '\\').TrimStart('\\')) : null;
            var byName = hierarchy.FindComponents(c.SourceDesignator ?? "");
            return byId ?? (byName.Count == 1 ? byName[0] : null);
        }).ToArray();
        var matched = owners.Select((owner, index) => (owner, index)).Where(x => x.owner is not null)
            .GroupBy(x => x.owner!).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().index);
        // A PCB can store the part value as an owned comment text even when its overlay is hidden.
        var boardComments = board?.Texts.OfType<PcbText>()
            .Where(t => t.IsComment && t.ComponentIndex >= 0)
            .ToLookup(t => t.ComponentIndex, t => LiteralPartValue(t.Text));
        var parts = components.Select((c, i) => new PartInfo(c.SourceDesignator ?? owners[i]?.Designator ?? $"Component {i + 1}",
            c.Pattern ?? c.Name, LiteralPartValue(owners[i]?.Comment) ?? LiteralPartValue(c.Comment)
                ?? boardComments?[i].FirstOrDefault(v => v is not null)
                ?? LiteralPartValue(c.SourceLibReference) ?? LiteralPartValue(owners[i]?.Component.LibReference))).ToList();
        foreach (var owner in hierarchy.Components.Where(owner => !matched.ContainsKey(owner)))
        {
            matched.Add(owner, parts.Count);
            parts.Add(new PartInfo(owner.Designator, owner.Component.CurrentFootprint,
                LiteralPartValue(owner.Comment) ?? LiteralPartValue(owner.Component.LibReference)));
        }

        var pads = board?.Pads.Cast<PcbPad>().ToArray() ?? [];
        var (pcb, width, height, scale) = board is null
            ? (new List<Shape>(), 0, 0, 0d)
            : BuildBoardShapes(board, components, pads);
        var padNumbers = pads.Select((p, i) => (p, i)).ToLookup(x => (x.p.ComponentIndex, x.p.Designator?.ToUpperInvariant()));
        var pinGroups = netlist.Nets.SelectMany((n, i) => n.Pins.Select(p => (pin: p, net: i)))
            .Concat(netlist.UnconnectedPins.Select(p => (pin: p, net: -1))).ToLookup(x => (x.pin.SheetInstanceId, x.pin.Component));
        var wireNets = netlist.Nets.SelectMany((n, i) => n.SourcePrimitives.OfType<SchWire>().Select(w => (wire: w, net: i)))
            .ToLookup(x => x.wire, x => x.net);
        var links = new HashSet<(int Sch, int Pcb)>();
        var sheets = new List<object>();
        foreach (var sheet in hierarchy.Sheets)
        {
            ct.ThrowIfCancellationRequested();
            var transform = new CoordTransform { ScreenWidth = AltiumPreviewRenderer.DefaultWidth, ScreenHeight = AltiumPreviewRenderer.DefaultHeight };
            transform.AutoZoom(sheet.Document.SheetInfo.SheetRect, 0.96);
            double[] Screen(CoordPoint p)
            {
                var (x, y) = transform.WorldToScreen(p);
                return [x, y];
            }
            var shapes = new List<Shape>();
            var partIndices = sheet.Document.Components.Index().ToDictionary(x => x.Item, x => x.Index);
            foreach (var part in sheet.Parts)
            {
                var component = matched[part.Owner];
                var partIndex = partIndices[part.Component];
                var pinIndices = part.Component.Pins.Index().ToDictionary(x => x.Item, x => x.Index);
                var rect = part.Component.BodyBounds;
                shapes.Add(new Shape("component", $"component-{partIndex}", component, -1, [..Screen(rect.Min), ..Screen(rect.Max)]));
                var models = part.Component.Implementations.Where(m => string.Equals(m.ModelType, "PCBLIB", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.ModelName, parts[component].Footprint, StringComparison.OrdinalIgnoreCase)).ToArray();
                foreach (var (pin, net) in pinGroups[(sheet.Index, part.Component)])
                {
                    var maps = models.SelectMany(m => m.MapDefiners).Where(m =>
                        string.Equals(m.DesignatorInterface, pin.PinDesignator, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var numbers = maps.Length == 0 || maps.All(m => m.IsTrivial && m.DesignatorImplementations.Count == 0)
                        ? new[] { pin.PinDesignator } : maps.SelectMany(m => m.DesignatorImplementations);
                    var hits = numbers.SelectMany(n => padNumbers[(component, n.ToUpperInvariant())]).Select(x => x.i).Distinct().ToArray();
                    foreach (var i in hits)
                        if (net >= 0 && pcb[i].Net >= 0) links.Add((net, pcb[i].Net));
                    shapes.Add(new Shape("pin", $"pin-{partIndex}-{pinIndices[pin.Pin]}", component, net, pin.IsHidden ? [] : [..Screen(pin.Pin.Location), ..Screen(pin.Location)],
                        Width: 2, Number: pin.PinDesignator, Pads: hits));
                }
            }
            foreach (var (index, wire) in sheet.Document.Wires.OfType<SchWire>().Index())
            {
                var nets = wireNets[wire].Distinct().ToArray();
                if (nets.Length == 1)
                    shapes.Add(new Shape("wire", $"wire-{index}", -1, nets[0], wire.Vertices.SelectMany(Screen).ToArray(), Width: 2));
            }
            sheets.Add(new { path = sheet.DocumentKey, instance = sheet.IsMultiChannel ? sheet.HierarchicalPath : null, label = sheet.IsMultiChannel ? sheet.HierarchicalPath : sheet.FileName, shapes });
        }
        var pcbMultiplicity = links.ToLookup(l => l.Pcb);
        var schMultiplicity = links.ToLookup(l => l.Sch);
        return new
        {
            parts, pcb, sheets, pcbNets = board?.Nets.Select(n => n.Name) ?? [], schNets = netlist.Nets.Select(n => n.Name),
            links = links.Where(l => pcbMultiplicity[l.Pcb].Count() == 1 && schMultiplicity[l.Sch].Count() == 1)
                .Select(l => new[] { l.Sch, l.Pcb }),
            width, height, scale
        };
    }

    private static string? LiteralPartValue(string? text)
    {
        var value = text?.Trim();
        return string.IsNullOrEmpty(value) || value == "*" || value.StartsWith('=')
            || value.Equals(".Comment", StringComparison.OrdinalIgnoreCase) ? null : value;
    }

    private static (List<Shape> Shapes, int Width, int Height, double Scale) BuildBoardShapes(
        PcbDocument board, PcbComponent[] components, PcbPad[] pads)
    {
        var bounds = board.GetBoardBounds();
        if (bounds.Width <= Coord.Zero || bounds.Height <= Coord.Zero)
            throw new InvalidDataException("The board has no usable geometry.");
        var cx = (bounds.Min.X.ToMm() + bounds.Max.X.ToMm()) / 2;
        var cy = (bounds.Min.Y.ToMm() + bounds.Max.Y.ToMm()) / 2;
        double[] Point(CoordPoint p) => [p.X.ToMm() - cx, cy - p.Y.ToMm()];
        int Net(ushort index) => index < board.Nets.Count ? index : -1;
        var pcb = new List<Shape>();
        foreach (var (index, pad) in pads.Index())
        {
            var bottom = pad.Layer == 32;
            var size = bottom && pad.SizeBottom.X > Coord.Zero ? pad.SizeBottom : pad.SizeTop;
            pcb.Add(new Shape("pad", $"pad-{index}", pad.ComponentIndex, Net(pad.NetIndex), Point(pad.Location),
                size.X.ToMm(), size.Y.ToMm(), -pad.Rotation, pad.Layer, Number: pad.Designator,
                Round: (bottom ? pad.ShapeBottom : pad.ShapeTop) == PadShape.Round));
        }
        var componentPads = pads.ToLookup(p => p.ComponentIndex);
        for (var i = 0; i < components.Length; i++)
        {
            var rect = componentPads[i].Aggregate(CoordRect.Empty, (b, p) => b.Union(p.Bounds));
            if (rect.Width <= Coord.Zero || rect.Height <= Coord.Zero) rect = components[i].Bounds;
            double[] outline = rect.Width > Coord.Zero && rect.Height > Coord.Zero ? [..Point(rect.Min), ..Point(rect.Max)] : [];
            pcb.Add(new Shape("component", $"component-{i}", i, -1, outline, Layer: components[i].Layer));
        }
        foreach (var (index, track) in board.Tracks.Cast<PcbTrack>().Index().Where(x => x.Item.Layer is >= 1 and <= 32))
            pcb.Add(new Shape("track", $"track-{index}", track.ComponentIndex, Net(track.NetIndex), [..Point(track.Start), ..Point(track.End)],
                track.Width.ToMm(), Layer: track.Layer));
        foreach (var (index, arc) in board.Arcs.Cast<PcbArc>().Index().Where(x => x.Item.Layer is >= 1 and <= 32))
        {
            var center = Point(arc.Center);
            var sweep = (arc.EndAngle - arc.StartAngle) % 360;
            if (sweep <= 0) sweep += 360;
            int segments = (int)Math.Ceiling(sweep / 5);
            var points = new List<double>();
            for (int i = 0; i <= segments; i++)
            {
                var a = (arc.StartAngle + sweep * i / segments) * Math.PI / 180;
                points.Add(center[0] + arc.Radius.ToMm() * Math.Cos(a));
                points.Add(center[1] - arc.Radius.ToMm() * Math.Sin(a));
            }
            pcb.Add(new Shape("arc", $"arc-{index}", arc.ComponentIndex, Net(arc.NetIndex), points.ToArray(), arc.Width.ToMm(), Layer: arc.Layer));
        }
        foreach (var (index, via) in board.Vias.Cast<PcbVia>().Index())
            pcb.Add(new Shape("via", $"via-{index}", -1, Net(via.NetIndex), Point(via.Location), via.Diameter.ToMm(),
                via.Diameter.ToMm(), Layer: via.StartLayer, EndLayer: via.EndLayer, Round: true));

        var (width, height, margin) = PcbRealisticRenderer.FitOutput(bounds, AltiumPreviewRenderer.DefaultWidth,
            AltiumPreviewRenderer.DefaultHeight, PcbRealisticStyle.GreenEnig.CropToBoardBounds);
        return (pcb, width, height, margin * Math.Min(width / bounds.Width.ToMm(), height / bounds.Height.ToMm()));
    }
}
