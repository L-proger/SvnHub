using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Models;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Models.Sch;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using OriginalCircuit.Eda.Rendering.Svg;

namespace OriginalCircuit.Altium.Rendering.Svg;

/// <summary>A glyph in local, Y-down PCB text coordinates. Translation and path scale are in mils.</summary>
public readonly record struct PositionedPcbGlyph(string PathData, double X, double Y, double Scale);

/// <summary>Finished drill apertures in millimetres relative to Origin, with Y down.</summary>
public sealed record PcbDrillArtwork(CoordPoint Origin, string Through, string Recess);

/// <summary>
/// Renders components and whole documents to SVG vector graphics.
/// </summary>
/// <remarks>
/// The SVG is built in memory and written to the output stream asynchronously, so the renderer
/// works with streams that disallow synchronous I/O (e.g. an ASP.NET response body).
/// </remarks>
public sealed class SvgRenderer : IRenderer
{
    /// <summary>Resolves schematic font metrics from the host's available typefaces.</summary>
    public Func<SchFontInfo, double>? SchematicFontEmScale { get; init; }

    /// <summary>Resolves TrueType outlines and placement using the source PCB's font data.</summary>
    public Func<PcbText, string, IReadOnlyList<PositionedPcbGlyph>>? PcbTextLayout { get; init; }
    /// <summary>Optional mask-aware drill artwork for the rendered side.</summary>
    public PcbDrillArtwork? Drills { get; init; }

    /// <inheritdoc cref="SvgRenderContext.PaintByRgb"/>
    public IReadOnlyDictionary<uint, string>? PaintByRgb { get; init; }

    /// <inheritdoc cref="SvgRenderContext.IncludeContourNormals"/>
    public bool IncludeContourNormals { get; init; }
    public PcbBoardMilling? Milling { get; init; }

    /// <inheritdoc />
    public async ValueTask RenderAsync(
        IComponent component,
        Stream output,
        RenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(output);

        options ??= new RenderOptions();
        // Schematic symbols need more breathing room so outward pin-name text isn't clipped.
        var margin = component is SchComponent ? 0.82 : 0.9;
        var bytes = RenderToBytes(options, component.Bounds, margin, (transform, ctx) =>
        {
            if (component is PcbComponent pcbComponent)
            {
                new PcbComponentRenderer(transform).Render(pcbComponent, ctx);
            }
            else if (component is SchComponent schComponent)
            {
                var renderer = new SchComponentRenderer(transform);
                renderer.SetFonts(schComponent.Fonts, SchematicFontEmScale);
                // A multi-part library symbol stores every part's pins; show one part (like Altium).
                renderer.PartFilter = schComponent.CurrentPartId > 0 ? schComponent.CurrentPartId : 1;
                renderer.Render(schComponent, ctx);
            }
        });
        await output.WriteAsync(bytes, cancellationToken);
    }

    /// <summary>Renders a whole PCB document (board) to SVG.</summary>
    /// <param name="settings">Optional view-side and layer-visibility settings; null renders a top view with every layer.</param>
    public async ValueTask RenderAsync(
        PcbDocument document,
        Stream output,
        RenderOptions? options = null,
        PcbRenderSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);

