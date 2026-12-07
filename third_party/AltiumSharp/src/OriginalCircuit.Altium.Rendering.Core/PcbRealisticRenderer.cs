using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using PadShape = OriginalCircuit.Altium.Models.Pcb.PadShape;
using PadHoleType = OriginalCircuit.Altium.Models.Pcb.PadHoleType;

namespace OriginalCircuit.Altium.Rendering;

/// <summary>
/// Renders a <see cref="PcbDocument"/> to an <see cref="IRenderContext"/> as a photorealistic 2D board
/// (a fab-house / gerber-viewer look), as opposed to the Altium-editor view produced by
/// <see cref="PcbComponentRenderer"/>. It composites by physical stack — substrate, copper, a translucent
/// inverse solder mask, surface finish on exposed copper, silkscreen, then drilled holes — so a single
/// top or bottom side reads like a real manufactured board. Colours come from a <see cref="PcbRealisticStyle"/>.
/// </summary>
/// <remarks>
/// PCB-only: there is no footprint (<c>PcbComponent</c>) or schematic path. Works against any
/// <see cref="IRenderContext"/> backend (so the same engine drives both PNG/JPEG and SVG output).
/// <para>
/// The solder mask is synthesized: Altium stores no mask polarity, so the mask sheet is the board outline
/// minus an <em>opening</em> grown from each non-tented pad/via copper shape. Mask openings whose expansion
/// is rule-driven use <see cref="PcbRealisticStyle.DefaultSolderMaskExpansion"/> (per-object manual
/// expansion is honoured exactly); resolving the actual Altium design rule is a deliberate v1 simplification.
/// </para>
/// </remarks>
public sealed class PcbRealisticRenderer
{
    /// <summary>Optional outline painter. The context is already at the rotated, mirrored text origin.</summary>
    public Action<PcbText, uint>? PaintTrueType { get; init; }

    /// <summary>The output backend composites finished drill apertures separately.</summary>
    public bool ExternalDrills { get; init; }
    public PcbBoardMilling? Milling { get; init; }
    private readonly CoordTransform _transform;
    private readonly PcbRealisticStyle _style;
    private readonly uint _backgroundArgb;

    // Per-corner samples when tessellating rounded shapes into fill contours.
    private const int ArcSteps = 8;
    private const int CircleSteps = 40;
    // Segments per 180° round end cap when stroking a solder-mask-layer track/arc into an opening contour.
    private const int CapSteps = 16;
    /// <summary>
    /// Creates a renderer that maps world coordinates with <paramref name="transform"/> and paints with
    /// <paramref name="style"/>. <paramref name="backgroundArgb"/> is the page background, painted into
    /// milled cut-outs (mechanical "RouteToolPath" geometry) so they read as removed board.
    /// </summary>
    public PcbRealisticRenderer(CoordTransform transform, PcbRealisticStyle style, uint backgroundArgb = 0xFF000000)
    {
        _transform = transform ?? throw new ArgumentNullException(nameof(transform));
        _style = style ?? throw new ArgumentNullException(nameof(style));
        _backgroundArgb = backgroundArgb;
    }

    /// <summary>
    /// Computes the output image size and AutoZoom margin for a board render. When
    /// <paramref name="cropToBounds"/> is set and the board bounds are non-degenerate, the size is the
    /// board's aspect ratio fitted within the requested width/height and the margin is 1.0, so the rendered
    /// board fills the image with no surrounding letterbox (the image is the board's bounding box).
    /// Otherwise the requested size and the default 5% fit margin are returned.
    /// </summary>
    public static (int Width, int Height, double Margin) FitOutput(
        CoordRect bounds, int requestedWidth, int requestedHeight, bool cropToBounds)
    {
        double bw = bounds.Width.ToRaw(), bh = bounds.Height.ToRaw();
        if (!cropToBounds || bw <= 0 || bh <= 0)
            return (requestedWidth, requestedHeight, 0.95);

        double aspect = bw / bh;
        int w, h;
        if (requestedWidth / (double)requestedHeight > aspect)
        {
            h = requestedHeight;
            w = Math.Max(1, (int)Math.Round(requestedHeight * aspect));
        }
        else
        {
            w = requestedWidth;
            h = Math.Max(1, (int)Math.Round(requestedWidth / aspect));
        }
        return (w, h, 1.0);
    }

    /// <summary>
    /// Resolves the solder-mask opening expansion for a pad/via copper shape from its expansion mode:
    /// <c>0</c> = none (opening == copper), <c>2</c> = the object's manual expansion, anything else
    /// (the Altium default <c>1</c> = From-Rule) = <paramref name="defaultExpansion"/>.
    /// </summary>
    public static Coord EffectiveSolderMaskExpansion(int mode, Coord manual, Coord defaultExpansion) => mode switch
    {
        0 => Coord.Zero,
        2 => manual,
        _ => defaultExpansion,
    };

