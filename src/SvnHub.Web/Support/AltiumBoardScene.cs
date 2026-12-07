using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Altium.Rendering.Svg;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;

namespace SvnHub.Web.Support;

public static class AltiumBoardScene
{
    public const string ContentType = "application/vnd.svnhub.board+json";

    public static Task<object> BuildAsync(byte[] bytes, long revision, CancellationToken ct) =>
        Task.FromResult(Build(AltiumBoardCache.Read(bytes, ct), revision, ct));

    internal static object Build(PcbDocument board, long revision, CancellationToken ct)
    {
        var bounds = board.GetBoardBounds();
        if (bounds.Width <= Coord.Zero || bounds.Height <= Coord.Zero)
            throw new InvalidDataException("The board has no usable outline or geometry.");
        // Centre before sending floats to the GPU. Altium board origins can be metres away.
        var cx = bounds.Center.X.ToMm();
        var cy = bounds.Center.Y.ToMm();
        double[] Point(CoordPoint p) => [p.X.ToMm() - cx, p.Y.ToMm() - cy];
        using var trueType = new AltiumPcbTrueTypeLayout(board);
        var colors = new AltiumBoardColors(board);
        var drills = new AltiumBoardDrills(board, mesh: true, ct);
        var milling = PcbBoardMilling.Read(board);
        var outline = board.GetBoardOutline();
        var core = colors.Core;
        var stack = board.GetStackup();
        object Surface(PcbViewSide side)
        {
            var style = colors.ForSide(side);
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
            style.SolderMaskColor = Material("mask", style.SolderMaskColor);
            style.SilkscreenColor = Material("silk", style.SilkscreenColor);
            style.CopperColor = Material("copper", style.CopperColor);
            style.FinishColor = Material("copper", style.FinishColor);
            style.HoleColor = Material("drill", style.HoleColor);
            var background = Material("background", EdaColor.FromRgb(255, 255, 255));
            // Vector coordinate precision, independent of the browser's texture size.
            var options = new RenderOptions { Width = 8192, Height = 8192, BackgroundColor = background };
            var renderer = new SvgRenderer
            {
                PaintByRgb = paints, PcbTextLayout = trueType.Layout,
                Drills = drills.Artwork(side), IncludeContourNormals = true, Milling = milling
            };
            var copperMm = stack?.ForLayer(side == PcbViewSide.Top ? 1 : 32)?.ThicknessMm;
            var maskMm = stack?.ForLayer(side == PcbViewSide.Top ? 37 : 38)?.ThicknessMm;
            return new
            {
                artwork = renderer.RenderRealisticSvg(board, options, style, ct),
                maskOpacity = colors.SolderMaskOpacity(side),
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
        var thickness = stack?.TotalThicknessMm;
        var profile = AltiumBoardProfile.Build(board, bounds, milling, ct);
        return new
        {
            width = bounds.Width.ToMm(), height = bounds.Height.ToMm(),
            hasStackThickness = thickness is > 0,
            thickness = thickness is > 0 ? thickness.Value : 1.6,
            hasOutline = outline.Count >= 3, profile = profile.Rings, profileCurves = profile.Curves,
            holes = drills.Holes, bodies, revision, missing, coreColor = (core.R << 16) | (core.G << 8) | core.B,
            platingColor = (colors.Finish.R << 16) | (colors.Finish.G << 8) | colors.Finish.B,
            top = Surface(PcbViewSide.Top), bottom = Surface(PcbViewSide.Bottom)
        };
    }

    private static int Rgb(int bgr) => ((bgr & 255) << 16) | (bgr & 0xff00) | (bgr >> 16 & 255);
}
