using System.Globalization;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Eda.Primitives;

namespace SvnHub.Web.Support;

internal sealed class AltiumBoardColors
{
    private readonly Dictionary<string, string> _settings = new(StringComparer.OrdinalIgnoreCase);

    public AltiumBoardColors(PcbDocument board)
    {
        if (board.BoardParameters?.TryGetValue("3DCONFIGURATION", out var settings) == true)
        {
            foreach (var field in settings.Split('`'))
            {
                var separator = field.IndexOf('=');
                if (separator > 0) _settings[field[..separator]] = field[(separator + 1)..].Trim();
            }
        }

        if (string.Equals(_settings.GetValueOrDefault("CFG3D.USESYSCOLORSFOR3D"), "TRUE", StringComparison.OrdinalIgnoreCase))
            _settings.Clear();

        Core = Read("BOARDCORECOLOR", PcbRealisticStyle.GreenEnig.SubstrateColor);
        Finish = Read("COPPERCOLOR", PcbRealisticStyle.GreenEnig.FinishColor);
    }

    public EdaColor Core { get; }
    public EdaColor Finish { get; }

    public double SolderMaskOpacity(PcbViewSide side) =>
        ReadOpacity(side == PcbViewSide.Top ? "TOPSOLDERMASKCOLOR" : "BOTSOLDERMASKCOLOR",
            PcbRealisticStyle.GreenEnig.SolderMaskColor.A);

    public PcbRealisticStyle ForSide(PcbViewSide side)
    {
        var prefix = side == PcbViewSide.Top ? "TOP" : "BOT";
        var style = PcbRealisticStyle.GreenEnig;
        style.ViewSide = side;
        style.SubstrateColor = Core;
        style.SolderMaskColor = Read(prefix + "SOLDERMASKCOLOR", style.SolderMaskColor);
        style.SilkscreenColor = Read(prefix + "SILKSCREENCOLOR", style.SilkscreenColor);
        style.CopperColor = Read("COPPERCOLOR", style.CopperColor);
        style.FinishColor = Finish;
        return style;
    }

    private EdaColor Read(string key, EdaColor fallback)
    {
        var field = "CFG3D." + key;
        if (!int.TryParse(_settings.GetValueOrDefault(field), CultureInfo.InvariantCulture, out var bgr))
            return fallback;

        var alpha = (byte)Math.Round(ReadOpacity(key, fallback.A) * 255);
        return EdaColor.FromArgb(alpha, (byte)bgr, (byte)(bgr >> 8), (byte)(bgr >> 16));
    }

    private double ReadOpacity(string key, byte fallback) =>
        double.TryParse(_settings.GetValueOrDefault("CFG3D." + key + "OPACITY"), CultureInfo.InvariantCulture, out var opacity)
        && double.IsFinite(opacity) ? Math.Clamp(opacity, 0, 1) : fallback / 255d;
}
