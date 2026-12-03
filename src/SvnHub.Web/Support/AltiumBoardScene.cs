using System.Globalization;
using System.Text;
using OriginalCircuit.Altium;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Altium.Rendering.Svg;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;

namespace SvnHub.Web.Support;

public static class AltiumBoardScene
{
    public const string ContentType = "application/vnd.svnhub.board+json";

    public static async Task<object> BuildAsync(byte[] bytes, long revision, CancellationToken ct)
    {
        using var input = new MemoryStream(bytes, writable: false);
        var board = new PcbDocReader(new AltiumReaderOptions
        {
            ReadEmbeddedPayloads = false
        }).Read(input, ct);
        var bounds = board.GetBoardBounds();
        if (bounds.Width <= Coord.Zero || bounds.Height <= Coord.Zero)
            throw new InvalidDataException("The board has no usable outline or geometry.");
        // Centre before sending floats to the GPU. Altium board origins can be metres away.
        var cx = (bounds.Min.X.ToMm() + bounds.Max.X.ToMm()) / 2;
        var cy = (bounds.Min.Y.ToMm() + bounds.Max.Y.ToMm()) / 2;
        double[] Point(CoordPoint p) => [p.X.ToMm() - cx, p.Y.ToMm() - cy];
        var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (board.BoardParameters?.TryGetValue("3DCONFIGURATION", out var settings) == true)
        {
            foreach (var field in settings.Split('`'))
            {
                var eq = field.IndexOf('=');
                if (eq > 0) config[field[..eq]] = field[(eq + 1)..].Trim();
            }
        }
        EdaColor ReadColor(string key, EdaColor fallback)
        {
            if (string.Equals(config.GetValueOrDefault("CFG3D.USESYSCOLORSFOR3D"), "TRUE", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(config.GetValueOrDefault("CFG3D." + key), out var bgr))
                return fallback;
            var alpha = double.TryParse(config.GetValueOrDefault("CFG3D." + key + "OPACITY"),
                CultureInfo.InvariantCulture, out var a) && double.IsFinite(a) ? (byte)Math.Round(Math.Clamp(a, 0, 1) * 255) : fallback.A;
            return EdaColor.FromArgb(alpha, (byte)bgr, (byte)(bgr >> 8), (byte)(bgr >> 16));
        }

        var core = ReadColor("BOARDCORECOLOR", PcbRealisticStyle.GreenEnig.SubstrateColor);
        var stack = board.GetStackup();
        async Task<object> Surface(PcbViewSide side)
        {
            var prefix = side == PcbViewSide.Top ? "TOP" : "BOT";
            var style = PcbRealisticStyle.GreenEnig.For(side);
            var paints = new Dictionary<uint, string>();
            EdaColor Material(string name, EdaColor color)
            {
                // Two materials may have the same document colour. Give each its own paint
                // during rendering, keeping alpha for translucent mask and opaque text knockouts.
                var id = (byte)(paints.Count + 1);
                paints.Add(id, $"var(--{name},#{color.R:x2}{color.G:x2}{color.B:x2})");
                return EdaColor.FromArgb(color.A, 0, 0, id);
            }
            style.SubstrateColor = Material("substrate", core with { A = 255 });
            style.SolderMaskColor = Material("mask", ReadColor(prefix + "SOLDERMASKCOLOR", style.SolderMaskColor));
            style.SilkscreenColor = Material("silk", ReadColor(prefix + "SILKSCREENCOLOR", style.SilkscreenColor));
            style.CopperColor = Material("copper", ReadColor("COPPERCOLOR", style.CopperColor));
            style.FinishColor = Material("copper", ReadColor("COPPERCOLOR", style.FinishColor));
            style.HoleColor = Material("drill", style.HoleColor);
            var background = Material("background", EdaColor.FromRgb(255, 255, 255));
            using var svg = new MemoryStream();
            // Vector coordinate precision, independent of the browser's texture size.
            var options = new RenderOptions { Width = 8192, Height = 8192, BackgroundColor = background };
            var renderer = new SvgRenderer { PaintByRgb = paints };
            await renderer.RenderRealisticAsync(board, svg, options, style, ct);
            var copperMm = stack?.ForLayer(side == PcbViewSide.Top ? 1 : 32)?.ThicknessMm;
            var maskMm = stack?.ForLayer(side == PcbViewSide.Top ? 37 : 38)?.ThicknessMm;
            return new
            {
                artwork = Encoding.UTF8.GetString(svg.GetBuffer(), 0, (int)svg.Length),
                copperMm = copperMm is > 0 ? copperMm.Value : 0.035,
                maskMm = maskMm is > 0 ? maskMm.Value : 0.015
            };
        }

        var byId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < board.Models.Count; i++)
            byId[board.Models[i].Id] = i;

        var bodies = new List<object>();
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in board.ComponentBodies.OfType<PcbComponentBody>().Where(b => b.Enabled && !b.IsKeepout))
        {
            var component = b.ComponentIndex >= 0 && b.ComponentIndex < board.Components.Count
                ? (PcbComponent)board.Components[b.ComponentIndex] : null;
            var name = component?.SourceDesignator ?? b.ModelName ?? b.Identifier ?? "Unnamed body";
            var index = byId.GetValueOrDefault(b.ModelId ?? "", -1);
            var baseZ = (b.ModelExtrudedMinZ ?? b.StandoffHeight).ToMm();
            var endZ = (b.ModelExtrudedMaxZ ?? b.OverallHeight).ToMm();
            bool extruded = b.ModelType == 0 && endZ > baseZ && b.Outline.Count >= 3;
            if (index < 0 && !extruded)
            {
                missing.Add(name);
                continue;
            }
            bodies.Add(new
            {
                name, component = b.ComponentIndex, model = index, bottom = b.BodyProjection == 1,
                position = Point(b.Model2DLocation), dz = b.Model3DDz.ToMm(),
                rotation = new[] { b.Model3DRotX, b.Model3DRotY, b.Model3DRotZ }, rotation2D = b.Model2DRotation,
                color = Rgb(b.BodyColor3D), opacity = Math.Clamp(b.BodyOpacity3D, 0, 1), b.OverrideColor,
                outline = extruded ? b.Outline.Select(Point).ToArray() : null, baseZ, endZ
            });
        }
        var holes = board.Pads.OfType<PcbPad>().Where(p => p.HoleSize > Coord.Zero)
            .Select(p => new { position = Point(p.Location), diameter = p.HoleSize.ToMm(), kind = (int)p.HoleType,
                length = Coord.FromRaw(p.HoleSlotLength).ToMm(), rotation = p.Rotation + p.HoleRotation })
            .Concat(board.Vias.OfType<PcbVia>().Where(v => v.HoleSize > Coord.Zero && v.StartLayer == 1 && v.EndLayer == 32)
                .Select(v => new { position = Point(v.Location), diameter = v.HoleSize.ToMm(), kind = 0, length = 0d, rotation = 0d }));
        var thickness = stack?.TotalThicknessMm;
        return new
        {
            width = bounds.Width.ToMm(), height = bounds.Height.ToMm(),
            hasStackThickness = thickness is > 0,
            thickness = thickness is > 0 ? thickness.Value : 1.6,
            outline = board.GetBoardOutline().Select(Point), cutouts = board.Regions.OfType<PcbRegion>()
                .Where(r => r.IsBoardCutout == true && r.Outline.Count >= 3).Select(r => r.Outline.Select(Point)),
            holes, bodies, revision, missing, coreColor = (core.R << 16) | (core.G << 8) | core.B,
            coreOpacity = core.A / 255d, top = await Surface(PcbViewSide.Top), bottom = await Surface(PcbViewSide.Bottom)
        };
    }

    private static int Rgb(int bgr) => ((bgr & 255) << 16) | (bgr & 0xff00) | (bgr >> 16 & 255);
}