        options ??= new RenderOptions();
        // Frame to the physical board (outline ∪ content), not just the primitives, so the board
        // edge isn't cropped and an outline-only board still fills the canvas.
        var bytes = RenderToBytes(options, document.GetFramingBounds(), 0.95,
            (transform, ctx) => CreatePcbRenderer(transform, settings).Render(document, ctx));
        await output.WriteAsync(bytes, cancellationToken);
    }

    /// <summary>
    /// Renders a whole PCB document (board) as a photorealistic 2D SVG (a fab-house / gerber-viewer look)
    /// rather than the Altium-editor view. Configure the solder-mask, copper, silkscreen, finish and
    /// substrate colours via <paramref name="style"/>; null uses the default green-mask / ENIG / white
    /// preset. The supersample knob is ignored for vector output.
    /// </summary>
    /// <param name="style">Appearance (colours, viewed side, finish); null uses the default preset.</param>
    public async ValueTask RenderRealisticAsync(
        PcbDocument document,
        Stream output,
        RenderOptions? options = null,
        PcbRealisticStyle? style = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        var svg = RenderRealisticSvg(document, options, style, cancellationToken);
        await using var writer = new StreamWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        await writer.WriteAsync(svg.AsMemory(), cancellationToken);
    }

    /// <summary>Renders a PCB side directly to a standalone SVG document string.</summary>
    public string RenderRealisticSvg(PcbDocument document, RenderOptions? options = null,
        PcbRealisticStyle? style = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new RenderOptions();
        var s = style ?? new PcbRealisticStyle();

        // Crop the output to the board's bounding box: the SVG viewport takes the board's aspect ratio so
        // the board fills it with no surrounding letterbox.
        var bounds = s.CropToBoardBounds || s.ClipToBoardOutline
            ? document.GetBoardBounds()
            : document.GetFramingBounds();
        var (outW, outH, margin) = PcbRealisticRenderer.FitOutput(
            bounds, options.Width, options.Height, s.CropToBoardBounds && options.AutoZoom);

        var bgArgb = ColorHelper.EdaColorToArgb(options.BackgroundColor);
        var ctx = new SvgRenderContext(outW, outH) { PaintByRgb = PaintByRgb, IncludeContourNormals = IncludeContourNormals };
        ctx.Clear(bgArgb);
        var transform = new CoordTransform { ScreenWidth = outW, ScreenHeight = outH, Scale = options.Scale };
        if (options.AutoZoom)
            transform.AutoZoom(bounds, margin);
        ctx.SetUnitsPerMillimeter(transform.Scale * Coord.UnitsPerMm);
        var pixelsPerMil = transform.ScaleValue(Coord.FromMils(1));
        new PcbRealisticRenderer(transform, s, bgArgb)
        {
            ExternalDrills = Drills is not null,
            Milling = Milling,
            PaintTrueType = PcbTextLayout is null ? null : (text, color) =>
            {
                foreach (var glyph in PcbTextLayout(text, text.Text))
                    ctx.FillReusablePath(glyph.PathData, glyph.X * pixelsPerMil, glyph.Y * pixelsPerMil,
                        glyph.Scale * pixelsPerMil, color);
            }
        }.Render(document, ctx);
        if (s.ShowDrillHoles && Drills is { } drills)
        {
            var (x, y) = transform.WorldToScreen(drills.Origin.X, drills.Origin.Y);
            var scale = transform.Scale * Coord.UnitsPerMm;
            bool bottom = s.ViewSide == PcbViewSide.Bottom;
            ctx.ApplyDrills(drills.Through, drills.Recess, bottom ? outW - x : x, y,
                bottom ? -scale : scale, scale, ColorHelper.EdaColorToArgb(s.HoleColor));
        }
        if (PcbTextLayout is null && document.AdditionalStreams?.ContainsKey("EmbeddedFonts6/Data") == true)
            ctx.EmbedFonts(new PcbEmbeddedFonts(document).Read);

        cancellationToken.ThrowIfCancellationRequested();
        return ctx.ToSvgString(includeDeclaration: true);
    }

    /// <summary>Renders a whole PCB document (board) as a photorealistic 2D SVG to a file.</summary>
    /// <param name="style">Appearance (colours, viewed side, finish); null uses the default preset.</param>
    public async ValueTask RenderRealisticAsync(
        PcbDocument document,
        string path,
        RenderOptions? options = null,
        PcbRealisticStyle? style = null,
        CancellationToken cancellationToken = default)
    {
        // Validate before opening the file so a null document doesn't leave an empty file behind.
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(path);
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await RenderRealisticAsync(document, stream, options, style, cancellationToken);
    }

    /// <summary>Renders one transparent layer in a shared board coordinate system.</summary>
    public string RenderInspectionLayer(PcbDocument board, int layer, CoordRect bounds, CancellationToken ct)
    {
        var scale = 2048 / (double)Math.Max(1, Math.Max(bounds.Width.ToRaw(), bounds.Height.ToRaw()));
        var transform = new CoordTransform { Scale = scale, CenterX = bounds.Center.X.ToRaw(), CenterY = bounds.Center.Y.ToRaw(),
            ScreenWidth = bounds.Width.ToRaw() * scale, ScreenHeight = bounds.Height.ToRaw() * scale };
        var ctx = new SvgRenderContext(transform.ScreenWidth, transform.ScreenHeight);
        var pixelsPerMil = transform.ScaleValue(Coord.FromMils(1));
        var renderer = new PcbRealisticRenderer(transform, PcbRealisticStyle.GreenEnig)
        {
            PaintTrueType = PcbTextLayout is null ? null : (text, color) =>
            {
                foreach (var glyph in PcbTextLayout!(text, text.Text))
                    ctx.FillReusablePath(glyph.PathData, glyph.X * pixelsPerMil, glyph.Y * pixelsPerMil, glyph.Scale * pixelsPerMil, color);
            }
        };
        ct.ThrowIfCancellationRequested();
        renderer.RenderInspectionLayer(board, ctx, layer, 0xffffffff);
        ctx.ColorizeCoverage(LayerColors.GetColor(layer));
        return ctx.ToSvgString();
    }

    private static PcbComponentRenderer CreatePcbRenderer(CoordTransform transform, PcbRenderSettings? settings)
    {
        var renderer = new PcbComponentRenderer(transform);
        if (settings is not null)
        {
            renderer.ViewSide = settings.ViewSide;
            renderer.LayerFilter = settings.IsLayerAllowed;
            renderer.ClipToBoardOutline = settings.ClipToBoardOutline;
        }
        return renderer;
    }

    /// <summary>Renders a whole schematic document (sheet) to SVG.</summary>
    public async ValueTask RenderAsync(
        SchDocument document,
        Stream output,
        RenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);

        options ??= new RenderOptions();
        // Frame to the sheet page (like Altium's "fit sheet") rather than the content bounds: schematic
        // component bounds over-estimate text extents, which would otherwise zoom the page out.
        var sheet = document.SheetInfo.SheetRect;
        var bytes = RenderToBytes(options, sheet, 0.96, (transform, ctx) =>
        {
            var (left, top) = transform.WorldToScreen(sheet.Min.X, sheet.Max.Y);
            ctx.AddView("sheet", left, top, transform.ScaleValue(sheet.Width), transform.ScaleValue(sheet.Height));
            var renderer = new SchComponentRenderer(transform);
            renderer.SetFonts(document.Fonts, SchematicFontEmScale);
            renderer.Render(document, ctx);
        });
        await output.WriteAsync(bytes, cancellationToken);
    }

    // Builds the SVG document in memory and returns its bytes; the caller writes them to the
    // destination stream asynchronously.
    private byte[] RenderToBytes(RenderOptions options, CoordRect bounds, double margin,
        Action<CoordTransform, SvgRenderContext> draw)
    {
        var ctx = new SvgRenderContext(options.Width, options.Height) { PaintByRgb = PaintByRgb };
        ctx.Clear(ColorHelper.EdaColorToArgb(options.BackgroundColor));

        var transform = new CoordTransform
        {
            ScreenWidth = options.Width,
            ScreenHeight = options.Height,
            Scale = options.Scale
        };
        if (options.AutoZoom)
            transform.AutoZoom(bounds, margin);

        draw(transform, ctx);

        using var buffer = new MemoryStream();
        ctx.WriteTo(buffer);   // produces the exact SVG document (XML declaration + svg element)
        return buffer.ToArray();
    }

    /// <inheritdoc />
    public async ValueTask RenderAsync(
        IComponent component,
        string path,
        RenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await RenderAsync(component, stream, options, cancellationToken);
    }

    /// <summary>Renders a whole PCB document (board) to an SVG file.</summary>
    /// <param name="settings">Optional view-side and layer-visibility settings; null renders a top view with every layer.</param>
    public async ValueTask RenderAsync(
        PcbDocument document,
        string path,
        RenderOptions? options = null,
        PcbRenderSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await RenderAsync(document, stream, options, settings, cancellationToken);
    }

    /// <summary>Renders a whole schematic document (sheet) to an SVG file.</summary>
    public async ValueTask RenderAsync(
        SchDocument document,
        string path,
        RenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await RenderAsync(document, stream, options, cancellationToken);
    }
}
