using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using OriginalCircuit.Altium.Rendering;
using SkiaSharp;

namespace SvnHub.Web.Support;

public sealed class AltiumSvgFontEmbedder
{
    private const string TypeAFontFamily = "GOST type A";
    private const string TypeAuFontFamily = "GOST type AU";
    private const string TypeBFontFamily = "GOST type B";
    private const string TypeBuFontFamily = "GOST type BU";
    private sealed record EmbeddedFont(string DataUrl, double EmScale);
    private readonly Lazy<EmbeddedFont> _typeA;
    private readonly Lazy<EmbeddedFont> _typeB;

    public AltiumSvgFontEmbedder(IWebHostEnvironment environment)
    {
        _typeA = new(() => ReadEmbeddedFont(environment, "OpenGostTypeA-Regular.ttf"));
        _typeB = new(() => ReadEmbeddedFont(environment, "OpenGostTypeB-Regular.ttf"));
    }

    internal double GetSchematicEmScale(SchFontInfo font)
    {
        var family = font.FontName;
        if (family.Equals(TypeAFontFamily, StringComparison.OrdinalIgnoreCase) ||
            family.Equals(TypeAuFontFamily, StringComparison.OrdinalIgnoreCase))
            return _typeA.Value.EmScale;
        if (family.Equals(TypeBFontFamily, StringComparison.OrdinalIgnoreCase) ||
            family.Equals(TypeBuFontFamily, StringComparison.OrdinalIgnoreCase))
            return _typeB.Value.EmScale;

        var style = (font.Bold, font.Italic) switch
        {
            (true, true) => SKFontStyle.BoldItalic,
            (true, false) => SKFontStyle.Bold,
            (false, true) => SKFontStyle.Italic,
            _ => SKFontStyle.Normal
        };
        using var face = SKFontManager.Default.MatchFamily(family, style);
        return GetEmScale(face);
    }

    private static double GetEmScale(SKTypeface? face)
    {
        if (face == null || face.UnitsPerEm <= 0) return 1;

        // OpenType OS/2 uses unsigned Windows cell metrics, or signed typographic
        // ascender/descender when the face opts into USE_TYPO_METRICS.
        const uint os2Tag = 0x4F532F32;
        const uint hheaTag = 0x68686561;
        int height = 0;
        if (face.TryGetTableData(os2Tag, out var os2) && os2.Length >= 78)
        {
            var selection = BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(62));
            if ((selection & (1 << 7)) != 0)
                height = BinaryPrimitives.ReadInt16BigEndian(os2.AsSpan(68)) - BinaryPrimitives.ReadInt16BigEndian(os2.AsSpan(70));
            if (height <= 0)
                height = BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(74)) + BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(76));
        }
        if (height <= 0 && face.TryGetTableData(hheaTag, out var hhea) && hhea.Length >= 8)
            height = BinaryPrimitives.ReadInt16BigEndian(hhea.AsSpan(4)) - BinaryPrimitives.ReadInt16BigEndian(hhea.AsSpan(6));

        return height > 0 ? (double)face.UnitsPerEm / height : 1;
    }

    public string EmbedUsedFonts(string svg)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(svg);

        if (svg[0] == '\uFEFF')
        {
            svg = svg[1..];
        }

        var document = XDocument.Parse(svg, LoadOptions.PreserveWhitespace);
        var root = document.Root
            ?? throw new InvalidOperationException("The generated SVG has no root element.");
        var fontFamilies = root
            .DescendantsAndSelf()
            .Attributes("font-family")
            .Select(attribute => attribute.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var css = new StringBuilder();
        if (fontFamilies.Contains(TypeAFontFamily))
        {
            AppendFontFace(css, TypeAFontFamily, _typeA.Value.DataUrl);
        }

        if (fontFamilies.Contains(TypeAuFontFamily))
        {
            AppendFontFace(css, TypeAuFontFamily, _typeA.Value.DataUrl);
        }

        if (fontFamilies.Contains(TypeBFontFamily))
        {
            AppendFontFace(css, TypeBFontFamily, _typeB.Value.DataUrl);
        }

        if (fontFamilies.Contains(TypeBuFontFamily))
        {
            AppendFontFace(css, TypeBuFontFamily, _typeB.Value.DataUrl);
        }

        if (css.Length == 0)
        {
            return svg;
        }

        var svgNamespace = root.Name.Namespace;
        var definitions = root.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "defs");
        if (definitions is null)
        {
            definitions = new XElement(svgNamespace + "defs");
            root.AddFirst(definitions);
        }

        definitions.AddFirst(
            new XElement(
                svgNamespace + "style",
                new XAttribute("type", "text/css"),
                new XCData(css.ToString())));

        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static EmbeddedFont ReadEmbeddedFont(IWebHostEnvironment environment, string fileName)
    {
        var relativePath = Path.Combine("fonts", "opengost", fileName).Replace('\\', '/');
        var fileInfo = environment.WebRootFileProvider.GetFileInfo(relativePath);
        if (fileInfo.Exists)
        {
            using var stream = fileInfo.CreateReadStream();
            return LoadEmbeddedFont(stream);
        }

        var candidateRoots = new[]
        {
            environment.WebRootPath,
            Path.Combine(environment.ContentRootPath, "wwwroot"),
            Path.Combine(Directory.GetCurrentDirectory(), "src", "SvnHub.Web", "wwwroot"),
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        };

        foreach (var root in candidateRoots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            var path = Path.Combine(root!, "fonts", "opengost", fileName);
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                return LoadEmbeddedFont(stream);
            }
        }

        throw new FileNotFoundException(
            $"Altium preview font '{fileName}' was not found under wwwroot/fonts/opengost.");
    }

    private static EmbeddedFont LoadEmbeddedFont(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var url = $"data:font/ttf;base64,{Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length)}";
        buffer.Position = 0;
        using var face = SKTypeface.FromStream(buffer);
        return new EmbeddedFont(url, GetEmScale(face));
    }

    private static void AppendFontFace(StringBuilder css, string fontFamily, string dataUrl)
    {
        css.Append("@font-face{font-family:\"")
            .Append(fontFamily)
            .Append("\";src:url(\"")
            .Append(dataUrl)
            .Append("\") format(\"truetype\");font-style:normal;font-weight:400;}\n");
    }
}
