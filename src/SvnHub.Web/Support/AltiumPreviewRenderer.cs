using System.Text;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Project;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Altium.Rendering.Svg;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Rendering;

namespace SvnHub.Web.Support;

public sealed class AltiumPreviewRenderer
{
    internal const int DefaultWidth = 1600;
    internal const int DefaultHeight = 1200;
    private readonly AltiumSvgFontEmbedder _fontEmbedder;

    public AltiumPreviewRenderer(AltiumSvgFontEmbedder fontEmbedder)
    {
        _fontEmbedder = fontEmbedder;
    }

    public async Task<string> RenderSvgAsync(
        byte[] bytes,
        string path,
        AltiumPreviewSide side,
        CancellationToken cancellationToken = default,
        AltiumProject? project = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var kind = AltiumPreviewFileClassifier.GetKind(path);
        if (kind == AltiumPreviewKind.PcbDocument)
            return RenderBoardSvg(AltiumBoardCache.Read(bytes, cancellationToken), side, cancellationToken);
        if (kind != AltiumPreviewKind.SchematicDocument)
            throw new InvalidOperationException("This file type is not supported by the Altium preview renderer.");
        await using var input = new MemoryStream(bytes, writable: false);
        await using var output = new MemoryStream();
        var schematic = new SchDocReader().Read(input);
        schematic.FilePath = path.Replace('\\', '/');
        schematic.FileName = Path.GetFileName(schematic.FilePath);
        schematic.ProjectFileName = Path.GetFileName(project?.FilePath);
        schematic.ProjectNetColors = project?.ReadNetColors();
        var schematicRenderer = new SvgRenderer { SchematicFontEmScale = _fontEmbedder.GetSchematicEmScale };
        await schematicRenderer.RenderAsync(schematic, output, PreviewOptions(), cancellationToken);
        return _fontEmbedder.EmbedUsedFonts(ReadSvg(output));
    }

    public static string RenderBoardSvg(PcbDocument board, AltiumPreviewSide side, CancellationToken ct)
    {
        var style = new AltiumBoardColors(board).ForSide(ToPcbViewSide(side));
        using var trueType = new AltiumPcbTrueTypeLayout(board);
        var drills = new AltiumBoardDrills(board, mesh: false, ct);
        var renderer = new SvgRenderer { PcbTextLayout = trueType.Layout, Drills = drills.Artwork(style.ViewSide) };
        return renderer.RenderRealisticSvg(board, PreviewOptions(), style, ct);
    }

    private static RenderOptions PreviewOptions() => new() { Width = DefaultWidth, Height = DefaultHeight, AutoZoom = true };

    private static string ReadSvg(MemoryStream output)
    {
        var bytes = output.GetBuffer().AsSpan(0, (int)output.Length);
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        return Encoding.UTF8.GetString(bytes);
    }

    private static PcbViewSide ToPcbViewSide(AltiumPreviewSide side) =>
        side == AltiumPreviewSide.Bottom ? PcbViewSide.Bottom : PcbViewSide.Top;
}

public enum AltiumPreviewSide
{
    Top,
    Bottom,
}
