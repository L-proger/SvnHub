namespace OriginalCircuit.Altium.Rendering;

/// <summary>
/// Describes a font entry from a schematic document's font table.
/// </summary>
public sealed record SchFontInfo(string FontName, double Size, bool Bold, bool Italic)
{
    /// <summary>Font em divided by the height of its schematic text cell.</summary>
    public double EmScale { get; init; } = 1;
}