    // Resolves the From-Rule solder-mask expansion for a pad/via from the document's SolderMaskExpansion
    // design rules. A via prefers a via-scoped rule (e.g. SCOPE1=IsVia); a pad uses the most general
    // non-via rule. Falls back to the style's default when no rule is present.
    private Coord ResolveSolderMaskRuleExpansion(PcbDocument document, bool forVia)
    {
        var rules = document.Rules.OfType<PcbSolderMaskExpansionRule>().Where(r => r.Enabled).ToList();
        if (rules.Count == 0) return _style.DefaultSolderMaskExpansion;

        static bool MentionsVia(PcbSolderMaskExpansionRule r) =>
            (r.Scope1Expression?.Contains("Via", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (r.Scope2Expression?.Contains("Via", StringComparison.OrdinalIgnoreCase) ?? false);

        PcbSolderMaskExpansionRule? pick = forVia
            ? rules.Where(MentionsVia).OrderBy(r => r.Priority).FirstOrDefault()
            : null;
        pick ??= rules.Where(r => !MentionsVia(r)).OrderBy(r => r.Priority).FirstOrDefault();
        pick ??= rules.OrderBy(r => r.Priority).FirstOrDefault();
        return pick?.Expansion ?? _style.DefaultSolderMaskExpansion;
    }

    /// <summary>Renders the board into <paramref name="context"/> using the configured style.</summary>
    public void Render(PcbDocument document, IRenderContext context)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(context);

        bool bottom = _style.ViewSide == PcbViewSide.Bottom;
        int copperLayer = bottom ? 32 : 1;
        int silkLayer = bottom ? 34 : 33;
        int solderLayer = bottom ? 38 : 37; // solder-mask layer: objects on it mean "mask removed"
        int sideSignalLayer = bottom ? 32 : 1;

        var substrateArgb = ColorHelper.EdaColorToArgb(_style.SubstrateColor);
        var copperArgb = ColorHelper.EdaColorToArgb(_style.CopperColor);
        var maskArgb = ColorHelper.EdaColorToArgb(_style.SolderMaskColor);
        var maskOpaqueArgb = maskArgb | 0xFF000000u; // knockout colour for inverted silk text (the board shows through)
        var silkArgb = ColorHelper.EdaColorToArgb(_style.SilkscreenColor);
        var finishArgb = ColorHelper.EdaColorToArgb(_style.FinishColor);
        var holeArgb = ColorHelper.EdaColorToArgb(_style.HoleColor);

        // Bottom view: mirror about the canvas centre so the board reads as if physically flipped over.
        if (bottom) { context.SaveState(); ApplyHorizontalFlip(context); }

        var collected = Collect(document, sideSignalLayer);
        var outline = MapOutline(document.GetBoardOutline());
        var padRuleExp = ResolveSolderMaskRuleExpansion(document, forVia: false);
        var viaRuleExp = ResolveSolderMaskRuleExpansion(document, forVia: true);
        var metal = CollectMetal(collected, bottom, sideSignalLayer, padRuleExp, viaRuleExp);

        // Plated-copper colour: exposed copper reads as the surface finish (or bare copper when finish is
        // disabled). The whole copper layer is drawn in this colour; the mask then tints whatever it covers.
        uint copperShownArgb = _style.ShowSurfaceFinish ? finishArgb : copperArgb;

        // Optionally clip the whole stack to the board outline so overhanging silk/copper/text outside the
        // manufactured board area is trimmed. Needs a real outline; a board with none is left unclipped.
        // The substrate already fills only the outline, so clipping mainly trims the silk/copper overhang.
        bool clip = _style.ClipToBoardOutline && outline is not null;
        if (clip)
        {
            context.SaveState();
            context.SetClipPath(new[] { outline.Value });
        }

        // The renderer composites by physical layer, each emitted as a named group ("substrate", "copper",
        // "soldermask", "silkscreen", "drills") so a vector (SVG) export can toggle/style them individually.

        // Layer 1 ── Substrate (bare laminate). Non-zero winding fill: a real board outline is often a
        //            non-simple polygon (tessellated arcs, slots) that an even-odd fill would cancel.
        context.BeginGroup("board-artwork");
        context.BeginGroup("substrate");
        var paintSubstrate = context.DrawReusableGroup(() => RenderSubstrate(context, outline, substrateArgb));
        context.EndGroup();

        // Layer 2 ── Copper (plated). Every copper feature on this side. Where the mask doesn't cover it,
        //            it shows as exposed plating; where the mask covers it, the translucent mask tints it.
        context.BeginGroup("copper");
        var paintCopper = context.DrawReusableGroup(() =>
            DrawCopperLayer(context, collected, metal, copperLayer, copperShownArgb, substrateArgb));
        // A via has an annulus at this surface. Its bore interrupts even a solid copper pour.
        // Painting it before the mask retains the mask tint in 2D and the copper edge in the 3D finish map.
        if (_style.ShowDrillHoles && _style.ShowSolderMask && outline is not null)
            foreach (var via in collected.Vias) DrawViaHole(context, via, holeArgb);
        context.EndGroup();

        // Layer 3 ── Solder mask: a SOLID translucent sheet over the whole board, then the openings are
        //            re-vealed by re-drawing the un-masked stack (substrate + copper) clipped to the UNION
        //            of the openings. Using a union clip (not an even-odd hole fill) means overlapping
        //            openings — e.g. a pad's mask expansion overlapping a solder-mask-layer clearance — do
        //            NOT cancel ("double negative") and leave the mask filled in the overlap. The sheet is
        //            translucent, so mask over copper still composites darker than mask over laminate.
        //            Openings = non-tented pad/via expansions + the negative geometry on the solder-mask
        //            layer (37/38), e.g. the clearance ring around the board outline.
        if (_style.ShowSolderMask && outline is not null)
        {
            context.BeginGroup("soldermask");
            context.FillPolygon(outline.Value.X, outline.Value.Y, maskArgb); // solid translucent sheet

            var openings = CollectOpenings(collected, metal, solderLayer);
            if (openings.Count > 0)
            {
                context.SaveState();
                context.SetClipPath(openings, metal.Where(m => m.HasOpening).Select(m => m.OpeningArcSteps).ToArray());
                paintSubstrate();
                context.BeginGroup("exposed-copper");
                paintCopper();
                context.EndGroup();
                context.RestoreState();
            }
            context.EndGroup();
        }

        // Layer 4 ── Silkscreen, printed over the mask.
        if (_style.ShowSilkscreen)
        {
            context.BeginGroup("silkscreen");
            foreach (var t in collected.Tracks) if (t.Layer == silkLayer) DrawTrack(context, t, silkArgb);
            foreach (var a in collected.Arcs) if (a.Layer == silkLayer) DrawArc(context, a, silkArgb);
            foreach (var f in collected.Fills) if (f.Layer == silkLayer) DrawFill(context, f, silkArgb);
            foreach (var r in collected.Regions) if (r.Layer == silkLayer) DrawRegion(context, r, silkArgb);
            foreach (var (text, owner) in collected.Texts)
                if (text.Layer == silkLayer && IsTextVisible(text, owner)) DrawText(context, text, silkArgb, maskOpaqueArgb);
            context.EndGroup();
        }

        // Layer 5 ── Drill openings visible from this side.
        if (_style.ShowDrillHoles && !ExternalDrills)
        {
            context.BeginGroup("drills");
            foreach (var pad in collected.Pads) DrawPadHole(context, pad, holeArgb);
            foreach (var via in collected.Vias) DrawViaHole(context, via, holeArgb);
            context.EndGroup();
        }

        context.EndGroup(); // board-artwork: the selection can dim the board independently of the background.

        // Layer 6 ── Cut-outs / slots remove board material, so they are painted in the page background to
        //            read as a hole right through the board. Two sources contribute: geometry on a
        //            mechanical milling ("RouteToolPath") layer, and any region flagged as a board cut-out
        //            (the ISBOARDCUTOUT key) — these mark a void in the board shape, live on a mechanical
        //            layer, and are otherwise drawn by no other pass. (A Cutout-kind region on a copper
        //            layer is only a void in a pour, not a hole through the board, so it is not included.)
        var milling = Milling ?? PcbBoardMilling.Select(document, collected.Tracks, collected.Arcs, collected.Fills, collected.Regions);
        if (!milling.IsEmpty)
        {
            context.BeginGroup("cutouts");
            DrawMilling(context, milling);
            context.EndGroup();
        }

        if (clip) context.RestoreState();
        if (bottom) context.RestoreState();
    }

    private void DrawMilling(IRenderContext context, PcbBoardMilling milling)
    {
        foreach (var t in milling.Tracks) DrawTrack(context, t, _backgroundArgb);
        foreach (var a in milling.Arcs) DrawArc(context, a, _backgroundArgb);
        foreach (var f in milling.Fills) DrawFill(context, f, _backgroundArgb);
        foreach (var r in milling.Regions) DrawRegion(context, r, _backgroundArgb);
    }

    // Draws every copper feature on the side (tracks/arcs/fills/regions + text + pad/via metal) in one
    // colour. Used for the copper layer and, clipped to the openings, to re-veal exposed copper through
    // the mask. <paramref name="knockoutColor"/> shows through inverted copper text (bare laminate).
    private void DrawCopperLayer(IRenderContext context, Collected collected, List<MetalFeature> metal,
        int copperLayer, uint color, uint knockoutColor)
    {
        DrawLayerPrimitives(context, collected, copperLayer, color, knockoutColor, true);
        foreach (var m in metal) context.FillRoundedContour(m.CopperXs, m.CopperYs, color, m.CopperArcSteps);
    }

    private void DrawLayerPrimitives(IRenderContext context, Collected collected, int layer,
        uint color, uint knockoutColor, bool physicalCopper)
    {
        foreach (var t in collected.Tracks) if (t.ArtworkLayer == layer) DrawTrack(context, t, color);
        foreach (var a in collected.Arcs) if (a.ArtworkLayer == layer) DrawArc(context, a, color);
        foreach (var f in collected.Fills) if (f.ArtworkLayer == layer) DrawFill(context, f, color);
        // Skip keepout/cutout regions: they mark the ABSENCE of copper (e.g. the keepout around a fiducial
        // pad). Drawing them as copper would fill the area — leaving laminate to show through instead.
        foreach (var r in collected.Regions)
            if (r.ArtworkLayer == layer && (!physicalCopper || (!r.IsKeepout && r.Kind != 1))) DrawRegion(context, r, color);
        foreach (var (text, owner) in collected.Texts)
            if (text.ArtworkLayer == layer && IsTextVisible(text, owner)) DrawText(context, text, color, knockoutColor);
    }

    /// <summary>Draw one document layer in top-view coordinates for the layer inspector.</summary>
    public void RenderInspectionLayer(PcbDocument board, IRenderContext context, int layer, uint color)
    {
        if (layer is 37 or 38)
        {
            var openings = GetMaskOpenings(board, layer == 38);
            if (openings.Count > 0)
            {
                context.SaveState();
                context.SetClipPath(openings);
                context.FillRectangle(0, 0, _transform.ScreenWidth, _transform.ScreenHeight, color);
                context.RestoreState();
            }
            return;
        }
        var collected = Collect(board, null);
        var stack = board.GetStackup();
        var slice = stack?.ForLayer(layer);
        bool Intersects(PcbVia via)
        {
            if (slice != null && stack?.ForLayer(via.StartLayer) is { } start && stack.ForLayer(via.EndLayer) is { } end)
                return slice.CenterZMm >= Math.Min(start.CenterZMm, end.CenterZMm) && slice.CenterZMm <= Math.Max(start.CenterZMm, end.CenterZMm);
            return layer >= Math.Min(via.StartLayer, via.EndLayer) && layer <= Math.Max(via.StartLayer, via.EndLayer);
        }
        if (slice?.Kind == PcbStackupLayerKind.Dielectric)
        {
            if (MapOutline(board.GetBoardOutline()) is { } outline) context.FillPolygon(outline.X, outline.Y, color);
            DrawMilling(context, PcbBoardMilling.Select(board, collected.Tracks, collected.Arcs, collected.Fills, collected.Regions));
            foreach (var pad in collected.Pads) DrawPadHole(context, pad, _backgroundArgb);
            foreach (var via in collected.Vias.Where(Intersects)) DrawViaHole(context, via, _backgroundArgb);
            return;
        }
        DrawLayerPrimitives(context, collected, layer, color, _backgroundArgb, PcbLayerGroups.IsCopper(layer));
        bool paste = PcbLayerGroups.IsPaste(layer), padMaster = layer is 0x01030018 or 0x01030019;
        bool outerCopper = layer is 1 or 32;
        bool bottom = layer is 32 or 36 or 0x01030019;
        var pasteExpansion = paste ? board.Rules.OfType<PcbPasteMaskExpansionRule>()
            .Where(r => r.Enabled).OrderBy(r => r.Priority).FirstOrDefault()?.Expansion ?? Coord.Zero : Coord.Zero;
        foreach (var pad in collected.Pads)
        {
            if (layer is 55 or 73 or 81) { DrawPadHole(context, pad, color); continue; }
            bool internalPad = PcbLayerGroups.IsMidCopper(layer) && pad.Layer == 74 && pad.IsPlated;
            if (paste)
            {
                if (pad.Layer != (bottom ? 32 : 1) && !(bottom ? pad.IsBottomPasteEnabled : pad.IsTopPasteEnabled)) continue;
            }
            else if (padMaster || outerCopper)
            {
                if (pad.Layer != 74 && pad.Layer != (bottom ? 32 : 1)) continue;
            }
            else if (!internalPad && pad.ArtworkLayer != layer) continue;
            var size = internalPad ? pad.SizeMiddle : bottom ? pad.SizeBottom : pad.SizeTop;
            var shape = internalPad ? pad.ShapeMiddle : bottom ? pad.ShapeBottom : pad.ShapeTop;
            var sx = size.X;
            var sy = size.Y;
            if (internalPad && pad.Mode == 2 && layer - 2 < pad.LayerXSizes.Length)
            {
                var index = layer - 2;
                if (pad.LayerXSizes[index] > 0) sx = Coord.FromRaw(pad.LayerXSizes[index]);
                if (pad.LayerYSizes[index] > 0) sy = Coord.FromRaw(pad.LayerYSizes[index]);
                if (pad.InternalLayerShapes[index] != 0) shape = (PadShape)pad.InternalLayerShapes[index];
            }
            var expansion = paste ? EffectiveSolderMaskExpansion(pad.PasteMaskExpansionMode, pad.PasteMaskExpansion, pasteExpansion) : Coord.Zero;
            var outline = PadContour(pad.Location, sx, sy, shape, pad.GetCornerRadiusPercentage(bottom ? 32 : internalPad ? layer : 1),
                expansion, pad.Rotation, out var steps);
            if (outline.X.Length >= 3) context.FillRoundedContour(outline.X, outline.Y, color, steps);
        }
        foreach (var via in collected.Vias)
        {
            if (layer is 55 or 73 or 82) { DrawViaHole(context, via, color); continue; }
            if (layer != 74 && !(PcbLayerGroups.IsCopper(layer) && Intersects(via))) continue;
            var diameter = layer is >= 1 and <= 32 && via.Diameters[layer - 1] > Coord.Zero
                ? via.Diameters[layer - 1] : via.Diameter;
            var (x, y) = _transform.WorldToScreen(via.Location);
            double radius = _transform.ScaleValue(diameter) / 2;
            context.FillEllipse(x, y, radius, radius, color);
        }
        foreach (var body in board.ComponentBodies.OfType<PcbComponentBody>())
            if (body.ArtworkLayer == layer && body.Outline.Count >= 3)
            {
                var contour = MapContour(body.Outline);
                context.FillPolygon(contour.X, contour.Y, color);
            }
        if (PcbLayerGroups.IsCopper(layer) || layer == 74 || padMaster)
        {
            foreach (var pad in collected.Pads.Where(p => p.Layer == 74)) DrawPadHole(context, pad, _backgroundArgb);
            foreach (var via in collected.Vias)
                if (layer == 74 || (!padMaster && Intersects(via)))
                    DrawViaHole(context, via, _backgroundArgb);
        }
    }

    /// <summary>Finished mask apertures in the renderer's coordinates, before the bottom-view mirror.</summary>
    public List<(double[] X, double[] Y)> GetMaskOpenings(PcbDocument document)
        => GetMaskOpenings(document, _style.ViewSide == PcbViewSide.Bottom);

    private List<(double[] X, double[] Y)> GetMaskOpenings(PcbDocument document, bool bottom)
    {
        int layer = bottom ? 32 : 1;
        var collected = Collect(document, layer);
        var metal = CollectMetal(collected, bottom, layer, ResolveSolderMaskRuleExpansion(document, false),
            ResolveSolderMaskRuleExpansion(document, true));
        return CollectOpenings(collected, metal, bottom ? 38 : 37);
    }

    // All mask openings (screen space) for this side: non-tented pad/via expansions plus the negative
    // geometry on the solder-mask layer. Normalized to a consistent winding so the non-zero clip unions
    // overlapping openings instead of cancelling them.
    private List<(double[] X, double[] Y)> CollectOpenings(Collected collected, List<MetalFeature> metal, int solderLayer)
    {
        var openings = new List<(double[] X, double[] Y)>();
        foreach (var m in metal) if (m.HasOpening) openings.Add((m.OpeningXs, m.OpeningYs));
        AddSolderLayerOpenings(collected, solderLayer, openings);
        for (int i = 0; i < openings.Count; i++) openings[i] = NormalizeWinding(openings[i]);
        foreach (var region in collected.Regions)
            if (region.Layer == solderLayer && region.Outline.Count >= 3 && region.Holes is not null)
                foreach (var hole in region.Holes)
                {
                    if (hole.Count < 3) continue;
                    var contour = NormalizeWinding(MapContour(hole));
                    Array.Reverse(contour.X);
                    Array.Reverse(contour.Y);
                    openings.Add(contour);
                }
        return openings;
    }

    // Ensures a contour winds in a consistent (positive shoelace) orientation, so a non-zero-winding clip
    // built from many contours unions them (overlaps stay covered) rather than subtracting on overlap.
    private static (double[] X, double[] Y) NormalizeWinding((double[] X, double[] Y) c)
    {
        var (xs, ys) = c;
        int n = xs.Length;
        if (n < 3) return c;
        double area2 = 0;
        for (int i = 0, j = n - 1; i < n; j = i++)
            area2 += (xs[j] - xs[i]) * (ys[j] + ys[i]);
        if (area2 >= 0) return c;
        var rx = new double[n];
        var ry = new double[n];
        for (int i = 0; i < n; i++) { rx[i] = xs[n - 1 - i]; ry[i] = ys[n - 1 - i]; }
        return (rx, ry);
    }

    // Adds the negative geometry on the solder-mask layer (tracks/arcs/fills/regions) as opening contours
    // (screen space), so the mask sheet is knocked back wherever the designer removed mask.
    private void AddSolderLayerOpenings(Collected c, int solderLayer, List<(double[] X, double[] Y)> contours)
    {
        foreach (var t in c.Tracks)
            if (t.Layer == solderLayer && t.Width > Coord.Zero)
            {
                var (x1, y1) = _transform.WorldToScreen(t.Start.X, t.Start.Y);
                var (x2, y2) = _transform.WorldToScreen(t.End.X, t.End.Y);
                contours.Add(StrokePolyline(new[] { (x1, y1), (x2, y2) }, _transform.ScaleValue(t.Width) / 2.0));
            }
        foreach (var a in c.Arcs)
            if (a.Layer == solderLayer && a.Width > Coord.Zero)
                contours.Add(StrokePolyline(SampleArcScreen(a), _transform.ScaleValue(a.Width) / 2.0));
        foreach (var f in c.Fills)
            if (f.Layer == solderLayer)
                contours.Add(FillRectScreen(f));
        foreach (var r in c.Regions)
            if (r.Layer == solderLayer && r.Outline.Count >= 3)
                contours.Add(MapContour(r.Outline));
        // A 2-D barcode (Data Matrix / QR) on the solder-mask layer removes mask over its foreground region,
        // revealing the copper/finish beneath. For an inverted symbol (the Coherent Digitiser's) the foreground
        // is the field around the dark modules, so the opening is a gold square with the data modules left masked.
        foreach (var (text, _) in c.Texts)
            if (text.Layer == solderLayer)
            {
                var barcode = PcbBarcodeGeometry.TryBuild(text);
                if (barcode is not null)
                    foreach (var quad in barcode.Foreground)
                        contours.Add(MapContour(quad));
            }
    }

    // ── Collection ──────────────────────────────────────────────────

    private sealed class Collected
    {
        public readonly List<PcbTrack> Tracks = new();
        public readonly List<PcbArc> Arcs = new();
        public readonly List<PcbFill> Fills = new();
        public readonly List<PcbRegion> Regions = new();
        public readonly List<PcbPad> Pads = new();
        public readonly List<PcbVia> Vias = new();
        public readonly List<(PcbText Text, PcbComponent? Owner)> Texts = new();
    }

    // Flattens the document's own primitives plus every component's children, de-duplicated by reference.
    // The PcbDoc reader assigns each component pad into BOTH document.Pads and component.Pads (the same
    // object), so a naive collect would draw component pads twice; a from-scratch board, conversely, may
    // hold primitives only under a component. Reference de-dup covers both. Component children are already
    // baked into world coordinates by the reader, so they collect flat alongside doc-level ones.
    private static Collected Collect(PcbDocument document, int? sideSignalLayer)
    {
        var c = new Collected();
        var components = document.Components;

        var seenTracks = new HashSet<PcbTrack>();
        var seenArcs = new HashSet<PcbArc>();
        var seenFills = new HashSet<PcbFill>();
        var seenRegions = new HashSet<PcbRegion>();
        var seenPads = new HashSet<PcbPad>();
        var seenVias = new HashSet<PcbVia>();
        var seenTexts = new HashSet<PcbText>();

        void AddPrims(IEnumerable<IPcbTrack> tracks, IEnumerable<IPcbArc> arcs, IEnumerable<IPcbFill> fills,
            IEnumerable<IPcbRegion> regions, IEnumerable<IPcbPad> pads, IEnumerable<IPcbVia> vias)
        {
            foreach (var t in tracks.Cast<PcbTrack>()) if (seenTracks.Add(t)) c.Tracks.Add(t);
            foreach (var a in arcs.Cast<PcbArc>()) if (seenArcs.Add(a)) c.Arcs.Add(a);
            foreach (var f in fills.Cast<PcbFill>()) if (seenFills.Add(f)) c.Fills.Add(f);
            foreach (var r in regions.Cast<PcbRegion>()) if (seenRegions.Add(r)) c.Regions.Add(r);
            foreach (var p in pads.Cast<PcbPad>()) if (seenPads.Add(p)) c.Pads.Add(p);
            foreach (var via in vias.Cast<PcbVia>())
            {
                if ((sideSignalLayer is null || via.StartLayer == sideSignalLayer || via.EndLayer == sideSignalLayer) && seenVias.Add(via))
                    c.Vias.Add(via);
            }
        }

        AddPrims(document.Tracks, document.Arcs, document.Fills, document.Regions, document.Pads, document.Vias);
        foreach (var t in document.Texts.Cast<PcbText>())
        {
            if (!seenTexts.Add(t)) continue;
            var owner = t.ComponentIndex >= 0 && t.ComponentIndex < components.Count
                ? components[t.ComponentIndex] as PcbComponent
                : null;
            c.Texts.Add((t, owner));
        }

        foreach (var comp in components.Cast<PcbComponent>())
        {
            AddPrims(comp.Tracks, comp.Arcs, comp.Fills, comp.Regions, comp.Pads, comp.Vias);
            foreach (var t in comp.Texts.Cast<PcbText>())
                if (seenTexts.Add(t)) c.Texts.Add((t, comp));
        }
        return c;
    }

    // ── Metal features (pad/via copper + mask openings) ─────────────

    private readonly record struct MetalFeature(double[] CopperXs, double[] CopperYs, int CopperArcSteps,
        double[] OpeningXs, double[] OpeningYs, int OpeningArcSteps)
    {
        public bool HasOpening => OpeningXs.Length > 0;
    }

    // Builds the bare-copper and (when not tented) mask-opening contour for every pad/via that has copper
    // on the rendered side. SMD pads appear only on their own layer; through-hole pads and spanning vias
    // appear on both sides.
    private List<MetalFeature> CollectMetal(Collected collected, bool bottom, int sideSignalLayer,
        Coord padRuleExp, Coord viaRuleExp)
    {
        var features = new List<MetalFeature>(collected.Pads.Count + collected.Vias.Count);

        foreach (var pad in collected.Pads)
        {
            bool throughHole = pad.HoleSize > Coord.Zero;
            if (!throughHole && pad.Layer != sideSignalLayer) continue; // SMD on the other side

            var size = bottom ? pad.SizeBottom : pad.SizeTop;
            var shape = bottom ? pad.ShapeBottom : pad.ShapeTop;
            if (size.X <= Coord.Zero || size.Y <= Coord.Zero) continue;

            var cornerPercent = pad.GetCornerRadiusPercentage(sideSignalLayer);
            var copper = PadContour(pad.Location, size.X, size.Y, shape, cornerPercent,
                Coord.Zero, pad.Rotation, out var copperSteps);

            bool tented = bottom ? pad.IsTentingBottom : pad.IsTentingTop;
            double[] ox = Array.Empty<double>(), oy = Array.Empty<double>();
            int openingSteps = 0;
            if (!tented)
            {
                // From-Rule pads use the resolved design-rule expansion; manual pads use their own value.
                var expansion = EffectiveSolderMaskExpansion(
                    pad.SolderMaskExpansionMode, pad.SolderMaskExpansion, padRuleExp);
                (ox, oy) = PadContour(pad.Location, size.X, size.Y, shape, cornerPercent,
                    expansion, pad.Rotation, out openingSteps);
            }
            features.Add(new MetalFeature(copper.X, copper.Y, copperSteps, ox, oy, openingSteps));
        }

        foreach (var via in collected.Vias)
        {
            if (via.Diameter <= Coord.Zero) continue;
            var (cx, cy) = _transform.WorldToScreen(via.Location.X, via.Location.Y);
            double r = _transform.ScaleValue(via.Diameter) / 2.0;
            var copper = CircleContour(cx, cy, r);

            bool tented = via.IsTented || (bottom ? via.IsTentingBottom : via.IsTentingTop);
            double[] ox = Array.Empty<double>(), oy = Array.Empty<double>();
            if (!tented)
            {
                var expansion = EffectiveSolderMaskExpansion(
                    via.SolderMaskExpansionMode, via.SolderMaskExpansion, viaRuleExp);
                var openingRadius = via.SolderMaskExpansionFromHoleEdge ? _transform.ScaleValue(via.HoleSize) / 2 : r;
                var opening = CircleContour(cx, cy, openingRadius + _transform.ScaleValue(expansion));
                ox = opening.X; oy = opening.Y;
            }
            features.Add(new MetalFeature(copper.X, copper.Y, CircleSteps / 4, ox, oy, CircleSteps / 4));
        }

        return features;
    }

    // ── Substrate ───────────────────────────────────────────────────

    private void RenderSubstrate(IRenderContext context, (double[] X, double[] Y)? outline, uint substrateArgb)
    {
        if (outline is not null)
        {
            context.FillPolygon(outline.Value.X, outline.Value.Y, substrateArgb);
            return;
        }

        // No Board6 outline: fall back to filling the whole canvas so the board area still reads.
        context.FillRectangle(0, 0, _transform.ScreenWidth, _transform.ScreenHeight, substrateArgb);
    }

    private (double[] X, double[] Y)? MapOutline(IReadOnlyList<CoordPoint> outline)
        => outline.Count >= 3 ? MapContour(outline) : null;

    // ── Per-primitive copper/silk drawing ───────────────────────────

    private void DrawTrack(IRenderContext context, PcbTrack track, uint color)
    {
        if (track.Width <= Coord.Zero) return;
        var (x1, y1) = _transform.WorldToScreen(track.Start.X, track.Start.Y);
        var (x2, y2) = _transform.WorldToScreen(track.End.X, track.End.Y);
        var width = _transform.ScaleValue(track.Width);
        context.DrawLine(x1, y1, x2, y2, color, width);
    }

    private void DrawArc(IRenderContext context, PcbArc arc, uint color)
    {
        if (arc.Width <= Coord.Zero) return;
        var (cx, cy) = _transform.WorldToScreen(arc.Center.X, arc.Center.Y);
        var r = _transform.ScaleValue(arc.Radius);
        var strokeWidth = _transform.ScaleValue(arc.Width);

        var startAngle = -Finite(arc.StartAngle);
        var sweep = Finite(arc.EndAngle) - Finite(arc.StartAngle);
        if (sweep <= 0) sweep += 360;

        if (Math.Abs(sweep - 360) < 0.01)
            context.DrawEllipse(cx, cy, r, r, color, strokeWidth);
        else
            context.DrawArc(cx, cy, r, r, startAngle, -sweep, color, strokeWidth);
    }

    private void DrawFill(IRenderContext context, PcbFill fill, uint color)
    {
        var (x1, y1) = _transform.WorldToScreen(fill.Corner1.X, fill.Corner1.Y);
        var (x2, y2) = _transform.WorldToScreen(fill.Corner2.X, fill.Corner2.Y);

        var x = Math.Min(x1, x2);
        var y = Math.Min(y1, y2);
        var w = Math.Max(1, Math.Abs(x2 - x1));
        var h = Math.Max(1, Math.Abs(y2 - y1));

        if (Finite(fill.Rotation) != 0)
        {
            var centerX = (x1 + x2) / 2.0;
            var centerY = (y1 + y2) / 2.0;
            var rad = -Finite(fill.Rotation) * Math.PI / 180.0;
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            var halfW = w / 2.0;
            var halfH = h / 2.0;
            var corners = new[] { (-halfW, -halfH), (halfW, -halfH), (halfW, halfH), (-halfW, halfH) };
            var xs = new double[4];
            var ys = new double[4];
            for (int i = 0; i < 4; i++)
            {
                xs[i] = centerX + corners[i].Item1 * cos - corners[i].Item2 * sin;
                ys[i] = centerY + corners[i].Item1 * sin + corners[i].Item2 * cos;
            }
            context.FillPolygon(xs, ys, color);
        }
        else
        {
            context.FillRectangle(x, y, w, h, color);
        }
    }

    private void DrawRegion(IRenderContext context, PcbRegion region, uint color)
    {
        if (region.Outline.Count < 3) return;

        if (region.Holes is null || region.Holes.Count == 0)
        {
            var (xs, ys) = MapContour(region.Outline);
            context.FillPolygon(xs, ys, color);
            return;
        }

        var contours = new List<(double[] X, double[] Y)>(1 + region.Holes.Count) { MapContour(region.Outline) };
        foreach (var hole in region.Holes)
            if (hole.Count >= 3) contours.Add(MapContour(hole));
        context.FillContours(contours, color);
    }

    private static readonly string[] NewlineSeparators = { "\r\n", "\n", "\r" };

    // Draws a text primitive in <paramref name="color"/>, honouring embedded newlines (multi-line text),
    // a frame / inverted-rectangle box, and justification. <paramref name="knockoutColor"/> is shown
    // through the cut-out glyphs of inverted (negative) text, revealing what lies beneath the ink.
    private void DrawText(IRenderContext context, PcbText text, uint color, uint knockoutColor)
    {
        if (string.IsNullOrEmpty(text.Text)) return;

        // 2-D barcode (Data Matrix / QR) on an ink layer (silk/copper): paint the encoded geometry in the ink
        // colour. On the solder-mask layer the modules are handled as mask openings (AddSolderLayerOpenings).
        var barcode = PcbBarcodeGeometry.TryBuild(text);
        if (barcode is not null)
        {
            foreach (var quad in barcode.Foreground)
            {
                var (mx, my) = MapContour(quad);
                context.FillPolygon(mx, my, color);
            }
            return;
        }

        var (x, y) = _transform.WorldToScreen(text.Location.X, text.Location.Y);
        double rotation = Finite(text.Rotation);

        var frame = PcbTextFrame.From(text);
        bool inverted = frame.Inverted;

        context.SaveState();
        context.Translate(x, y);
        if (rotation != 0) context.Rotate(-rotation);
        if (text.IsMirrored || text.MirrorFlag) context.Scale(-1, 1);

        if (inverted)
        {
            var scale = _transform.ScaleValue(Coord.FromMils(1));
            context.FillRectangle(0, -frame.HeightMils * scale, frame.WidthMils * scale, frame.HeightMils * scale, color);
        }

        if (text.TextKind == PcbTextKind.Stroke && !text.IsTrueType && !text.UseTTFonts)
            AltiumStrokeTextGeometry.Draw(context, text, _transform, inverted ? knockoutColor : color);
        else if (PaintTrueType is not null)
            PaintTrueType(text, inverted ? knockoutColor : color);
        else
            DrawTrueTypeText(context, text, frame, inverted ? knockoutColor : color);
        context.RestoreState();
    }

    private void DrawTrueTypeText(IRenderContext context, PcbText text, PcbTextFrame frame, uint color)
    {
        bool framed = frame.Active;
        var lines = text.Text.Split(NewlineSeparators, StringSplitOptions.None);
        var height = _transform.ScaleValue(text.Height);
        if (height <= 0) return;
        var (ha, va) = framed ? MapPcbJustification(text.InvertedRectJustification)
                              : MapJustification(text.Justification.ToString());
        var options = new TextRenderOptions
        {
            FontFamily = text.FontName ?? "Arial",
            Bold = text.FontBold,
            Italic = text.FontItalic,
            HorizontalAlignment = ha,
            VerticalAlignment = TextVAlign.Baseline,
        };

        double scale = _transform.ScaleValue(Coord.FromMils(1));
        double width = framed ? frame.WidthMils * scale : 0;
        double boxHeight = framed ? frame.HeightMils * scale : 0;
        double inset = framed ? _transform.ScaleValue(text.InvertedRectTextOffset) : 0;
        double x = ha == TextHAlign.Right ? width - inset : ha == TextHAlign.Center ? width / 2 : inset;
        double pitch = lines.Length > 1 ? context.MeasureText("Mg", height, options).Height : 0;
        double span = (lines.Length - 1) * pitch;
        double baseline = va switch
        {
            TextVAlign.Top => -boxHeight + inset + height,
            TextVAlign.Middle => (height - boxHeight - span) / 2,
            _ => -inset - span,
        };
        foreach (var line in lines)
        {
            if (line.Length > 0) context.DrawText(line, x, baseline, height, color, options);
            baseline += pitch;
        }
    }

    // Maps a schematic-style justification name (e.g. "BottomLeft", "CenterCenter") to alignment.
    private static (TextHAlign H, TextVAlign V) MapJustification(string name)
    {
        var h = name.Contains("Right", StringComparison.OrdinalIgnoreCase) ? TextHAlign.Right
              : name.Contains("Left", StringComparison.OrdinalIgnoreCase) ? TextHAlign.Left
              : TextHAlign.Center;
        var v = name.Contains("Top", StringComparison.OrdinalIgnoreCase) ? TextVAlign.Top
              : name.Contains("Bottom", StringComparison.OrdinalIgnoreCase) ? TextVAlign.Bottom
              : TextVAlign.Middle;
        return (h, v);
    }

    // Maps the Altium PCB inverted-rect justification (column-major 1..9, Manual=0) to alignment.
    private static (TextHAlign H, TextVAlign V) MapPcbJustification(PcbTextJustification j)
    {
        int v = (int)j;
        if (v is < 1 or > 9) return (TextHAlign.Center, TextVAlign.Middle); // Manual / unknown
        var h = ((v - 1) / 3) switch { 0 => TextHAlign.Left, 1 => TextHAlign.Center, _ => TextHAlign.Right };
        var va = ((v - 1) % 3) switch { 0 => TextVAlign.Top, 1 => TextVAlign.Middle, _ => TextVAlign.Bottom };
        return (h, va);
    }

    // A component's designator/comment text shows only when the component enables that field
    // (Altium's NameOn/CommentOn). Free text and non-designator/comment text always show.
    private static bool IsTextVisible(PcbText text, PcbComponent? owner)
    {
        if (owner is null) return true;
        if (text.IsComment && !owner.CommentOn) return false;
        if (text.IsDesignator && !owner.NameOn) return false;
        return true;
    }

    // ── Holes ───────────────────────────────────────────────────────

    private void DrawPadHole(IRenderContext context, PcbPad pad, uint holeColor)
    {
        if (pad.HoleSize <= Coord.Zero) return;

        var (cx, cy) = _transform.WorldToScreen(pad.Location.X, pad.Location.Y);
        var holeR = _transform.ScaleValue(pad.HoleSize) / 2.0;
        if (holeR <= 0.5) return;

        context.SaveState();
        context.Translate(cx, cy);
        // The hole lives in the pad's frame: apply the pad rotation, then any hole-specific rotation, so
        // a square/slot hole follows the pad's orientation (matching how the pad shape itself is drawn).
        double padRotation = Finite(pad.Rotation);
        double holeRotation = Finite(pad.HoleRotation);
        if (padRotation != 0) context.Rotate(-padRotation);
        if (holeRotation != 0) context.Rotate(-holeRotation);

        if (pad.HoleType == PadHoleType.Square)
            context.FillRectangle(-holeR, -holeR, holeR * 2, holeR * 2, holeColor);
        else if (pad.HoleType == PadHoleType.Slot)
        {
            var half = _transform.ScaleValue(pad.HoleSlotLength > 0 ? Coord.FromRaw(pad.HoleSlotLength) : pad.HoleSize) / 2.0;
            if (half < holeR) half = holeR;
            context.FillRoundedRectangle(-half, -holeR, half * 2, holeR * 2, holeR, holeColor);
        }
        else
            context.FillEllipse(0, 0, holeR, holeR, holeColor);

        context.RestoreState();
    }

    private void DrawViaHole(IRenderContext context, PcbVia via, uint holeColor)
    {
        if (via.HoleSize <= Coord.Zero) return;
        var (cx, cy) = _transform.WorldToScreen(via.Location.X, via.Location.Y);
        var holeR = _transform.ScaleValue(via.HoleSize) / 2.0;
        context.FillEllipse(cx, cy, holeR, holeR, holeColor);
    }

    // ── Opening-geometry helpers (solder-mask-layer negatives) ──────

    // Samples a solder-mask-layer arc's centreline to screen-space points (Y-inverted via the transform).
    private IReadOnlyList<(double X, double Y)> SampleArcScreen(PcbArc a)
    {
        double cx = a.Center.X.ToRaw(), cy = a.Center.Y.ToRaw(), r = a.Radius.ToRaw();
        double start = Finite(a.StartAngle), sweep = Finite(a.EndAngle) - Finite(a.StartAngle);
        if (sweep <= 0) sweep += 360;
        int steps = Math.Max(2, (int)(sweep / 6.0));
        var pts = new List<(double X, double Y)>(steps + 1);
        for (int i = 0; i <= steps; i++)
        {
            double ang = (start + sweep * i / steps) * Math.PI / 180.0;
            var (sx, sy) = _transform.WorldToScreen(
                Coord.FromRaw((int)(cx + r * Math.Cos(ang))), Coord.FromRaw((int)(cy + r * Math.Sin(ang))));
            pts.Add((sx, sy));
        }
        return pts;
    }

    // The rotated screen-space rectangle of a fill, as a closed contour.
    private (double[] X, double[] Y) FillRectScreen(PcbFill f)
    {
        var (x1, y1) = _transform.WorldToScreen(f.Corner1.X, f.Corner1.Y);
        var (x2, y2) = _transform.WorldToScreen(f.Corner2.X, f.Corner2.Y);
        double cx = (x1 + x2) / 2.0, cy = (y1 + y2) / 2.0;
        double hw = Math.Abs(x2 - x1) / 2.0, hh = Math.Abs(y2 - y1) / 2.0;
        double rad = -Finite(f.Rotation) * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        double[] lx = { -hw, hw, hw, -hw }, ly = { -hh, -hh, hh, hh };
        var xs = new double[4];
        var ys = new double[4];
        for (int i = 0; i < 4; i++) { xs[i] = cx + lx[i] * cos - ly[i] * sin; ys[i] = cy + lx[i] * sin + ly[i] * cos; }
        return (xs, ys);
    }

    // Outlines a polyline of half-width `halfW` into a closed contour with ROUND end caps (left side
    // forward, a semicircular cap, right side back, a semicircular cap), matching how Altium renders a
    // track's rounded ends. Used to turn solder-mask-layer tracks/arcs into fillable opening shapes — the
    // copper beneath is drawn round-capped too, so the opening must be as well or the gold reads square.
    private static (double[] X, double[] Y) StrokePolyline(IReadOnlyList<(double X, double Y)> pts, double halfW)
    {
        int n = pts.Count;
        if (n == 1)
        {
            // A zero-length track is a round dot.
            var (px, py) = pts[0];
            var dx = new double[CircleSteps];
            var dy = new double[CircleSteps];
            for (int i = 0; i < CircleSteps; i++)
            {
                double a = 2.0 * Math.PI * i / CircleSteps;
                dx[i] = px + halfW * Math.Cos(a);
                dy[i] = py + halfW * Math.Sin(a);
            }
            return (dx, dy);
        }

        var left = new (double X, double Y)[n];
        var right = new (double X, double Y)[n];
        (double X, double Y) tStart = (1, 0), tEnd = (1, 0);
        for (int i = 0; i < n; i++)
        {
            double tx, ty;
            if (i == 0) { tx = pts[1].X - pts[0].X; ty = pts[1].Y - pts[0].Y; }
            else if (i == n - 1) { tx = pts[n - 1].X - pts[n - 2].X; ty = pts[n - 1].Y - pts[n - 2].Y; }
            else { tx = pts[i + 1].X - pts[i - 1].X; ty = pts[i + 1].Y - pts[i - 1].Y; }
            double len = Math.Sqrt(tx * tx + ty * ty);
            if (len < 1e-9) { tx = 1; ty = 0; len = 1; }
            tx /= len; ty /= len;
            if (i == 0) tStart = (tx, ty);
            if (i == n - 1) tEnd = (tx, ty);
            double nx = -ty * halfW, ny = tx * halfW;
            left[i] = (pts[i].X + nx, pts[i].Y + ny);
            right[i] = (pts[i].X - nx, pts[i].Y - ny);
        }

        var contour = new List<(double X, double Y)>(2 * n + 2 * CapSteps);
        for (int i = 0; i < n; i++) contour.Add(left[i]);                 // left rail, forward
        AppendRoundCap(contour, pts[n - 1], halfW, tEnd, forward: true);  // round cap at the far end
        for (int i = n - 1; i >= 0; i--) contour.Add(right[i]);           // right rail, back
        AppendRoundCap(contour, pts[0], halfW, tStart, forward: false);   // round cap at the near end

        var xs = new double[contour.Count];
        var ys = new double[contour.Count];
        for (int i = 0; i < contour.Count; i++) { xs[i] = contour[i].X; ys[i] = contour[i].Y; }
        return (xs, ys);
    }

    // Appends the intermediate points of a 180° round end cap (radius halfW) at `end`, bulging past the
    // endpoint along the tangent (the far end) or against it (the near end). The two rail points bounding
    // the cap are already in the contour, so only the in-between arc points are added.
    private static void AppendRoundCap(List<(double X, double Y)> contour, (double X, double Y) end,
        double halfW, (double X, double Y) tangent, bool forward)
    {
        double normalAngle = Math.Atan2(tangent.X, -tangent.Y); // angle of the +normal (the left rail)
        double start = forward ? normalAngle : normalAngle + Math.PI;
        for (int s = 1; s < CapSteps; s++)
        {
            double a = start - Math.PI * s / CapSteps; // 180° clockwise sweep through the cap
            contour.Add((end.X + halfW * Math.Cos(a), end.Y + halfW * Math.Sin(a)));
        }
    }

    // ── Geometry helpers ────────────────────────────────────────────

    private void ApplyHorizontalFlip(IRenderContext context)
    {
        double cx = _transform.ScreenWidth / 2.0;
        context.Translate(cx, 0);
        context.Scale(-1, 1);
        context.Translate(-cx, 0);
    }

    private (double[] X, double[] Y) MapContour(IReadOnlyList<CoordPoint> points)
    {
        var xs = new double[points.Count];
        var ys = new double[points.Count];
        for (int i = 0; i < points.Count; i++)
            (xs[i], ys[i]) = _transform.WorldToScreen(points[i].X, points[i].Y);
        return (xs, ys);
    }

    // Builds a pad's outline as screen-space contour points, matching how PcbComponentRenderer draws
    // pad shapes (rotation applied as -rotation about the pad centre; Round = obround/circle).
    private (double[] X, double[] Y) PadContour(CoordPoint center, Coord sizeX, Coord sizeY,
        PadShape shape, int cornerRadiusPercent, Coord expansion, double rotationDeg, out int arcSteps)
    {
        var (cx, cy) = _transform.WorldToScreen(center.X, center.Y);
        var exp = _transform.ScaleValue(expansion);
        double rxBase = _transform.ScaleValue(sizeX) / 2.0;
        double ryBase = _transform.ScaleValue(sizeY) / 2.0;
        double rx = rxBase + exp;
        double ry = ryBase + exp;
        arcSteps = 0;
        if (rx <= 0 || ry <= 0) return ([], []);

        var local = shape switch
        {
            PadShape.Rectangular => RectLocal(rx, ry),
            PadShape.Octagonal => OctagonLocal(rx, ry),
            // Corner radius is derived from the UNEXPANDED pad, then offset by the expansion, so the
            // opening follows the copper at the specified clearance.
            PadShape.RoundedRectangle => RoundedRectLocal(rx, ry,
                PcbPad.CornerRadius(Math.Min(rxBase, ryBase), cornerRadiusPercent) + exp, out arcSteps),
            _ => RoundedRectLocal(rx, ry, Math.Min(rx, ry), out arcSteps), // Round → obround/circle
        };
        return Place(local, cx, cy, rotationDeg);
    }

    private (double[] X, double[] Y) CircleContour(double cx, double cy, double r)
    {
        if (r <= 0) return ([], []);
        var xs = new double[CircleSteps];
        var ys = new double[CircleSteps];
        for (int i = 0; i < CircleSteps; i++)
        {
            double a = 2.0 * Math.PI * i / CircleSteps;
            xs[i] = cx + r * Math.Cos(a);
            ys[i] = cy + r * Math.Sin(a);
        }
        return (xs, ys);
    }

    private static List<(double X, double Y)> RectLocal(double rx, double ry)
        => new() { (-rx, -ry), (rx, -ry), (rx, ry), (-rx, ry) };

    private static List<(double X, double Y)> OctagonLocal(double rx, double ry)
    {
        var cutX = rx / 3.0;
        var cutY = ry / 3.0;
        return new()
        {
            (rx - cutX, -ry), (rx, -ry + cutY), (rx, ry - cutY), (rx - cutX, ry),
            (-rx + cutX, ry), (-rx, ry - cutY), (-rx, -ry + cutY), (-rx + cutX, -ry),
        };
    }

    private static List<(double X, double Y)> RoundedRectLocal(double rx, double ry, double cornerR, out int arcSteps)
    {
        cornerR = Math.Max(0, Math.Min(cornerR, Math.Min(rx, ry)));
        arcSteps = cornerR > 0 ? ArcSteps : 0;
        if (cornerR <= 0) return RectLocal(rx, ry);

        var pts = new List<(double X, double Y)>(4 * (ArcSteps + 1));
        // Four corner centres, swept 90° each, going continuously from -90° through 270°.
        var centers = new (double X, double Y)[]
        {
            (rx - cornerR, -(ry - cornerR)),
            (rx - cornerR, ry - cornerR),
            (-(rx - cornerR), ry - cornerR),
            (-(rx - cornerR), -(ry - cornerR)),
        };
        for (int k = 0; k < 4; k++)
        {
            double baseAngle = (-90 + 90 * k) * Math.PI / 180.0;
            for (int s = 0; s <= ArcSteps; s++)
            {
                double a = baseAngle + (Math.PI / 2.0) * s / ArcSteps;
                pts.Add((centers[k].X + cornerR * Math.Cos(a), centers[k].Y + cornerR * Math.Sin(a)));
            }
        }
        return pts;
    }

    // Coerces a non-finite double (NaN/Infinity, which a corrupt file can carry in a rotation/angle
    // field) to a safe value so it never reaches the render context (Skia drops it; SVG would emit "NaN").
    private static double Finite(double v, double fallback = 0) => double.IsFinite(v) ? v : fallback;

    // Rotates local (screen-space, y-down) points by -rotation about the origin and offsets to (cx,cy),
    // matching PcbComponentRenderer's Translate(cx,cy)+Rotate(-rotation) pad drawing.
    private static (double[] X, double[] Y) Place(List<(double X, double Y)> local, double cx, double cy, double rotationDeg)
    {
        double a = -Finite(rotationDeg) * Math.PI / 180.0;
        double cos = Math.Cos(a), sin = Math.Sin(a);
        var xs = new double[local.Count];
        var ys = new double[local.Count];
        for (int i = 0; i < local.Count; i++)
        {
            var (lx, ly) = local[i];
            xs[i] = cx + lx * cos - ly * sin;
            ys[i] = cy + lx * sin + ly * cos;
        }
        return (xs, ys);
    }
}
