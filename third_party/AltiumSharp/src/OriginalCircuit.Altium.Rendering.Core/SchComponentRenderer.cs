using OriginalCircuit.Altium.Connectivity;
using OriginalCircuit.Altium.Models;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models;
using OriginalCircuit.Eda.Models.Sch;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using PinElectricalType = OriginalCircuit.Altium.Models.Sch.PinElectricalType;

namespace OriginalCircuit.Altium.Rendering;

/// <summary>
/// Renders schematic component primitives to an IRenderContext.
/// Uses interface properties only — no concrete type casts.
/// </summary>
public sealed class SchComponentRenderer
{
    private readonly CoordTransform _transform;
    private SchComponent? _currentComponent;
    private string? _projectFileName;

    // True while drawing a component instance placed on a sheet (vs. a bare library-symbol preview).
    private bool _renderingPlacedInstance;

    // Document-level context used to resolve title-block special strings (=Title, =Revision, …).
    private IReadOnlyDictionary<string, string>? _documentParameters;

    // The document's harness colour (from its signal-harness bundles); harness ports use it instead of
    // their stored yellow port colour. 0 when the document has no harnesses.
    private uint _harnessBundleColor;

    /// <summary>
    /// File name of the document being rendered (e.g. <c>DAC.SchDoc</c>). Used to resolve the
    /// <c>=DocumentName</c> title-block special string. Optional.
    /// </summary>
    public string? DocumentFileName { get; set; }

    /// <summary>
    /// Full path of the document being rendered. Used to resolve the
    /// <c>=DocumentFullPathAndName</c> title-block special string. Optional.
    /// </summary>
    public string? DocumentFullPath { get; set; }

    private const double DefaultLineWidth = 1.0;
    private static readonly Coord HairlineWidth = Coord.FromMils(1);
    private static readonly Coord ElectricalStrokeWidth = Coord.FromMils(10);
    private static readonly Coord AutoJunctionDiameter = Coord.FromMils(40);
    private const double DefaultFontSize = 10.0;
    // One stored size unit specifies a 10-mil font cell on the sheet.
    private const double PointToMils = 10.0;
    private const uint DefaultWireColor = ColorHelper.DarkBlue;
    private const uint DefaultJunctionColor = ColorHelper.Navy;
    private const uint DefaultBusColor = ColorHelper.Navy;

    /// <summary>
    /// Font table from the schematic document header. When set, FontId-based
    /// lookups will use the correct font name, size, and style.
    /// </summary>
    public IReadOnlyList<SchFontInfo>? Fonts { get; set; }

    /// <summary>
    /// Populates <see cref="Fonts"/> from a component's parsed font table so text is drawn with the
    /// correct family, point size and style instead of the Arial-10 fallback.
    /// </summary>
    /// <param name="fonts">Font definitions from the schematic header (1-based FontId order).</param>
    public void SetFonts(IReadOnlyList<SchFontDefinition>? fonts) => SetFonts(fonts, null);

    /// <summary>Loads the font table and resolves each face's rendering metrics once per sheet.</summary>
    /// <param name="fonts">Font definitions in 1-based FontId order.</param>
    /// <param name="getEmScale">Resolves the em-to-cell height ratio of the rendered font face.</param>
    public void SetFonts(IReadOnlyList<SchFontDefinition>? fonts, Func<SchFontInfo, double>? getEmScale)
    {
        if (fonts is not { Count: > 0 })
        {
            Fonts = getEmScale is null ? null : [WithMetrics(new SchFontInfo("Arial", DefaultFontSize, false, false))];
            return;
        }

        Fonts = fonts.Select(f => WithMetrics(new SchFontInfo(
            string.IsNullOrWhiteSpace(f.Name) ? "Arial" : f.Name, f.Size, f.Bold, f.Italic))).ToArray();

        SchFontInfo WithMetrics(SchFontInfo font) =>
            getEmScale is null ? font : font with { EmScale = getEmScale(font) };
    }

    /// <summary>
    /// The document's system (default) font as a 1-based index into <see cref="Fonts"/>. Text objects
    /// that carry no FontId (pins, sheet entries) resolve to this rather than the first table entry.
    /// 0 means "use the first entry" (the per-component/library fallback).
    /// </summary>
    public int SystemFontId { get; set; }

    /// <summary>
    /// When set, only primitives belonging to this part ID will be rendered.
    /// Use 0 or null to render all parts.
    /// </summary>
    public int? PartFilter { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="SchComponentRenderer"/> with the specified coordinate transform.
    /// </summary>
    /// <param name="transform">The coordinate transform used to map world coordinates to screen coordinates.</param>
    public SchComponentRenderer(CoordTransform transform)
    {
        _transform = transform ?? throw new ArgumentNullException(nameof(transform));
    }

    /// <summary>
    /// Renders all visible primitives of a schematic component to the specified context.
    /// </summary>
    /// <param name="component">The schematic component to render.</param>
    /// <param name="context">The render context to draw into.</param>
    public void Render(SchComponent component, IRenderContext context)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(context);

        _currentComponent = component;
        try
        {
            RenderComponentBody(component, context);

            // Lines and curves
            foreach (var line in component.Lines.Cast<SchLine>())
                if (IsPartVisible(line)) RenderLine(context, line);
            foreach (var arc in component.Arcs.Cast<SchArc>())
                if (IsPartVisible(arc)) RenderArc(context, arc);
            foreach (var ellipticalArc in component.EllipticalArcs.Cast<SchEllipticalArc>())
                if (IsPartVisible(ellipticalArc)) RenderEllipticalArc(context, ellipticalArc);
            foreach (var polyline in component.Polylines.Cast<SchPolyline>())
                if (IsPartVisible(polyline)) RenderPolyline(context, polyline);
            foreach (var bezier in component.Beziers.Cast<SchBezier>())
                if (IsPartVisible(bezier)) RenderBezier(context, bezier);
            foreach (var wire in component.Wires.Cast<SchWire>())
                if (IsPartVisible(wire)) RenderWire(context, wire);

            // Connection points
            foreach (var junction in component.Junctions.Cast<SchJunction>())
                if (IsPartVisible(junction)) RenderJunction(context, junction);

            // Pins
            foreach (var pin in component.Pins.Cast<SchPin>())
                if (IsPartVisible(pin)) RenderPin(context, pin);

            // Text/labels on top
            foreach (var label in component.Labels.Cast<SchLabel>())
                if (IsPartVisible(label)) RenderLabel(context, label);
            foreach (var parameter in component.Parameters.Cast<SchParameter>())
                if (IsPartVisible(parameter)) RenderParameter(context, parameter);
            foreach (var netLabel in component.NetLabels.Cast<SchNetLabel>())
                if (IsPartVisible(netLabel)) RenderNetLabel(context, netLabel);
            foreach (var powerObj in component.PowerObjects.Cast<SchPowerObject>())
                if (IsPartVisible(powerObj)) RenderPowerObject(context, powerObj);
            foreach (var symbol in component.Symbols.Cast<SchSymbol>())
                if (IsPartVisible(symbol)) RenderSymbol(context, symbol);
        }
        finally
        {
            _currentComponent = null;
        }
    }

    // ── Pin ─────────────────────────────────────────────────────────

    private void RenderComponentBody(SchComponent component, IRenderContext context)
    {
        // IndexInSheet orders overlapping body graphics across primitive types.
        // Stable sorting preserves the previous paint order for symbols without indices.
        IPrimitive[] shapes =
        [
            ..component.Images, ..component.Polygons, ..component.Rectangles,
            ..component.RoundedRectangles, ..component.Ellipses, ..component.Pies, ..component.TextFrames
        ];
        foreach (var shape in shapes.Where(IsPartVisible).OrderBy(shape => shape switch
        {
            SchImage image => image.IndexInSheet,
            SchPolygon polygon => polygon.IndexInSheet,
            SchRectangle rect => rect.IndexInSheet,
            SchRoundedRectangle rounded => rounded.IndexInSheet,
            SchEllipse ellipse => ellipse.IndexInSheet,
            SchPie pie => pie.IndexInSheet,
            SchTextFrame frame => frame.IndexInSheet,
            _ => 0
        }))
        {
            RenderGraphic(context, shape);
        }
    }

    /// <summary>
    /// Renders a schematic pin, including its line, electrical type symbol, name, and designator.
    /// </summary>
    public void RenderPin(IRenderContext context, SchPin pin)
    {
        if (pin.IsHidden) return;

        var (sx, sy) = _transform.WorldToScreen(pin.Location.X, pin.Location.Y);
        var pinLength = _transform.ScaleValue(pin.Length);
        var color = GetArgbColor(pin.Color);

        // Location is at the component body. The pin extends out to the connection point.
        double ex = sx, ey = sy;
        switch (pin.Orientation)
        {
            case PinOrientation.Right: ex = sx + pinLength; break;
            case PinOrientation.Left:  ex = sx - pinLength; break;
            case PinOrientation.Up:    ey = sy - pinLength; break;
            case PinOrientation.Down:  ey = sy + pinLength; break;
        }

        context.DrawLine(sx, sy, ex, ey, color, _transform.ScaleValue(ElectricalStrokeWidth));

        // The electrical direction arrows sit on the lead next to the component body.
        RenderPinElectricalSymbol(context, pin.ElectricalType, sx, sy, pin.Orientation, color);

        if (!pin.ShowName && !pin.ShowDesignator) return;

        // Lay out text from the body end of the lead. Vertical labels read bottom to top
        // on both sides of the component. In this frame a positive X points right or up.
        var outward = pin.Orientation is PinOrientation.Right or PinOrientation.Up ? 1 : -1;
        context.SaveState();
        try
        {
            context.Translate(sx, sy);
            if (pin.Orientation is PinOrientation.Up or PinOrientation.Down)
                context.Rotate(-90);

            if (pin.ShowName && !string.IsNullOrEmpty(pin.Name))
            {
                var customFont = pin.NameFontMode == 1;
                var fontId = customFont ? pin.NameCustomFontId : 0;
                var font = GetFont(fontId);
                var fontSize = GetFontSize(fontId);
                var nameColor = customFont ? GetArgbColor(pin.NameCustomColor) : color;
                var margin = pin.NamePositionMode == 1 ? pin.NameCustomPositionMargin : 5;
                var x = -outward * _transform.ScaleValue(Coord.FromMils(10.0 * margin));
                var options = new TextRenderOptions
                {
                    FontFamily = font.FontName,
                    Bold = font.Bold,
                    Italic = font.Italic,
                    HorizontalAlignment = outward > 0 ? TextHAlign.Right : TextHAlign.Left,
                    VerticalAlignment = TextVAlign.Middle
                };
                var name = FixTextEncoding(pin.Name);
                context.DrawText(OverlineHelper.GetDisplayText(name), x, 0, fontSize, nameColor,
                    options with { Overlines = OverlineHelper.GetRanges(name) });
            }

            if (pin.ShowDesignator && !string.IsNullOrEmpty(pin.Designator))
            {
                var customFont = pin.DesignatorFontMode == 1;
                var fontId = customFont ? pin.DesignatorCustomFontId : 0;
                var font = GetFont(fontId);
                var numberColor = customFont ? GetArgbColor(pin.DesignatorCustomColor) : color;
                var margin = pin.DesignatorPositionMode == 1 ? pin.DesignatorCustomPositionMargin : 8;
                var x = outward * _transform.ScaleValue(Coord.FromMils(10.0 * margin));
                var y = -_transform.ScaleValue(Coord.FromMils(20));
                context.DrawText(pin.Designator, x, y, GetFontSize(fontId), numberColor, new TextRenderOptions
                {
                    FontFamily = font.FontName,
                    Bold = font.Bold,
                    Italic = font.Italic,
                    HorizontalAlignment = outward > 0 ? TextHAlign.Left : TextHAlign.Right,
                    VerticalAlignment = TextVAlign.Baseline
                });
            }
        }
        finally
        {
            context.RestoreState();
        }
    }

    private void RenderPinElectricalSymbol(IRenderContext context, PinElectricalType type,
        double x, double y, PinOrientation orientation, uint color)
    {
        if (type is not (PinElectricalType.Input or PinElectricalType.Output or PinElectricalType.InputOutput))
            return;

        var length = _transform.ScaleValue(Coord.FromMils(60));
        var halfHeight = _transform.ScaleValue(Coord.FromMils(20));
        var outline = _transform.ScaleValue(HairlineWidth);

        // Local +X runs from the body to the free end of the pin.
        context.SaveState();
        context.Translate(x, y);
        context.Rotate(-90 * (int)orientation);
        if (type is PinElectricalType.Input or PinElectricalType.InputOutput)
            DrawArrow(0, length);
        if (type is PinElectricalType.Output or PinElectricalType.InputOutput)
        {
            var baseX = type == PinElectricalType.InputOutput ? length + _transform.ScaleValue(Coord.FromMils(10)) : 0;
            DrawArrow(baseX + length, baseX);
        }
        context.RestoreState();

        void DrawArrow(double tipX, double baseX)
        {
            ReadOnlySpan<double> xs = [tipX, baseX, baseX];
            ReadOnlySpan<double> ys = [0, -halfHeight, halfHeight];
            context.FillPolygon(xs, ys, 0xFFFFFFFF);
            context.DrawPolygon(xs, ys, color, outline);
        }
    }

    // ── Line ────────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic line primitive with its color, width, and dash style.
    /// </summary>
    public void RenderLine(IRenderContext context, SchLine line)
    {
        var (x1, y1) = _transform.WorldToScreen(line.Start.X, line.Start.Y);
        var (x2, y2) = _transform.WorldToScreen(line.End.X, line.End.Y);

        var color = GetArgbColor(line.Color);
        var lineWidth = ScaleStrokeWidth(line.Width);
        var style = MapSchLineStyle(line.LineStyle);

        context.DrawLine(x1, y1, x2, y2, color, lineWidth, style);
    }

    // ── Rectangle ───────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic rectangle with optional fill and border.
    /// </summary>
    public void RenderRectangle(IRenderContext context, SchRectangle rect)
    {
        var (x1, y1) = _transform.WorldToScreen(rect.Corner1.X, rect.Corner1.Y);
        var (x2, y2) = _transform.WorldToScreen(rect.Corner2.X, rect.Corner2.Y);

        var x = Math.Min(x1, x2);
        var y = Math.Min(y1, y2);
        var w = Math.Abs(x2 - x1);
        var h = Math.Abs(y2 - y1);

        var borderColor = GetArgbColor(rect.Color);
        var lineWidth = GetRectangleLineWidth(rect.LineWidth, rect.IsFilled);

        if (rect.IsFilled)
        {
            var fillColor = GetShapeFillColor(rect.FillColor, rect.IsTransparent);
            context.FillRectangle(x, y, w, h, fillColor);
        }

        context.DrawRectangle(x, y, w, h, borderColor, lineWidth);
    }

    // ── Arc ─────────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic arc or full circle based on start and end angles.
    /// </summary>
    public void RenderArc(IRenderContext context, SchArc arc)
    {
        var (cx, cy) = _transform.WorldToScreen(arc.Center.X, arc.Center.Y);
        var r = _transform.ScaleValue(arc.Radius);
        var color = GetArgbColor(arc.Color);
        var lineWidth = ScaleStrokeWidth(arc.Width);

        var sweep = ComputeSweep(arc.StartAngle, arc.EndAngle);

        // Full circle detection
        if (Math.Abs(sweep - 360) < 1e-5)
        {
            context.DrawEllipse(cx, cy, r, r, color, lineWidth);
        }
        else
        {
            context.DrawArc(cx, cy, r, r, -arc.StartAngle, -sweep, color, lineWidth);
        }
    }

    // ── Wire ────────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic wire as a polyline through its vertices.
    /// </summary>
    public void RenderWire(IRenderContext context, SchWire wire)
    {
        var color = wire.Color != 0 ? ColorHelper.BgrToArgb(wire.Color) : DefaultWireColor;
        DrawWireStroke(context, wire, color, ScaleStrokeWidth(wire.Width), MapSchLineStyleEnum(wire.LineStyle));
    }

    private void DrawWireStroke(IRenderContext context, SchWire wire, uint color, double lineWidth, LineStyle style)
    {
        if (wire.Vertices.Count < 2) return;
        var xs = new double[wire.Vertices.Count];
        var ys = new double[wire.Vertices.Count];
        for (int i = 0; i < wire.Vertices.Count; i++)
            (xs[i], ys[i]) = _transform.WorldToScreen(wire.Vertices[i].X, wire.Vertices[i].Y);

        context.DrawPolyline(xs, ys, color, lineWidth, style);
    }

    // ── Polyline ────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic polyline with optional start and end line shapes (arrows, circles, etc.).
    /// </summary>
    public void RenderPolyline(IRenderContext context, SchPolyline polyline)
    {
        if (polyline.Vertices.Count < 2) return;

        var color = GetArgbColor(polyline.Color);
        var lineWidth = ScaleStrokeWidth(polyline.Width);
        var style = MapSchLineStyleEnum(polyline.LineStyle);

        var xs = new double[polyline.Vertices.Count];
        var ys = new double[polyline.Vertices.Count];
        for (int i = 0; i < polyline.Vertices.Count; i++)
            (xs[i], ys[i]) = _transform.WorldToScreen(polyline.Vertices[i].X, polyline.Vertices[i].Y);

        context.DrawPolyline(xs, ys, color, lineWidth, style);

        // Line end shapes
        if (polyline.StartLineShape != 0 || polyline.EndLineShape != 0)
        {
            double shapeSize = polyline.LineShapeSize * lineWidth;
            if (shapeSize < 3) shapeSize = 3;

            if (polyline.StartLineShape != 0 && xs.Length >= 2)
            {
                RenderLineEndShape(context, xs[0], ys[0], xs[1], ys[1],
                    polyline.StartLineShape, shapeSize, color);
            }
            if (polyline.EndLineShape != 0 && xs.Length >= 2)
            {
                int last = xs.Length - 1;
                RenderLineEndShape(context, xs[last], ys[last], xs[last - 1], ys[last - 1],
                    polyline.EndLineShape, shapeSize, color);
            }
        }
    }

    private static void RenderLineEndShape(IRenderContext context, double tipX, double tipY,
        double prevX, double prevY, int shape, double size, uint color)
    {
        // Calculate direction from previous point to tip
        var dx = tipX - prevX;
        var dy = tipY - prevY;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 0.001) return;
        dx /= len;
        dy /= len;

        // Perpendicular
        var px = -dy;
        var py = dx;

        switch (shape)
        {
            case 1: // Arrow (open)
                context.DrawLine(tipX, tipY, tipX - dx * size + px * size * 0.5, tipY - dy * size + py * size * 0.5, color, 1);
                context.DrawLine(tipX, tipY, tipX - dx * size - px * size * 0.5, tipY - dy * size - py * size * 0.5, color, 1);
                break;
            case 2: // Solid arrow (filled triangle)
                var axs = new[] { tipX, tipX - dx * size + px * size * 0.5, tipX - dx * size - px * size * 0.5 };
                var ays = new[] { tipY, tipY - dy * size + py * size * 0.5, tipY - dy * size - py * size * 0.5 };
                context.FillPolygon(axs, ays, color);
                break;
            case 3: // Tail
                context.DrawLine(tipX - px * size * 0.5, tipY - py * size * 0.5,
                    tipX + px * size * 0.5, tipY + py * size * 0.5, color, 1);
                break;
            case 4: // Solid tail
                context.DrawLine(tipX - px * size * 0.5, tipY - py * size * 0.5,
                    tipX + px * size * 0.5, tipY + py * size * 0.5, color, 2);
                break;
            case 5: // Circle
                context.DrawEllipse(tipX, tipY, size * 0.4, size * 0.4, color, 1);
                break;
            case 6: // Square
                context.DrawRectangle(tipX - size * 0.3, tipY - size * 0.3, size * 0.6, size * 0.6, color, 1);
                break;
        }
    }

    // ── Polygon ─────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic polygon with optional fill and border.
    /// </summary>
    public void RenderPolygon(IRenderContext context, SchPolygon polygon)
    {
        if (polygon.Vertices.Count < 3) return;

        var borderColor = GetArgbColor(polygon.Color);
        var lineWidth = GetShapeLineWidth(polygon.LineWidth, polygon.IsFilled);

        var xs = new double[polygon.Vertices.Count];
        var ys = new double[polygon.Vertices.Count];
        for (int i = 0; i < polygon.Vertices.Count; i++)
            (xs[i], ys[i]) = _transform.WorldToScreen(polygon.Vertices[i].X, polygon.Vertices[i].Y);

        if (polygon.IsFilled)
        {
            var fillColor = GetShapeFillColor(polygon.FillColor, polygon.IsTransparent);
            context.FillPolygon(xs, ys, fillColor);
        }

        context.DrawPolygon(xs, ys, borderColor, lineWidth);
    }

    // ── Bezier ──────────────────────────────────────────────────────

    /// <summary>
    /// Renders cubic segments and any shorter final segment.
    /// </summary>
    public void RenderBezier(IRenderContext context, SchBezier bezier)
    {
        var points = bezier.ControlPoints;
        var color = GetArgbColor(bezier.Color);
        var lineWidth = ScaleStrokeWidth(bezier.Width);

        for (int i = 0; i + 1 < points.Count; i += 3)
        {
            var (x0, y0) = _transform.WorldToScreen(points[i]);
            var (x1, y1) = _transform.WorldToScreen(points[i + 1]);
            if (i + 2 == points.Count)
            {
                context.DrawLine(x0, y0, x1, y1, color, lineWidth);
                break;
            }

            var (x2, y2) = _transform.WorldToScreen(points[i + 2]);
            if (i + 3 == points.Count)
            {
                // Degree-elevate the quadratic to the equivalent cubic for the drawing context.
                context.DrawBezier(x0, y0, (x0 + 2 * x1) / 3, (y0 + 2 * y1) / 3,
                    (x2 + 2 * x1) / 3, (y2 + 2 * y1) / 3, x2, y2, color, lineWidth);
                break;
            }

            var (x3, y3) = _transform.WorldToScreen(points[i + 3]);
            context.DrawBezier(x0, y0, x1, y1, x2, y2, x3, y3, color, lineWidth);
        }
    }

    // ── Ellipse ─────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic ellipse with optional fill and border.
    /// </summary>
    public void RenderEllipse(IRenderContext context, SchEllipse ellipse)
    {
        if (ellipse.RadiusX <= Coord.Zero || ellipse.RadiusY <= Coord.Zero) return;

        var (cx, cy) = _transform.WorldToScreen(ellipse.Center.X, ellipse.Center.Y);
        var rx = _transform.ScaleValue(ellipse.RadiusX);
        var ry = _transform.ScaleValue(ellipse.RadiusY);
        var borderColor = GetArgbColor(ellipse.Color);
        var lineWidth = _transform.MapLineWidthEnum(ellipse.LineWidth);

        if (ellipse.IsFilled)
        {
            var fillColor = GetShapeFillColor(ellipse.FillColor, ellipse.IsTransparent);
            context.FillEllipse(cx, cy, rx, ry, fillColor);
        }

        context.DrawEllipse(cx, cy, rx, ry, borderColor, lineWidth);
    }

    // ── Rounded Rectangle ───────────────────────────────────────────

    /// <summary>
    /// Renders a schematic rounded rectangle with optional fill, border, and corner radii.
    /// </summary>
    public void RenderRoundedRectangle(IRenderContext context, SchRoundedRectangle roundedRect)
    {
        var (x1, y1) = _transform.WorldToScreen(roundedRect.Corner1.X, roundedRect.Corner1.Y);
        var (x2, y2) = _transform.WorldToScreen(roundedRect.Corner2.X, roundedRect.Corner2.Y);

        var x = Math.Min(x1, x2);
        var y = Math.Min(y1, y2);
        var w = Math.Abs(x2 - x1);
        var h = Math.Abs(y2 - y1);

        var borderColor = GetArgbColor(roundedRect.Color);
        var lineWidth = GetRectangleLineWidth(roundedRect.StrokeWidth, roundedRect.IsFilled);

        var crx = _transform.ScaleValue(roundedRect.CornerRadiusX);
        var cry = _transform.ScaleValue(roundedRect.CornerRadiusY);

        if (roundedRect.IsFilled)
        {
            var fillColor = GetShapeFillColor(roundedRect.FillColor, roundedRect.IsTransparent);
            if (crx > 0 || cry > 0)
                context.FillRoundedRectangle(x, y, w, h, Math.Min(crx, cry), fillColor);
            else
                context.FillRectangle(x, y, w, h, fillColor);
        }

        if (crx > 0 || cry > 0)
            context.DrawRoundedRectangle(x, y, w, h, crx, cry, borderColor, lineWidth);
        else
            context.DrawRectangle(x, y, w, h, borderColor, lineWidth);
    }

    // ── Pie ─────────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic pie (arc sector) with optional fill and border.
    /// </summary>
    public void RenderPie(IRenderContext context, SchPie pie)
    {
        var (cx, cy) = _transform.WorldToScreen(pie.Center.X, pie.Center.Y);
        var r = _transform.ScaleValue(pie.Radius);
        var borderColor = GetArgbColor(pie.Color);
        var lineWidth = _transform.MapLineWidthEnum(pie.LineWidth);
        var sweep = ComputeSweep(pie.StartAngle, pie.EndAngle);

        // Negate angles for screen Y-axis
        if (pie.IsFilled && !pie.IsTransparent)
        {
            var fillColor = ColorHelper.BgrToArgb(pie.FillColor);
            context.FillPie(cx, cy, r, r, -pie.StartAngle, -sweep, fillColor);
        }

        context.DrawPie(cx, cy, r, r, -pie.StartAngle, -sweep, borderColor, lineWidth);
    }

    // ── Elliptical Arc ──────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic elliptical arc with independent primary and secondary radii.
    /// </summary>
    public void RenderEllipticalArc(IRenderContext context, SchEllipticalArc arc)
    {
        var (cx, cy) = _transform.WorldToScreen(arc.Center.X, arc.Center.Y);
        var rx = _transform.ScaleValue(arc.PrimaryRadius);
        var ry = _transform.ScaleValue(arc.SecondaryRadius);
        var color = GetArgbColor(arc.Color);
        var lineWidth = ScaleStrokeWidth(arc.LineWidth);

        var sweep = ComputeSweep(arc.StartAngle, arc.EndAngle);

        if (rx <= 0 || ry <= 0) return;

        if (Math.Abs(sweep - 360) < 1e-5)
        {
            context.DrawEllipse(cx, cy, rx, ry, color, lineWidth);
            return;
        }

        // Altium interprets the start/end angles as true geometric angles (polar form),
        // not the standard parametric ellipse angle. For rx != ry these differ, so sample
        // the arc with the polar-form ellipse to place the endpoints where Altium does.
        int steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(sweep) / 4.0)); // ~4 degrees per segment
        var xs = new double[steps + 1];
        var ys = new double[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            double ang = arc.StartAngle + sweep * i / steps;
            (xs[i], ys[i]) = EllipsePolarPoint(cx, cy, rx, ry, ang);
        }
        context.DrawPolyline(xs, ys, color, lineWidth);
    }

    /// <summary>
    /// Computes a point on Altium's polar-form ellipse: r(θ) = sqrt(1/((cosθ/rx)² + (sinθ/ry)²)),
    /// point = (cx + r·cosθ, cy − r·sinθ). The angle is the true geometric direction in degrees
    /// (world CCW); screen Y is inverted so the sine term is negated.
    /// </summary>
    private static (double x, double y) EllipsePolarPoint(double cx, double cy, double rx, double ry, double angleDeg)
    {
        double a = angleDeg * Math.PI / 180.0;
        double ca = Math.Cos(a);
        double sa = Math.Sin(a);
        double denom = (ca / rx) * (ca / rx) + (sa / ry) * (sa / ry);
        double r = denom > 1e-12 ? Math.Sqrt(1.0 / denom) : 0.0;
        return (cx + r * ca, cy - r * sa);
    }

    // ── Text Frame ──────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic text frame with optional fill, border, word wrap, and clipping.
    /// </summary>
    public void RenderTextFrame(IRenderContext context, SchTextFrame textFrame)
    {
        var (x1, y1) = _transform.WorldToScreen(textFrame.Corner1.X, textFrame.Corner1.Y);
        var (x2, y2) = _transform.WorldToScreen(textFrame.Corner2.X, textFrame.Corner2.Y);

        var x = Math.Min(x1, x2);
        var y = Math.Min(y1, y2);
        var w = Math.Abs(x2 - x1);
        var h = Math.Abs(y2 - y1);

        if (textFrame.IsFilled)
        {
            var fillColor = ColorHelper.BgrToArgb(textFrame.FillColor);
            context.FillRectangle(x, y, w, h, fillColor);
        }

        if (textFrame.ShowBorder)
        {
            var borderColor = ColorHelper.BgrToArgb(textFrame.BorderColor);
            var lineWidth = _transform.MapLineWidthEnum(textFrame.LineWidth);
            context.DrawRectangle(x, y, w, h, borderColor, lineWidth);
        }

        if (!string.IsNullOrEmpty(textFrame.Text))
        {
            var frameText = textFrame.Text;
            var textColor = ColorHelper.BgrToArgb(textFrame.TextColor);
            var font = GetFont(textFrame.FontId);
            var fontSize = GetFontSize(textFrame.FontId);

            // Clip if requested
            if (textFrame.ClipToRect)
            {
                context.SaveState();
                context.SetClipRect(x, y, w, h);
            }

            // Text-frame alignment is a 3-value horizontal alignment (Center/Left/Right); the renderer
            // positions each line vertically itself, so only the horizontal component is used.
            var hAlign = textFrame.Alignment switch
            {
                SchTextFrameAlignment.Left => TextHAlign.Left,
                SchTextFrameAlignment.Right => TextHAlign.Right,
                _ => TextHAlign.Center
            };
            // Text-frame text flows from the top of the frame (Altium has no vertical justification here).
            var vAlign = TextVAlign.Top;
            var options = new TextRenderOptions
            {
                FontFamily = font.FontName,
                Bold = font.Bold,
                Italic = font.Italic,
                HorizontalAlignment = hAlign,
                VerticalAlignment = TextVAlign.Top // we position each line ourselves
            };

            const double padding = 2.0;
            var availableWidth = w - padding * 2;

            if (textFrame.WordWrap && availableWidth > 0)
            {
                // Word-wrap: split into lines that fit within the frame width
                var lines = WrapText(context, frameText, fontSize, options, availableWidth);
                var lineHeight = context.MeasureText("Ag", fontSize, options).Height * 1.2;
                var totalTextHeight = lines.Count * lineHeight;

                double startY = vAlign switch
                {
                    TextVAlign.Middle => y + (h - totalTextHeight) / 2,
                    TextVAlign.Bottom => y + h - totalTextHeight - padding,
                    _ => y + padding // Top
                };

                double lineX = hAlign switch
                {
                    TextHAlign.Center => x + w / 2,
                    TextHAlign.Right => x + w - padding,
                    _ => x + padding
                };

                for (int i = 0; i < lines.Count; i++)
                {
                    context.DrawText(lines[i], lineX, startY + i * lineHeight, fontSize, textColor, options);
                }
            }
            else
            {
                // No word wrap: single text draw
                double textX = hAlign switch
                {
                    TextHAlign.Left => x + padding,
                    TextHAlign.Center => x + w / 2,
                    TextHAlign.Right => x + w - padding,
                    _ => x + padding
                };
                double textY = vAlign switch
                {
                    TextVAlign.Top => y + padding,
                    TextVAlign.Middle => y + h / 2,
                    TextVAlign.Bottom => y + h - padding,
                    _ => y + padding
                };

                context.DrawText(frameText, textX, textY, fontSize, textColor,
                    new TextRenderOptions
                    {
                        FontFamily = font.FontName,
                        Bold = font.Bold,
                        Italic = font.Italic,
                        HorizontalAlignment = hAlign,
                        VerticalAlignment = vAlign
                    });
            }

            if (textFrame.ClipToRect)
            {
                context.ResetClip();
                context.RestoreState();
            }
        }
    }

    // ── Label ───────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic label with font, color, rotation, and mirroring support.
    /// </summary>
    public void RenderLabel(IRenderContext context, SchLabel label)
    {
        if (label.IsHidden) return;
        if (string.IsNullOrEmpty(label.Text)) return;

        var (sx, sy) = _transform.WorldToScreen(label.Location.X, label.Location.Y);
        var color = GetArgbColor(label.Color);
        var font = GetFont(label.FontId);
        var fontSize = GetFontSize(label.FontId);
        var (hAlign, vAlign) = MapJustification(label.Justification);

        var options = new TextRenderOptions
        {
            FontFamily = font.FontName,
            Bold = font.Bold,
            Italic = font.Italic,
            HorizontalAlignment = hAlign,
            VerticalAlignment = vAlign
        };

        var displayText = ResolveStringIndirection(label.Text);
        if (string.IsNullOrEmpty(displayText)) return;

        // Altium never mirrors text glyphs: a mirrored component keeps its labels readable, and the
        // stored justification/location already account for the flip. Only rotation is applied here —
        // mirroring the glyphs (Scale(-1,1)) would render the text backwards, which Altium never does.
        if (label.Rotation != 0)
        {
            context.SaveState();
            context.Translate(sx, sy);
            context.Rotate(-label.Rotation);
            context.DrawText(displayText, 0, 0, fontSize, color, options);
            context.RestoreState();
        }
        else
        {
            context.DrawText(displayText, sx, sy, fontSize, color, options);
        }
    }

    // ── Parameter ───────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic parameter as text, resolving string indirection and applying rotation.
    /// </summary>
    public void RenderParameter(IRenderContext context, SchParameter parameter)
    {
        if (!parameter.IsVisible) return;

        var (sx, sy) = _transform.WorldToScreen(parameter.Location.X, parameter.Location.Y);
        var color = GetArgbColor(parameter.Color);
        var font = GetFont(parameter.FontId);
        var fontSize = GetFontSize(parameter.FontId);

        // Altium's default visible-parameter display mode is value-only ("22µF", not "Value=22µF").
        // The "Name=Value" form is opt-in and rare, and our HideName flag is unreliable (inverted-key
        // serialization issue), so render the value to match Altium's typical appearance.
        var displayText = ResolveStringIndirection(parameter.Value);
        if (string.IsNullOrEmpty(displayText)) return;

        var (hAlign, vAlign) = MapJustification(parameter.Justification);
        var options = new TextRenderOptions
        {
            FontFamily = font.FontName,
            Bold = font.Bold,
            Italic = font.Italic,
            HorizontalAlignment = hAlign,
            VerticalAlignment = vAlign
        };

        // As with labels, Altium keeps parameter text (designator, comment, value) readable on a
        // mirrored component — the stored justification already reflects the flip. Apply rotation only.
        double rotation = parameter.Orientation * 90.0;
        if (rotation != 0)
        {
            context.SaveState();
            context.Translate(sx, sy);
            context.Rotate(-rotation);
            context.DrawText(displayText, 0, 0, fontSize, color, options);
            context.RestoreState();
        }
        else
        {
            context.DrawText(displayText, sx, sy, fontSize, color, options);
        }
    }

    // ── Junction ────────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic junction as a filled circle at the connection point.
    /// </summary>
    public void RenderJunction(IRenderContext context, SchJunction junction)
    {
        var (sx, sy) = _transform.WorldToScreen(junction.Location.X, junction.Location.Y);
        // Altium displays generated junctions using its editor preferences. Their records have no sheet index.
        var automatic = junction.IndexInSheet == -1;
        var color = automatic || junction.Color == 0 ? DefaultJunctionColor : ColorHelper.BgrToArgb(junction.Color);
        var diameter = automatic
            ? _transform.ScaleValue(AutoJunctionDiameter)
            : Math.Max(2.0, _transform.ScaleValue(junction.Size));
        context.FillEllipse(sx, sy, diameter / 2, diameter / 2, color);
    }

    // ── Net Label ───────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic net label as text with font, alignment, and rotation.
    /// </summary>
    public void RenderNetLabel(IRenderContext context, SchNetLabel netLabel)
    {
        if (string.IsNullOrEmpty(netLabel.Text)) return;
        var netText = FixTextEncoding(netLabel.Text);

        var (sx, sy) = _transform.WorldToScreen(netLabel.Location.X, netLabel.Location.Y);
        var color = GetArgbColor(netLabel.Color);
        var font = GetFont(netLabel.FontId);
        var fontSize = GetFontSize(netLabel.FontId);
        var (hAlign, vAlign) = MapJustification(netLabel.Justification);

        var options = new TextRenderOptions
        {
            FontFamily = font.FontName,
            Bold = font.Bold,
            Italic = font.Italic,
            HorizontalAlignment = hAlign,
            VerticalAlignment = vAlign
        };

        double rotation = netLabel.Orientation * 90.0;
        if (rotation != 0)
        {
            context.SaveState();
            context.Translate(sx, sy);
            context.Rotate(-rotation);
            context.DrawText(netText, 0, 0, fontSize, color, options);
            context.RestoreState();
        }
        else
        {
            context.DrawText(netText, sx, sy, fontSize, color, options);
        }
    }

    // ── Power Object ────────────────────────────────────────────────

    /// <summary>
    /// Renders a schematic power object with its power port symbol and optional net name text.
    /// </summary>
    public void RenderPowerObject(IRenderContext context, SchPowerObject powerObject)
    {
        var (sx, sy) = _transform.WorldToScreen(powerObject.Location.X, powerObject.Location.Y);
        var color = powerObject.Color != 0 ? ColorHelper.BgrToArgb(powerObject.Color) : ColorHelper.Black;

        // World-scaled sizes so the port tracks the drawing instead of being fixed pixels.
        var symbolSize = _transform.ScaleValue(Coord.FromMils(50));
        if (symbolSize < 4) symbolSize = 4;
        var symbolLineWidth = _transform.ScaleValue(ElectricalStrokeWidth);
        double pinLength = symbolSize * 1.2;

        // Our symbol is drawn pointing up (north). Altium's Rotation is CCW-from-east (90°=up,
        // 270°=down), so rotate the base by (90 − Rotation) to face the right way. (Was Rotate(−Rotation),
        // which put GND/5V on their sides.)
        double symbolRotation = 90 - powerObject.Rotation;

        context.SaveState();
        context.Translate(sx, sy);
        if (symbolRotation != 0)
            context.Rotate(symbolRotation);
        if (powerObject.IsMirrored)
            context.Scale(-1, 1);

        // Pin line + symbol, drawn in the local "up" base orientation.
        context.DrawLine(0, 0, 0, -pinLength, color, symbolLineWidth);
        RenderPowerPortSymbol(context, powerObject.Style, -pinLength, color, symbolSize, symbolLineWidth);

        context.RestoreState();

        // Net name stays UPRIGHT (Altium doesn't rotate power-port text); it's placed beyond the
        // symbol in the direction the port points.
        if (powerObject.ShowNetName && !string.IsNullOrEmpty(powerObject.Text))
        {
            var netNameText = ResolveStringIndirection(powerObject.Text);
            var font = GetFont(powerObject.FontId);
            var fontSize = GetFontSize(powerObject.FontId);

            double rad = powerObject.Rotation * Math.PI / 180.0;
            double dirX = Math.Cos(rad), dirY = -Math.Sin(rad); // screen Y is inverted
            // Place the text just beyond the symbol's far end, anchored at its NEAR edge so it never
            // overlaps the port symbol — e.g. GND text sits BELOW the ground bars, not over them.
            double dist = pinLength + symbolSize * 1.25;
            double tx = sx + dist * dirX;
            double ty = sy + dist * dirY;

            TextHAlign hAlign;
            TextVAlign vAlign;
            if (Math.Abs(dirY) >= Math.Abs(dirX))
            {
                hAlign = TextHAlign.Center;
                vAlign = dirY > 0 ? TextVAlign.Top : TextVAlign.Bottom; // down → text below; up → above
            }
            else
            {
                vAlign = TextVAlign.Middle;
                hAlign = dirX > 0 ? TextHAlign.Left : TextHAlign.Right;
            }

            context.DrawText(netNameText, tx, ty, fontSize, color,
                new TextRenderOptions
                {
                    FontFamily = font.FontName,
                    Bold = font.Bold,
                    Italic = font.Italic,
                    HorizontalAlignment = hAlign,
                    VerticalAlignment = vAlign
                });
        }
    }

    private static void RenderPowerPortSymbol(IRenderContext context, PowerPortStyle style,
        double y, uint color, double s, double w)
    {
        double w2 = w * 1.5; // emphasis width for GOST styles

        switch (style)
        {
            case PowerPortStyle.Circle:
                context.DrawEllipse(0, y - s / 2, s / 2, s / 2, color, w);
                break;

            case PowerPortStyle.Arrow:
                context.DrawLine(-s * 0.4, y, 0, y - s, color, w);
                context.DrawLine(s * 0.4, y, 0, y - s, color, w);
                break;

            case PowerPortStyle.Bar:
                context.DrawLine(-s, y, s, y, color, w);
                break;

            case PowerPortStyle.Wave:
                // Approximate sine wave
                for (int i = 0; i < 8; i++)
                {
                    double x1 = -s + i * s / 4.0;
                    double x2 = -s + (i + 1) * s / 4.0;
                    double y1 = y + Math.Sin(i * Math.PI / 2) * s * 0.3;
                    double y2 = y + Math.Sin((i + 1) * Math.PI / 2) * s * 0.3;
                    context.DrawLine(x1, y1, x2, y2, color, w);
                }
                break;

            case PowerPortStyle.PowerGround:
                // Standard ground: 3 horizontal lines decreasing in width
                context.DrawLine(-s, y, s, y, color, w);
                context.DrawLine(-s * 0.6, y - s * 0.3, s * 0.6, y - s * 0.3, color, w);
                context.DrawLine(-s * 0.2, y - s * 0.6, s * 0.2, y - s * 0.6, color, w);
                break;

            case PowerPortStyle.SignalGround:
                // Triangle ground
                context.DrawLine(-s, y, s, y, color, w);
                context.DrawLine(-s, y, 0, y - s, color, w);
                context.DrawLine(s, y, 0, y - s, color, w);
                break;

            case PowerPortStyle.Earth:
                // Earth ground: horizontal line + 3 diagonal hatches
                context.DrawLine(-s, y, s, y, color, w);
                context.DrawLine(-s * 0.8, y, -s * 0.4, y - s * 0.5, color, w);
                context.DrawLine(-s * 0.2, y, s * 0.2, y - s * 0.5, color, w);
                context.DrawLine(s * 0.4, y, s * 0.8, y - s * 0.5, color, w);
                break;

            case PowerPortStyle.GostArrow:
                // Arrow pointing up (GOST style)
                context.DrawLine(0, y, 0, y - s, color, w2);
                context.DrawLine(-s * 0.3, y - s * 0.6, 0, y - s, color, w2);
                context.DrawLine(s * 0.3, y - s * 0.6, 0, y - s, color, w2);
                break;

            case PowerPortStyle.GostPowerGround:
                // GOST ground
                context.DrawLine(-s, y, s, y, color, w2);
                context.DrawLine(-s * 0.6, y - s * 0.25, s * 0.6, y - s * 0.25, color, w2);
                context.DrawLine(-s * 0.3, y - s * 0.5, s * 0.3, y - s * 0.5, color, w2);
                break;

            case PowerPortStyle.GostEarth:
                // GOST earth
                context.DrawLine(-s, y, s, y, color, w2);
                for (int i = -2; i <= 2; i++)
                {
                    double xBase = i * s * 0.4;
                    context.DrawLine(xBase, y, xBase - s * 0.2, y - s * 0.4, color, w);
                }
                break;

            case PowerPortStyle.GostBar:
                // GOST bar - thick horizontal line
                context.DrawLine(-s * 1.2, y, s * 1.2, y, color, w2);
                break;

            default:
                // Fallback: simple bar
                context.DrawLine(-s, y, s, y, color, w);
                break;
        }
    }

    // ── Image ───────────────────────────────────────────────────────

    private void RenderImage(IRenderContext context, SchImage image)
    {
        var (x1, y1) = _transform.WorldToScreen(image.Corner1.X, image.Corner1.Y);
        var (x2, y2) = _transform.WorldToScreen(image.Corner2.X, image.Corner2.Y);
        var x = Math.Min(x1, x2);
        var y = Math.Min(y1, y2);
        var w = Math.Abs(x2 - x1);
        var h = Math.Abs(y2 - y1);

        // Try to render actual image data
        if (image.ImageData != null && image.ImageData.Length > 0)
        {
            context.DrawImage(image.ImageData, x, y, w, h);
        }
        else
        {
            // Placeholder: X cross
            const uint frameColor = 0xFF808080;
            context.DrawRectangle(x, y, w, h, frameColor, 1);
            context.DrawLine(x, y, x + w, y + h, frameColor, 1);
            context.DrawLine(x + w, y, x, y + h, frameColor, 1);
        }

        // Border
        if (image.ShowBorder)
        {
            var borderColor = ColorHelper.BgrToArgb(image.BorderColor);
            var lineWidth = _transform.MapLineWidthEnum(image.LineWidth);
            context.DrawRectangle(x, y, w, h, borderColor, lineWidth);
        }
    }

    // ── Symbol ──────────────────────────────────────────────────────

    private void RenderSymbol(IRenderContext context, SchSymbol symbol)
    {
        var (x, y) = _transform.WorldToScreen(symbol.Location);
        if (symbol.SymbolType == 1) // IEEE dot, centred at the insertion point
        {
            var radius = _transform.ScaleValue(Coord.FromMils(Math.Abs(3.0 * symbol.ScaleFactor)));
            context.DrawEllipse(x, y, radius, radius, GetArgbColor(symbol.Color),
                _transform.MapLineWidthEnum(symbol.LineWidth));
            return;
        }

        // IEEE symbol 11 is an open triangle pointing right in its local coordinates.
        if (symbol.SymbolType != 11) return;
        // The origin is the lower end of the base. At scale 15 both base and height span 120 mils.
        var size = _transform.ScaleValue(Coord.OneMil) * 8 * symbol.ScaleFactor;
        var lineWidth = _transform.MapLineWidthEnum(symbol.LineWidth);
        context.SaveState();
        try
        {
            context.Translate(x, y);
            context.Rotate(-90.0 * symbol.Orientation);
            if (symbol.IsMirrored) context.Scale(-1, 1);
            context.DrawPolygon([0, size, 0], [0, -size / 2, -size], GetArgbColor(symbol.Color), lineWidth);
        }
        finally
        {
            context.RestoreState();
        }
    }

    // ── Document (sheet) rendering ──────────────────────────────────

    /// <summary>
    /// Renders a whole schematic document (sheet): its top-level primitives plus every placed
    /// component instance, in Altium's back-to-front order.
    /// </summary>
    public void Render(SchDocument document, IRenderContext context)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(context);

        // Capture document parameters (Name→Value) so labels like "=Title" / "=Revision"
        // embedded from the sheet template resolve to their real values.
        _documentParameters = BuildDocumentParameters(document);
        DocumentFileName ??= document.FileName;
        _projectFileName = document.ProjectFileName;
        DocumentFullPath ??= document.FilePath;
        // Objects without their own FontId (pins, sheet entries) use the sheet's system font.
        SystemFontId = document.SystemFont;
        // Harness ports take the harness colour (from the bundles), not their stored yellow port colour.
        var bundle = document.SignalHarnesses.FirstOrDefault(s => s.Color != 0);
        _harnessBundleColor = bundle != null ? ColorHelper.BgrToArgb(bundle.Color) : 0;

        // Sheet page: border frame + title-block grid, drawn behind all content.
        var sheet = document.SheetInfo;
        RenderSheetFrame(context, document, sheet);

        // The applied sheet template's own graphics (border, title-block grid, field labels, logo) are
        // owned by the template record — not the document's content collections — so render them here,
        // behind the schematic, rather than as ordinary top-level primitives.
        if (sheet.ShowTemplateGraphics)
            RenderTemplateGraphics(context, document);

        var masks = document.CompileMasks.OrderBy(m => m.IndexInSheet).ToArray();
        var activeAreas = masks.Where(m => !m.IsCollapsed).Select(m => m.Bounds).ToArray();
        foreach (var mask in masks)
            RenderCompileMask(context, mask);

        DrawLayer(document.Blankets.OrderBy(b => b.IndexInSheet), RenderBlanket);

        // Paint every net underlay before the normal wires so crossings keep both thin conductors.
        if (document.ProjectNetColors is { Count: > 0 } netColors)
        {
            var nets = SchematicNetlistBuilder.Build(document, new NetlistOptions { ExtractIntents = false }).Nets;
            var margin = _transform.ScaleValue(Coord.FromMils(40));
            foreach (var net in nets)
            {
                if (!netColors.TryGetValue(net.Name, out var bgr)) continue;
                var color = (ColorHelper.BgrToArgb(bgr) & 0x00ffffffu) | 0x80000000u;
                DrawLayer(net.SourcePrimitives.OfType<SchWire>(), (ctx, wire) =>
                    DrawWireStroke(ctx, wire, color, ScaleStrokeWidth(wire.Width) + margin, LineStyle.Solid));
            }
        }

        // Back: sheet symbols and filled shapes
        DrawLayer(document.SheetSymbols, RenderSheetSymbol);
        DrawLayer(document.Rectangles, RenderRectangle);
        DrawLayer(document.Polygons, RenderPolygon);
        DrawLayer(document.Ellipses, RenderEllipse);
        DrawLayer(document.RoundedRectangles, RenderRoundedRectangle);
        DrawLayer(document.Pies, RenderPie);
        DrawLayer(document.TextFrames, RenderTextFrame);
        DrawLayer(document.Images, RenderImage);

        // Lines and curves
        DrawLayer(document.Lines, RenderLine);
        DrawLayer(document.Arcs, RenderArc);
        DrawLayer(document.EllipticalArcs, RenderEllipticalArc);
        DrawLayer(document.Polylines, RenderPolyline);
        DrawLayer(document.Beziers, RenderBezier);
        DrawLayer(document.Symbols, RenderSymbol);

        // Buses, bus entries and signal-harness bundles
        DrawLayer(document.Buses, RenderBus);
        DrawLayer(document.BusEntries, RenderBusEntry);
        DrawLayer(document.SignalHarnesses, RenderSignalHarness);

        // A sheet wire can pass over a filled symbol or behind it. Preserve the order of tied indices.
        IEnumerable<(int Index, object Item)> placements = document.Wires.Cast<SchWire>()
            .Select(w => (w.IndexInSheet, (object)w))
            .Concat(document.HarnessConnectors.Select(h => (h.IndexInSheet, (object)h)))
            .Concat(document.Components.Cast<SchComponent>()
                .Select(c => (c.IndexInSheet < 0 ? int.MaxValue : c.IndexInSheet, (object)c)));
        DrawLayer(placements.OrderBy(p => p.Index).Select(p => p.Item), (ctx, item) =>
        {
            switch (item)
            {
                case SchWire wire: RenderWire(ctx, wire); break;
                case SchHarnessConnector connector: RenderHarnessConnector(ctx, connector); break;
                case SchComponent component: RenderPlacedComponent(ctx, component); break;
            }
        });

        // Connection points
        DrawLayer(document.Junctions.Cast<SchJunction>(), RenderJunction);
        DrawLayer(document.NoErcs.Cast<SchNoErc>(), RenderNoErc);

        // Text, labels, ports on top
        DrawLayer(document.Ports, RenderPort);
        DrawLayer(document.ParameterSets, RenderParameterSet);
        DrawLayer(document.Labels.Cast<SchLabel>(), RenderLabel);
        DrawLayer(document.NetLabels.Cast<SchNetLabel>(), RenderNetLabel);
        DrawLayer(document.Parameters.Cast<SchParameter>(), RenderParameter);
        DrawLayer(document.PowerObjects.Cast<SchPowerObject>(), RenderPowerObject);

        void DrawLayer<T>(IEnumerable<T> objects, Action<IRenderContext, T> draw)
        {
            foreach (var item in objects)
            {
                if (activeAreas.Length > 0 && IsMasked(item, activeAreas))
                    context.DrawMonochrome(0xFFDCDCDCu, () => draw(context, item));
                else
                    draw(context, item);
            }
        }

    }

    /// <summary>
    /// Renders a component instance placed on a sheet. A placed multi-part symbol (e.g. a 10-part MCU
    /// split across several sheets) stores every part's pins and body graphics, each tagged with its
    /// OwnerPartId; the instance shows only the part it represents (<see cref="SchComponent.CurrentPartId"/>),
    /// like Altium, plus its component-level Designator/Comment parameters.
    /// </summary>
    private void RenderPlacedComponent(IRenderContext context, SchComponent component)
    {
        var savedFilter = PartFilter;
        PartFilter = component.CurrentPartId > 0 ? component.CurrentPartId : savedFilter;
        _renderingPlacedInstance = true;
        try
        {
            Render(component, context);
        }
        finally
        {
            PartFilter = savedFilter;
            _renderingPlacedInstance = false;
        }
    }

    // ── Sheet frame (border + title block) ──────────────────────────

    /// <summary>
    /// Renders the graphics embedded in the applied sheet template(s): the frame lines, title-block grid,
    /// caption/field labels and logo the <c>.SchDot</c> carries as primitives owned by the template record
    /// (type 39). They are held on <see cref="SchTemplate.OwnedPrimitives"/> — kept out of the document's
    /// own content collections so they aren't treated as schematic content — and are drawn here behind the
    /// content, using the same primitive renderers (so <c>=Title</c>-style field labels still resolve).
    /// </summary>
    private void RenderTemplateGraphics(IRenderContext context, SchDocument document)
    {
        foreach (var template in document.Templates)
        {
            foreach (var primitive in template.OwnedPrimitives)
            {
                RenderGraphic(context, primitive);
            }
        }
    }

    private void RenderGraphic(IRenderContext context, object primitive)
    {
        switch (primitive)
        {
            case SchBlanket blanket: RenderBlanket(context, blanket); break;
            case SchLine line: RenderLine(context, line); break;
            case SchPolyline polyline: RenderPolyline(context, polyline); break;
            case SchSymbol symbol: RenderSymbol(context, symbol); break;
            case SchPolygon polygon: RenderPolygon(context, polygon); break;
            case SchRectangle rect: RenderRectangle(context, rect); break;
            case SchRoundedRectangle roundedRect: RenderRoundedRectangle(context, roundedRect); break;
            case SchArc arc: RenderArc(context, arc); break;
            case SchEllipticalArc ellipticalArc: RenderEllipticalArc(context, ellipticalArc); break;
            case SchEllipse ellipse: RenderEllipse(context, ellipse); break;
            case SchPie pie: RenderPie(context, pie); break;
            case SchBezier bezier: RenderBezier(context, bezier); break;
            case SchImage image: RenderImage(context, image); break;
            case SchTextFrame textFrame: RenderTextFrame(context, textFrame); break;
            case SchLabel label: RenderLabel(context, label); break;
            case SchParameter parameter: RenderParameter(context, parameter); break;
        }
    }

    private static bool IsMasked<T>(T item, CoordRect[] areas)
    {
        // Parameter text can extend past the mask even when the entire electrical symbol is inside.
        var bounds = item switch
        {
            IPrimitive primitive => primitive.Bounds,
            SchComponent component => component.BodyBounds,
            SchBlanket blanket => blanket.Bounds,
            SchParameterSet set => new CoordRect(set.Location, set.Location),
            SchSignalHarness harness => CoordRect.Union(harness.Vertices.Select(v => new CoordRect(v, v))),
            SchHarnessConnector connector => new CoordRect(connector.Location,
                new CoordPoint(connector.Location.X + connector.XSize, connector.Location.Y - connector.YSize)),
            _ => (CoordRect?)null
        };
        return bounds is { } b && areas.Any(a => a.Contains(b.Min) && a.Contains(b.Max));
    }

    private void RenderCompileMask(IRenderContext context, SchCompileMask mask)
    {
        var bounds = mask.Bounds;
        var (left, top) = _transform.WorldToScreen(bounds.Min.X, bounds.Max.Y);
        var (right, bottom) = _transform.WorldToScreen(bounds.Max.X, bounds.Min.Y);
        var unit = _transform.ScaleValue(Coord.FromMils(10));
        if (mask.IsCollapsed)
        {
            right = left + 10 * unit;
            bottom = top + 10 * unit;
        }
        var border = GetArgbColor(mask.Color);
        context.FillRectangle(left, top, right - left, bottom - top, GetArgbColor(mask.AreaColor));
        context.DrawHairlinePolyline([left, right, right, left, left], [top, top, bottom, bottom, top], border);
        DrawCornerMarker(context, left, top, unit, border);
    }

    private void RenderParameterSet(IRenderContext context, SchParameterSet set)
    {
        var (x, y) = _transform.WorldToScreen(set.Location);
        var color = GetArgbColor(set.Color);
        var unit = _transform.ScaleValue(Coord.FromMils(10));
        var radius = (set.Style == 0 ? 6 : 3) * unit;
        var direction = (set.Orientation & 2) == 0 ? 1 : -1;
        var center = direction * 2 * radius;
        var font = GetFont(0);
        var fontSize = GetFontSize(0);
        var text = new TextRenderOptions
        {
            FontFamily = font.FontName, Bold = font.Bold, Italic = font.Italic,
            HorizontalAlignment = TextHAlign.Center, VerticalAlignment = TextVAlign.Middle
        };

        context.SaveState();
        try
        {
            context.Translate(x, y);
            if ((set.Orientation & 1) != 0) context.Rotate(-90);
            if (string.Equals(set.Name, "DIFFPAIR", StringComparison.OrdinalIgnoreCase))
            {
                // Paired traces are the marker for the reserved differential-pair directive.
                double[] xs = [0, direction * radius, center, direction * 3 * radius,
                    direction * 4 * radius, direction * 5 * radius];
                var gap = radius / 4;
                context.DrawPolyline(xs, [-gap, -gap, -radius / 2, -radius / 2, -gap, -gap], color, unit);
                context.DrawPolyline(xs, [gap, gap, radius / 2, radius / 2, gap, gap], color, unit);
            }
            else
            {
                context.DrawLine(0, 0, direction * radius, 0, color, unit);
                context.DrawEllipse(center, 0, radius, radius, color, unit);
                context.DrawText("i", center, 0, 1.5 * radius, color, text);
                if (!string.IsNullOrEmpty(set.Name))
                    context.DrawText(FixTextEncoding(set.Name), direction * (3 * radius + 2 * unit), 0,
                        fontSize, color, text with { HorizontalAlignment = direction > 0 ? TextHAlign.Left : TextHAlign.Right });
            }
        }
        finally
        {
            context.RestoreState();
        }

        // Member fields have absolute sheet coordinates and their own text orientation.
        foreach (var parameter in set.Parameters)
            RenderParameter(context, parameter);
    }

    private void RenderBlanket(IRenderContext context, SchBlanket blanket)
    {
        var vertices = blanket.Vertices;
        if (vertices.Count < 3) return;

        var border = GetArgbColor(blanket.Color);
        if (!blanket.IsCollapsed)
        {
            var xs = new double[vertices.Count + 1];
            var ys = new double[xs.Length];
            for (var i = 0; i < vertices.Count; i++)
                (xs[i], ys[i]) = _transform.WorldToScreen(vertices[i]);
            xs[^1] = xs[0];
            ys[^1] = ys[0];

            var fill = GetShapeFillColor(blanket.AreaColor, !blanket.IsSolid || blanket.IsTransparent);
            context.FillPolygon(xs, ys, fill);
            var style = MapSchLineStyle(blanket.LineStyle);
            if (blanket.LineWidth == 0)
                context.DrawHairlinePolyline(xs, ys, border, style);
            else
                context.DrawPolyline(xs, ys, border, _transform.ScaleValue(Coord.FromMils(10.0 * blanket.LineWidth)), style);
        }

        var bounds = blanket.Bounds;
        var (left, top) = _transform.WorldToScreen(bounds.Min.X, bounds.Max.Y);
        DrawCornerMarker(context, left, top, _transform.ScaleValue(Coord.FromMils(10)), border);
    }

    private static void DrawCornerMarker(IRenderContext context, double left, double top, double inset, uint border)
    {
        context.DrawHairlinePolyline(
            [left + inset, left + 5 * inset, left + 9 * inset, left + inset],
            [top + 9 * inset, top + 2 * inset, top + 9 * inset, top + 9 * inset], border);
    }

    /// <summary>Builds a case-insensitive Name→Value map from the document's top-level parameters.</summary>
    private static Dictionary<string, string> BuildDocumentParameters(SchDocument document)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in document.Parameters)
        {
            if (p is SchParameter sp && !string.IsNullOrEmpty(sp.Name) && !map.ContainsKey(sp.Name))
                map[sp.Name] = sp.Value ?? string.Empty;
        }
        return map;
    }

    // Width of the reference-zone border band (mils). The inner frame is inset by this, and the
    // title block's bottom-right corner sits on the inner frame corner.
    private const double BorderBand = 150.0;

    /// <summary>Draws the sheet border, reference zones and title-block grid behind the content.</summary>
    private void RenderSheetFrame(IRenderContext context, SchDocument document, SchSheetInfo sheet)
    {
        double sheetW = sheet.Width.ToMils();
        double sheetH = sheet.Height.ToMils();
        if (sheetW <= 0 || sheetH <= 0) return;

        uint color = ColorHelper.Black;
        double borderWidth = Math.Max(1.0, _transform.ScaleValue(Coord.FromMils(5)));
        double gridWidth = Math.Max(1.0, _transform.ScaleValue(Coord.FromMils(3)));

        // The built-in border and recognised standard Altium templates use Altium's standard zoned
        // frame + title block, which the template does NOT embed — so we draw them. Custom templates
        // (e.g. a company A3) embed their own frame/title block; we only draw the outer paper edge.
        bool customTemplate = sheet.ShowTemplateGraphics && !string.IsNullOrEmpty(sheet.TemplateFileName) && !IsStandardTemplate(sheet.TemplateFileName);
        bool standardFrame = !customTemplate;

        double margin = sheet.MarginWidth.ToMils();
        if (margin <= 0 || margin * 2 >= Math.Min(sheetW, sheetH)) margin = BorderBand;
        if (!sheet.ReferenceZonesOn) margin = 0;
        RenderSheetBackground(context, sheet, sheetW, sheetH, sheet.BorderOn ? margin : 0);
        if (sheet.BorderOn)
            RenderSheetBorder(context, sheet, sheetW, sheetH, margin, color, borderWidth, standardFrame);

        bool hasVisibleTemplateGraphics = sheet.ShowTemplateGraphics && document.Templates.Any(t => t.OwnedPrimitives.Count > 0);
        if (sheet.TitleBlockOn && standardFrame && !hasVisibleTemplateGraphics)
            RenderTitleBlock(context, sheet, sheetW, sheetH, margin, color, gridWidth);
    }

    private void RenderSheetBackground(IRenderContext context, SchSheetInfo sheet, double width, double height, double margin)
    {
        var (left, top) = WorldMilsToScreen(0, height);
        var (right, bottom) = WorldMilsToScreen(width, 0);
        var paper = ColorHelper.BgrToArgb(sheet.AreaColor ?? 0xffffff);
        if (sheet.AreaColor.HasValue)
            context.FillRectangle(left, top, right - left, bottom - top, paper);

        var step = sheet.VisibleGridMils;
        if (step <= 0 || margin * 2 >= Math.Min(width, height)) return;

        // Keep exceptionally fine grids bounded, retaining every tenth division at each reduction.
        while (Math.Max(width, height) / step > 4096) step *= 10;
        (left, top) = WorldMilsToScreen(margin, height - margin);
        (right, bottom) = WorldMilsToScreen(width - margin, margin);
        uint ink = ((paper >> 16 & 255) * 299 + (paper >> 8 & 255) * 587 + (paper & 255) * 114) < 128000
            ? 0x00ffffffu : 0u;
        uint GridColor(int division) => ink | (division % 10 == 0 ? 0x24000000u : 0x10000000u);

        int first = (int)Math.Ceiling(margin / step);
        for (int i = first; i * step <= width - margin; i++)
        {
            var (x, _) = WorldMilsToScreen(i * step, 0);
            context.DrawHairlinePolyline([x, x], [top, bottom], GridColor(i));
        }
        for (int i = first; i * step <= height - margin; i++)
        {
            var (_, y) = WorldMilsToScreen(0, i * step);
            context.DrawHairlinePolyline([left, right], [y, y], GridColor(i));
        }
    }

    // Recognised standard Altium sheet templates whose title block uses the built-in geometry and
    // does NOT embed its own frame lines — so we supply the grid. Custom templates embed their own.
    private static readonly HashSet<string> StandardTemplateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "A0", "A1", "A2", "A3", "A4", "A", "B", "C", "D", "E",
        "Letter", "Legal", "Tabloid", "OrCAD_A", "OrCAD_B", "OrCAD_C", "OrCAD_D", "OrCAD_E",
    };

    private static bool IsStandardTemplate(string templateFileName)
    {
        if (string.IsNullOrEmpty(templateFileName)) return false;
        return StandardTemplateNames.Contains(Path.GetFileNameWithoutExtension(templateFileName));
    }

    /// <summary>
    /// Draws the alphanumeric reference zones (1,2,3… along top/bottom; A,B,C… along left/right) in the
    /// border band — for every template, since Altium computes them. The outer + inner frame rectangles
    /// are drawn only for the built-in/standard frame; custom templates embed their own.
    /// </summary>
    private void RenderSheetBorder(IRenderContext context, SchSheetInfo sheet,
        double sheetW, double sheetH, double m, uint color, double lineWidth, bool standardFrame)
    {
        // Outer paper edge + inner frame belong to the built-in/standard frame. Custom templates embed
        // their own outer+inner rectangles (RECORD=13 lines), so re-drawing here would duplicate them.
        if (standardFrame)
        {
            DrawMilsRect(context, 0, 0, sheetW, sheetH, color, lineWidth);
            if (m > 0) DrawMilsRect(context, m, m, sheetW - m, sheetH - m, color, lineWidth);
        }

        // Reference zones (1..n top/bottom, A.. left/right, + tick divisions) are COMPUTED by Altium for
        // BOTH standard and custom templates (the template never embeds them), so draw them regardless
        // of the frame, gated only on ReferenceZonesOn.
        if (!sheet.ReferenceZonesOn) return;
        if (m * 2 >= Math.Min(sheetW, sheetH)) return;

        int zx = Math.Max(1, sheet.ZonesX);
        int zy = Math.Max(1, sheet.ZonesY);
        double fontSize = _transform.ScaleValue(Coord.FromMils(90));
        var textOpts = new TextRenderOptions
        {
            FontFamily = GetFont(0).FontName,
            HorizontalAlignment = TextHAlign.Center,
            VerticalAlignment = TextVAlign.Middle,
        };

        // Numbered zones along the top and bottom edges (1,2,3… left→right).
        double innerW = sheetW - 2 * m;
        for (int i = 0; i < zx; i++)
        {
            double x0 = m + innerW * i / zx;
            double xc = m + innerW * (i + 0.5) / zx;
            if (i > 0)
            {
                DrawMilsLine(context, x0, 0, x0, m, color, lineWidth);
                DrawMilsLine(context, x0, sheetH - m, x0, sheetH, color, lineWidth);
            }
            string label = (i + 1).ToString();
            DrawMilsText(context, label, xc, m / 2, fontSize, color, textOpts);
            DrawMilsText(context, label, xc, sheetH - m / 2, fontSize, color, textOpts);
        }

        // Lettered zones along the left and right edges (A at the top, descending).
        double innerH = sheetH - 2 * m;
        for (int i = 0; i < zy; i++)
        {
            double y0 = m + innerH * i / zy;
            double yc = m + innerH * (i + 0.5) / zy;
            if (i > 0)
            {
                DrawMilsLine(context, 0, y0, m, y0, color, lineWidth);
                DrawMilsLine(context, sheetW - m, y0, sheetW, y0, color, lineWidth);
            }
            string label = ((char)('A' + (zy - 1 - i))).ToString();
            DrawMilsText(context, label, m / 2, yc, fontSize, color, textOpts);
            DrawMilsText(context, label, sheetW - m / 2, yc, fontSize, color, textOpts);
        }
    }

    /// <summary>Draws the selected built-in title block against the sheet's inner frame.</summary>
    private void RenderTitleBlock(IRenderContext context, SchSheetInfo sheet,
        double sheetW, double sheetH, double margin, uint color, double lineWidth)
    {
        double width = sheet.AnsiTitleBlock ? 6250 : 3500;
        double height = sheet.AnsiTitleBlock ? 1750 : 800;
        if (width > sheetW - 2 * margin || height > sheetH - 2 * margin) return;
        double left = sheetW - margin - width;
        var font = GetFont(0);
        var fontSize = GetFontSize(0);
        var options = new TextRenderOptions
        {
            FontFamily = font.FontName, Bold = font.Bold, Italic = font.Italic,
            HorizontalAlignment = TextHAlign.Left, VerticalAlignment = TextVAlign.Top
        };

        // Local coordinates are in mils, measured from the lower-left corner of the block.
        void Line(double x1, double y1, double x2, double y2) =>
            DrawMilsLine(context, left + x1, margin + y1, left + x2, margin + y2, color, lineWidth);

        void Caption(double x, double y, string text) =>
            DrawMilsText(context, text, left + x, margin + y, fontSize, color, options);

        // Long document values stay inside their cell. Keep the full string in the SVG.
        void Value(double x, double y, double endX, double bottomY, string? text)
        {
            if (string.IsNullOrWhiteSpace(text) || text == "*") return;
            var (sx, sy) = WorldMilsToScreen(left + x, margin + y);
            var (ex, ey) = WorldMilsToScreen(left + endX, margin + bottomY);
            context.SaveState();
            context.SetClipRect(sx, sy, ex - sx, ey - sy);
            try
            {
                context.DrawText(text, sx, sy, fontSize, color, options);
            }
            finally
            {
                context.ResetClip();
                context.RestoreState();
            }
        }

        string Field(string name) =>
            _documentParameters != null && _documentParameters.TryGetValue(name, out var value) && value != "*"
                ? FixTextEncoding(value) : string.Empty;

        string size = sheet.UseCustomSheet ? "Custom" : sheet.Style.ToString();
        Line(0, 0, 0, height);
        Line(0, height, width, height);
        if (!sheet.BorderOn)
        {
            Line(0, 0, width, 0);
            Line(width, 0, width, height);
        }

        if (sheet.AnsiTitleBlock)
        {
            Line(2000, 0, 2000, height);
            Line(2000, 1250, width, 1250);
            Line(2000, 630, width, 630);
            Line(2000, 250, width, 250);
            Line(2380, 250, 2380, 630);
            Line(3490, 250, 3490, 630);
            Line(5890, 250, 5890, 630);
            Line(3000, 0, 3000, 250);
            Line(4500, 0, 4500, 250);
            Caption(2050, 630, "Size");
            Caption(2050, 500, size);
            Caption(2430, 630, "FCSM No.");
            Caption(3540, 630, "DWG No.");
            Caption(5940, 630, "Rev");
            Caption(2050, 250, "Scale");
            Caption(4550, 250, "Sheet");
            return;
        }

        Line(0, 500, width, 500);
        Line(0, 200, width, 200);
        Line(0, 100, width, 100);
        Line(500, 200, 500, 500);
        Line(2500, 200, 2500, 500);
        Line(2000, 0, 2000, 200);

        Caption(50, 800, "Title");
        Value(100, 650, width, 500, Field("Title"));
        Caption(50, 500, "Size");
        Caption(100, 350, size);
        Caption(550, 500, "Number");
        Value(550, 350, 2500, 200, Field("DocumentNumber"));
        Caption(2550, 500, "Revision");
        Value(2550, 350, width, 200, Field("Revision"));
        Caption(50, 200, "Date:");
        Value(500, 200, 2000, 100, ResolveStringIndirection("=CurrentDate"));
        Value(2050, 200, width, 100, $"Sheet\u00a0 {Field("SheetNumber")}\u00a0 of  {Field("SheetTotal")}".TrimEnd());
        Caption(50, 100, "File:");
        Value(500, 100, 2000, 0, DocumentFileName);
        Caption(2050, 100, "Drawn By:");
        Value(2550, 100, width, 0, Field("DrawnBy"));
    }

    private (double, double) WorldMilsToScreen(double xMils, double yMils) =>
        _transform.WorldToScreen(Coord.FromMils(xMils), Coord.FromMils(yMils));

    private void DrawMilsLine(IRenderContext context, double x1, double y1, double x2, double y2, uint color, double width)
    {
        var (a, b) = WorldMilsToScreen(x1, y1);
        var (c, d) = WorldMilsToScreen(x2, y2);
        context.DrawLine(a, b, c, d, color, width);
    }

    private void DrawMilsRect(IRenderContext context, double xMin, double yMin, double xMax, double yMax, uint color, double width)
    {
        var (a, b) = WorldMilsToScreen(xMin, yMin);
        var (c, d) = WorldMilsToScreen(xMax, yMax);
        context.DrawRectangle(Math.Min(a, c), Math.Min(b, d), Math.Abs(c - a), Math.Abs(d - b), color, width);
    }

    private void DrawMilsText(IRenderContext context, string text, double xMils, double yMils,
        double fontSize, uint color, TextRenderOptions options)
    {
        if (string.IsNullOrEmpty(text)) return;
        var (sx, sy) = WorldMilsToScreen(xMils, yMils);
        context.DrawText(text, sx, sy, fontSize, color, options);
    }

    // ── Bus ─────────────────────────────────────────────────────────

    /// <summary>Renders a schematic bus as a thick polyline.</summary>
    public void RenderBus(IRenderContext context, SchBus bus)
    {
        if (bus.Vertices.Count < 2) return;

        var color = bus.Color != 0 ? ColorHelper.BgrToArgb(bus.Color) : DefaultBusColor;
        // Buses are drawn thicker than wires (Altium uses ~4 mil minimum).
        var lineWidth = Math.Max(_transform.MapLineWidthEnum(bus.LineWidth),
            _transform.ScaleValue(Coord.FromMils(4)));
        if (lineWidth < 2) lineWidth = 2;
        var style = MapSchLineStyle(bus.LineStyle);

        var xs = new double[bus.Vertices.Count];
        var ys = new double[bus.Vertices.Count];
        for (int i = 0; i < bus.Vertices.Count; i++)
            (xs[i], ys[i]) = _transform.WorldToScreen(bus.Vertices[i].X, bus.Vertices[i].Y);

        context.DrawPolyline(xs, ys, color, lineWidth, style);
    }

    /// <summary>Renders a schematic bus entry (the diagonal stub joining a wire to a bus).</summary>
    public void RenderBusEntry(IRenderContext context, SchBusEntry entry)
    {
        var (x1, y1) = _transform.WorldToScreen(entry.Location.X, entry.Location.Y);
        var (x2, y2) = _transform.WorldToScreen(entry.Corner.X, entry.Corner.Y);
        var color = entry.Color != 0 ? ColorHelper.BgrToArgb(entry.Color) : DefaultBusColor;
        var lineWidth = _transform.MapLineWidthEnum(entry.LineWidth);
        context.DrawLine(x1, y1, x2, y2, color, lineWidth);
    }

    // ── No-ERC ──────────────────────────────────────────────────────

    /// <summary>Renders a No-ERC marker as an X cross at the connection point.</summary>
    public void RenderNoErc(IRenderContext context, SchNoErc noErc)
    {
        var (sx, sy) = _transform.WorldToScreen(noErc.Location.X, noErc.Location.Y);
        var color = noErc.Color != 0 ? ColorHelper.BgrToArgb(noErc.Color) : ColorHelper.Red;
        var s = _transform.ScaleValue(Coord.FromMils(noErc.Symbol == 1 ? 8 : 4));
        if (s < 3) s = 3;
        var w = Math.Max(1.0, _transform.ScaleValue(Coord.FromMils(4)));
        context.DrawLine(sx - s, sy - s, sx + s, sy + s, color, w);
        context.DrawLine(sx - s, sy + s, sx + s, sy - s, color, w);
    }

    // ── Port ────────────────────────────────────────────────────────

    /// <summary>Renders a sheet port as a flag/hexagon outline with its net name.</summary>
    public void RenderPort(IRenderContext context, SchPort port)
    {
        var (x, y) = _transform.WorldToScreen(port.Location);
        var width = _transform.ScaleValue(port.Width > Coord.Zero ? port.Width : Coord.FromMils(100));
        var half = _transform.ScaleValue(port.Height > Coord.Zero ? port.Height : Coord.FromMils(20)) / 2;
        var tip = Math.Min(half, width / 2);
        // Styles 1/2 point left/right and 5/6 point up/down. Harnesses default to two pointed ends.
        var tips = port.Style & 3;
        if (!string.IsNullOrEmpty(port.HarnessType) && tips == 0 && !port.IsCustomStyle) tips = 3;
        var nearInset = (tips & (port.IsVertical ? 2 : 1)) != 0 ? tip : 0;
        var farInset = (tips & (port.IsVertical ? 1 : 2)) != 0 ? tip : 0;
        double[] xs = [nearInset, width - farInset, width, width - farInset, nearInset, 0];
        double[] ys = [-half, -half, 0, half, half, 0];

        // A harness port (one carrying a HarnessType) is drawn in the harness colour — a light blue —
        // not the yellow signal-port colour, so it visually matches its bundle and connector.
        uint fill, border;
        if (!string.IsNullOrEmpty(port.HarnessType))
        {
            fill = _harnessBundleColor != 0 ? _harnessBundleColor : ColorHelper.FromRgb(184, 201, 230);
            border = Darken(fill, 0.6);
        }
        else
        {
            fill = port.AreaColor != 0 ? ColorHelper.BgrToArgb(port.AreaColor) : ColorHelper.FromRgb(255, 255, 180);
            border = port.Color != 0 ? ColorHelper.BgrToArgb(port.Color) : DefaultBusColor;
        }
        context.SaveState();
        try
        {
            context.Translate(x, y);
            if (port.IsVertical) context.Rotate(-90);
            context.FillPolygon(xs, ys, fill);
            context.DrawPolygon(xs, ys, border, GetShapeLineWidth(port.BorderWidth, true));
            if (string.IsNullOrEmpty(port.Name)) return;
            var textColor = port.TextColor != 0 ? ColorHelper.BgrToArgb(port.TextColor) : ColorHelper.Black;
            var font = GetFont(port.FontId);
            var fontSize = GetFontSize(port.FontId);
            context.DrawText(port.Name, width / 2, 0, fontSize, textColor,
                new TextRenderOptions
                {
                    FontFamily = font.FontName,
                    Bold = font.Bold,
                    Italic = font.Italic,
                    HorizontalAlignment = TextHAlign.Center,
                    VerticalAlignment = TextVAlign.Middle
                });
        }
        finally
        {
            context.RestoreState();
        }
    }

    // ── Sheet symbol ────────────────────────────────────────────────

    /// <summary>Renders a hierarchical sheet symbol (box + names) and its sheet entries.</summary>
    public void RenderSheetSymbol(IRenderContext context, SchSheetSymbol sheet)
    {
        // Altium anchors the symbol at its TOP-left corner: Location is the top edge and the body
        // extends DOWNWARD by YSize. (The old code extended upward, mis-placing the box and entries.)
        var topY = sheet.Location.Y;
        var bottomY = sheet.Location.Y - sheet.YSize;
        var (sx0, sy0) = _transform.WorldToScreen(sheet.Location.X, topY);
        var (sx1, sy1) = _transform.WorldToScreen(sheet.Location.X + sheet.XSize, bottomY);
        double x = Math.Min(sx0, sx1), y = Math.Min(sy0, sy1);
        double w = Math.Abs(sx1 - sx0), h = Math.Abs(sy1 - sy0);

        var border = sheet.Color != 0 ? ColorHelper.BgrToArgb(sheet.Color) : DefaultBusColor;
        var lineWidth = _transform.MapLineWidthEnum(sheet.LineWidth);

        if (sheet.IsSolid)
            context.FillRectangle(x, y, w, h, ColorHelper.BgrToArgb(sheet.AreaColor));
        context.DrawRectangle(x, y, w, h, border, lineWidth);

        foreach (var entry in sheet.Entries)
            RenderSheetEntry(context, sheet, entry);

        // The sheet name (designator) and file name are separate, positioned child labels with their
        // own location, colour and font — render them as labels rather than auto-placing the strings.
        if (sheet.NameLabel != null)
            RenderLabel(context, sheet.NameLabel);
        else if (!string.IsNullOrEmpty(sheet.SheetName))
            DrawSheetSymbolStringFallback(context, sheet.SheetName!, x, y, border, above: true);

        if (sheet.FileNameLabel != null)
            RenderLabel(context, sheet.FileNameLabel);
        else if (!string.IsNullOrEmpty(sheet.FileName))
            DrawSheetSymbolStringFallback(context, sheet.FileName!, x, y, border, above: false);
    }

    /// <summary>Auto-places a sheet symbol's name/file string when no positioned label record exists.</summary>
    private void DrawSheetSymbolStringFallback(IRenderContext context, string text,
        double boxX, double boxTopY, uint color, bool above)
    {
        var font = GetFont(0);
        var fontSize = GetFontSize(0);
        // Both the name and the file name sit ABOVE the box in Altium (name on top, file just under it).
        double ty = above ? boxTopY - fontSize * 1.4 : boxTopY - fontSize * 0.2;
        context.DrawText(text, boxX, ty, fontSize, color, new TextRenderOptions
        {
            FontFamily = font.FontName,
            Bold = font.Bold,
            Italic = font.Italic,
            HorizontalAlignment = TextHAlign.Left,
            VerticalAlignment = TextVAlign.Bottom
        });
    }

    // Sheet-entry symbol dimensions (world mils): L = depth into the body, H = half height,
    // A = the triangular arrow notch depth. Chosen to match Altium's standard "Block & Triangle" entry.
    private const double EntryLengthMils = 100.0;
    private const double EntryHalfHeightMils = 25.0;
    private const double EntryArrowMils = 50.0;

    private void RenderSheetEntry(IRenderContext context, SchSheetSymbol sheet, SchSheetEntry entry)
    {
        // The connection point sits on the symbol edge; DistanceFromTop is measured DOWN from the top.
        var ey = sheet.Location.Y - entry.DistanceFromTop;
        bool left = entry.Side != 1; // 1 = Right; everything else anchors to the left edge
        var ex = left ? sheet.Location.X : sheet.Location.X + sheet.XSize;

        var (px, py) = _transform.WorldToScreen(ex, ey);
        var fill = entry.AreaColor != 0 ? ColorHelper.BgrToArgb(entry.AreaColor) : ColorHelper.FromRgb(255, 255, 180);
        var border = entry.Color != 0 ? ColorHelper.BgrToArgb(entry.Color) : DefaultBusColor;
        double lineWidth = Math.Max(1.0, _transform.ScaleValue(Coord.FromMils(3)));

        double dir = left ? 1 : -1; // screen-x direction pointing INTO the body
        double L = _transform.ScaleValue(Coord.FromMils(EntryLengthMils));
        double H = _transform.ScaleValue(Coord.FromMils(EntryHalfHeightMils));
        double A = _transform.ScaleValue(Coord.FromMils(EntryArrowMils));

        double xEdge = px;                 // at the body edge (wire connection)
        double xFar = px + dir * L;        // deepest point inside the body
        double xInnerEdge = px + dir * A;  // arrow notch near the edge
        double xInnerFar = px + dir * (L - A); // arrow notch near the far end

        double[] xs, ys;
        switch (entry.IoType)
        {
            case 2: // Input — flat at the edge, arrow pointing INTO the body
                xs = new[] { xInnerFar, xFar, xInnerFar, xEdge, xEdge };
                ys = new[] { py - H, py, py + H, py + H, py - H };
                break;
            case 1: // Output — arrow pointing OUT toward the connection, flat far side
                xs = new[] { xFar, xFar, xInnerEdge, xEdge, xInnerEdge };
                ys = new[] { py - H, py + H, py + H, py, py - H };
                break;
            case 3: // Bidirectional — double-pointed hexagon
                xs = new[] { xInnerFar, xFar, xInnerFar, xInnerEdge, xEdge, xInnerEdge };
                ys = new[] { py - H, py, py + H, py + H, py, py - H };
                break;
            default: // Unspecified — plain rectangle
                xs = new[] { xEdge, xFar, xFar, xEdge };
                ys = new[] { py - H, py - H, py + H, py + H };
                break;
        }

        context.FillPolygon(xs, ys, fill);
        context.DrawPolygon(xs, ys, border, lineWidth);

        if (!string.IsNullOrEmpty(entry.Name))
        {
            var font = GetFont(entry.FontId);
            var fontSize = GetFontSize(entry.FontId);
            var textColor = entry.TextColor != 0 ? ColorHelper.BgrToArgb(entry.TextColor) : border;
            double gap = _transform.ScaleValue(Coord.FromMils(20));
            context.DrawText(entry.Name, xFar + dir * gap, py, fontSize, textColor,
                new TextRenderOptions
                {
                    FontFamily = font.FontName,
                    Bold = font.Bold,
                    Italic = font.Italic,
                    HorizontalAlignment = left ? TextHAlign.Left : TextHAlign.Right,
                    VerticalAlignment = TextVAlign.Middle
                });
        }
    }

    // ── Harness ─────────────────────────────────────────────────────

    /// <summary>Renders a signal harness (the thick bundle wire connecting a port to a harness connector).</summary>
    public void RenderSignalHarness(IRenderContext context, SchSignalHarness harness)
    {
        if (harness.Vertices.Count < 2) return;
        var color = harness.Color != 0 ? ColorHelper.BgrToArgb(harness.Color) : DefaultBusColor;
        // A signal harness is much thicker than a normal wire (and a light harness colour). LineWidth is
        // a 0-3 index; map it generously so the bundle reads as a fat band, not a wire.
        var lineWidth = Math.Max(_transform.ScaleValue(Coord.FromMils(Math.Max(harness.LineWidth, 1) * 8.0)), 3.0);
        var xs = new double[harness.Vertices.Count];
        var ys = new double[harness.Vertices.Count];
        for (int i = 0; i < harness.Vertices.Count; i++)
            (xs[i], ys[i]) = _transform.WorldToScreen(harness.Vertices[i].X, harness.Vertices[i].Y);
        context.DrawPolyline(xs, ys, color, lineWidth);
    }

    /// <summary>Renders a harness connector: its rounded body, type label, and bundle entries.</summary>
    public void RenderHarnessConnector(IRenderContext context, SchHarnessConnector connector)
    {
        // Location is the TOP-left; the body extends right by XSize and down by YSize.
        var topY = connector.Location.Y;
        var bottomY = connector.Location.Y - connector.YSize;
        var (sx0, sy0) = _transform.WorldToScreen(connector.Location.X, topY);
        var (sx1, sy1) = _transform.WorldToScreen(connector.Location.X + connector.XSize, bottomY);
        double x = Math.Min(sx0, sx1), y = Math.Min(sy0, sy1);
        double w = Math.Abs(sx1 - sx0), h = Math.Abs(sy1 - sy0);
        if (w <= 0 || h <= 0) return;

        var border = connector.Color != 0 ? ColorHelper.BgrToArgb(connector.Color) : DefaultBusColor;
        var fill = ColorHelper.BgrToArgb(connector.AreaColor);
        var lineWidth = _transform.MapLineWidthEnum(connector.LineWidth);
        double radius = Math.Min(Math.Min(w, h) / 2.0, _transform.ScaleValue(Coord.FromMils(50)));

        context.FillRoundedRectangle(x, y, w, h, radius, fill);
        context.DrawRoundedRectangle(x, y, w, h, radius, radius, border, lineWidth);

        if (connector.TypeLabel is { } tl && !string.IsNullOrEmpty(tl.Text))
        {
            var (tx, ty) = _transform.WorldToScreen(tl.Location.X, tl.Location.Y);
            var tcolor = tl.Color != 0 ? ColorHelper.BgrToArgb(tl.Color) : border;
            var font = GetFont(tl.FontId);
            // Altium anchors the harness-type label at the RIGHT of the text (the label's Location is
            // its right edge), so the name extends leftward from there.
            context.DrawText(FixTextEncoding(tl.Text), tx, ty, GetFontSize(tl.FontId), tcolor,
                new TextRenderOptions
                {
                    FontFamily = font.FontName,
                    Bold = font.Bold,
                    Italic = font.Italic,
                    HorizontalAlignment = TextHAlign.Right,
                    VerticalAlignment = TextVAlign.Bottom
                });
        }

        foreach (var entry in connector.Entries)
            RenderHarnessEntry(context, connector, x, y, w, h, border, entry);
    }

    private void RenderHarnessEntry(IRenderContext context, SchHarnessConnector connector,
        double boxX, double boxY, double boxW, double boxH, uint defaultColor, SchHarnessEntry entry)
    {
        bool right = entry.Side == 1; // 0 = Left edge, 1 = Right edge
        var ey = connector.Location.Y - entry.DistanceFromTop;
        var ex = right ? connector.Location.X + connector.XSize : connector.Location.X;
        var (px, py) = _transform.WorldToScreen(ex, ey);

        var textColor = entry.TextColor != 0 ? ColorHelper.BgrToArgb(entry.TextColor) : defaultColor;
        var font = GetFont(entry.TextFontId);
        var fontSize = GetFontSize(entry.TextFontId);

        // Connection dot on the body edge where the entry's wire attaches.
        double dot = Math.Max(2.0, _transform.ScaleValue(Coord.FromMils(6)));
        context.FillEllipse(px, py, dot / 2, dot / 2, textColor);

        if (string.IsNullOrEmpty(entry.Text)) return;
        // Entry name sits INSIDE the body, aligned to its connection edge (Altium lists the bundle
        // members inside the connector box).
        double margin = _transform.ScaleValue(Coord.FromMils(15));
        double textX = right ? boxX + boxW - margin : boxX + margin;
        context.DrawText(FixTextEncoding(entry.Text), textX, py, fontSize, textColor,
            new TextRenderOptions
            {
                FontFamily = font.FontName,
                Bold = font.Bold,
                Italic = font.Italic,
                HorizontalAlignment = right ? TextHAlign.Right : TextHAlign.Left,
                VerticalAlignment = TextVAlign.Middle
            });
    }

    // ── Helpers ─────────────────────────────────────────────────────

    // Keep the stroke in sheet units so zooming an SVG preserves its width relative to the geometry.
    private double ScaleStrokeWidth(Coord width) => _transform.ScaleValue(width > Coord.Zero ? width : HairlineWidth);

    private double GetRectangleLineWidth(Coord width, bool filled)
    {
        if (width > Coord.Zero) return _transform.ScaleValue(width);
        var hairline = _transform.ScaleValue(HairlineWidth);
        return filled ? hairline : Math.Max(hairline, DefaultLineWidth);
    }

    private double GetShapeLineWidth(int widthIndex, bool filled) =>
        filled && widthIndex == 0 ? _transform.ScaleValue(HairlineWidth) : _transform.MapLineWidthEnum(widthIndex);

    private static uint GetShapeFillColor(int bgrColor, bool transparent)
    {
        var color = ColorHelper.BgrToArgb(bgrColor);
        return transparent ? (color & 0x00FFFFFFu) | 0x80000000u : color;
    }

    private static uint GetArgbColor(int bgrColor)
    {
        return bgrColor != 0 ? ColorHelper.BgrToArgb(bgrColor) : ColorHelper.Black;
    }

    /// <summary>Returns the ARGB colour with its RGB channels scaled by <paramref name="factor"/> (alpha kept).</summary>
    private static uint Darken(uint argb, double factor)
    {
        uint a = (argb >> 24) & 0xFF;
        uint r = (uint)(((argb >> 16) & 0xFF) * factor);
        uint g = (uint)(((argb >> 8) & 0xFF) * factor);
        uint b = (uint)((argb & 0xFF) * factor);
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    private static double ComputeSweep(double startAngle, double endAngle)
    {
        var sweep = endAngle - startAngle;
        if (sweep <= 0) sweep += 360.0;
        return sweep;
    }

    private static LineStyle MapSchLineStyle(int lineStyle)
    {
        return lineStyle switch
        {
            1 => LineStyle.Dash,
            2 => LineStyle.Dot,
            3 => LineStyle.DashDot,
            _ => LineStyle.Solid
        };
    }

    private static LineStyle MapSchLineStyleEnum(SchLineStyle lineStyle)
    {
        return lineStyle switch
        {
            SchLineStyle.Dashed => LineStyle.Dash,
            SchLineStyle.Dotted => LineStyle.Dot,
            _ => LineStyle.Solid
        };
    }

    private static (TextHAlign h, TextVAlign v) MapJustification(TextJustification justification)
    {
        return justification switch
        {
            TextJustification.BottomLeft => (TextHAlign.Left, TextVAlign.Bottom),
            TextJustification.BottomCenter => (TextHAlign.Center, TextVAlign.Bottom),
            TextJustification.BottomRight => (TextHAlign.Right, TextVAlign.Bottom),
            TextJustification.MiddleLeft => (TextHAlign.Left, TextVAlign.Middle),
            TextJustification.MiddleCenter => (TextHAlign.Center, TextVAlign.Middle),
            TextJustification.MiddleRight => (TextHAlign.Right, TextVAlign.Middle),
            TextJustification.TopLeft => (TextHAlign.Left, TextVAlign.Top),
            TextJustification.TopCenter => (TextHAlign.Center, TextVAlign.Top),
            TextJustification.TopRight => (TextHAlign.Right, TextVAlign.Top),
            _ => (TextHAlign.Left, TextVAlign.Bottom)
        };
    }

    private SchFontInfo GetFont(int fontId)
    {
        // FontId is 1-based. An out-of-range / zero id (e.g. pin name & designator text, sheet entries)
        // resolves to the document's SYSTEM font — NOT blindly the first table entry. Altium's first
        // table slot is often Times New Roman while the sheet's real default is e.g. Trebuchet MS.
        if (Fonts != null && Fonts.Count > 0)
        {
            if (fontId < 1 || fontId > Fonts.Count)
                fontId = (SystemFontId >= 1 && SystemFontId <= Fonts.Count) ? SystemFontId : 1;
            return Fonts[fontId - 1];
        }
        return new SchFontInfo("Arial", DefaultFontSize, false, false);
    }

    private double GetFontSize(int fontId)
    {
        var font = GetFont(fontId);
        // Convert the point size to a world height (mils) and scale by zoom so schematic text
        // tracks the drawing instead of being a fixed pixel size. Floor at 1px for visibility.
        var px = _transform.ScaleValue(Coord.FromMils(font.Size * PointToMils)) * font.EmScale;
        return px < 1.0 ? 1.0 : px;
    }

    private static List<string> WrapText(IRenderContext context, string text, double fontSize,
        TextRenderOptions options, double maxWidth)
    {
        var lines = new List<string>();
        // First split on explicit newlines
        var paragraphs = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);

        foreach (var paragraph in paragraphs)
        {
            if (string.IsNullOrEmpty(paragraph))
            {
                lines.Add(string.Empty);
                continue;
            }

            var words = paragraph.Split(' ');
            var currentLine = words[0];

            for (int i = 1; i < words.Length; i++)
            {
                var testLine = currentLine + " " + words[i];
                var metrics = context.MeasureText(testLine, fontSize, options);
                if (metrics.Width > maxWidth && !string.IsNullOrEmpty(currentLine))
                {
                    lines.Add(currentLine);
                    currentLine = words[i];
                }
                else
                {
                    currentLine = testLine;
                }
            }
            lines.Add(currentLine);
        }

        return lines;
    }

    /// <summary>
    /// Resolves string indirection: if the text starts with "=" it looks up the
    /// parameter value from the current component's parameter list.
    /// For example, "=Value" resolves to the Value parameter's text.
    /// </summary>
    private string ResolveStringIndirection(string text)
    {
        if (!ParameterReference.TryGetReferencedName(text, out var name))
            return FixTextEncoding(text);
        var value = LookupParameter(name);
        return FixTextEncoding(value == null ? name : ParameterReference.Resolve(value, LookupParameter) ?? value);
    }

    private string? LookupParameter(string parameterName)
    {
        if (_currentComponent?.GetParameterValue(parameterName) is { } componentValue)
            return componentValue;

        // 2. Live-computed special strings. Altium evaluates these at render time and they are NOT
        //    backed by a stored parameter, so they must win over any same-named "*" placeholder param.
        if (TryResolveComputedString(parameterName, out var computed))
            return computed;

        // 3. Document parameters (title-block fields: Title, Revision, Organization, SheetNumber, …).
        if (_documentParameters != null &&
            _documentParameters.TryGetValue(parameterName, out var docValue) &&
            !string.IsNullOrEmpty(docValue))
        {
            return docValue;
        }

        // 4. Sheet numbering fallback when no parameter supplies it.
        if (string.Equals(parameterName, "SheetNumber", StringComparison.OrdinalIgnoreCase)) return "1";
        if (string.Equals(parameterName, "SheetTotal", StringComparison.OrdinalIgnoreCase)) return "1";

        return null;
    }

    /// <summary>
    /// Resolves Altium's live special strings (current date/time, document name/path) that Altium
    /// computes at render time rather than reading from a parameter. Returns false for other names.
    /// </summary>
    private bool TryResolveComputedString(string name, out string value)
    {
        var now = DateTime.Now;
        switch (name.ToUpperInvariant())
        {
            case "CURRENTFOOTPRINT" when _currentComponent != null:
                value = _currentComponent.CurrentFootprint ?? string.Empty;
                return true;
            case "CURRENTDATE":
                value = now.ToShortDateString();
                return true;
            case "CURRENTTIME":
                value = now.ToLongTimeString();
                return true;
            case "DOCUMENTNAME":
            case "SHEETNAME":
                value = DocumentFileName ?? string.Empty;
                return true;
            case "PROJECTNAME" when !string.IsNullOrEmpty(_projectFileName):
                value = _projectFileName;
                return true;
            case "DOCUMENTFULLPATHANDNAME":
                value = DocumentFullPath ?? DocumentFileName ?? string.Empty;
                return true;
            default:
                value = string.Empty;
                return false;
        }
    }

    /// <summary>
    /// Repairs UTF-8 parameter values that were decoded as Windows-1252 (Altium stores some text,
    /// e.g. "µF", UTF-8-encoded behind a %UTF8% marker the reader doesn't decode, so "µ" arrives as
    /// "Âµ"). Re-interprets the Latin-1 bytes as UTF-8 when that yields a valid string.
    /// </summary>
    internal static string FixTextEncoding(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        bool suspect = false;
        foreach (var c in text)
        {
            if (c > 0xFF) return text;              // already real Unicode — leave it
            if (c is 'Â' or 'Ã') suspect = true; // UTF-8 lead bytes seen as Â / Ã
        }
        if (!suspect) return text;

        try
        {
            var bytes = System.Text.Encoding.Latin1.GetBytes(text);
            return new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch
        {
            return text;
        }
    }

    /// <summary>
    /// Checks whether a primitive should be rendered based on the current PartFilter.
    /// Uses dynamic property access since OwnerPartId is not on the IPrimitive interface.
    /// </summary>
    private bool IsPartVisible(object primitive)
    {
        if (PartFilter is not { } partId || partId <= 0)
            return true;

        var (ownerPartId, ownerDisplayMode) = GetOwnerPart(primitive);

        // A negative OwnerPartId (-1) marks an object owned by the component as a whole rather than one
        // part — the Designator/Comment parameters. A placed instance on a sheet shows them; a bare
        // library-symbol preview does not draw them.
        if (ownerPartId < 0)
            return _renderingPlacedInstance;

        // OwnerPartId 0 means "all parts" (shared across all parts)
        if (ownerPartId != 0 && ownerPartId != partId)
            return false;

        // Alternate display modes (e.g. De Morgan / IEEE graphics) are stored alongside the normal one,
        // each tagged with OwnerPartDisplayMode; draw only the component's current mode.
        return _currentComponent is not { DisplayModeCount: > 1 } component
            || ownerDisplayMode == component.DisplayMode;
    }

    /// <summary>
    /// Gets the OwnerPartId and OwnerPartDisplayMode from a primitive via pattern matching.
    /// Returns (0, 0) (visible in all parts, normal mode) for an unknown type.
    /// </summary>
    private static (int PartId, int DisplayMode) GetOwnerPart(object primitive)
    {
        // Use a type switch for the concrete schematic types
        // This avoids reflection overhead while covering all known types
        return primitive switch
        {
            SchPin p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchLine p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchRectangle p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchLabel p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchWire p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchPolyline p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchPolygon p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchArc p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchBezier p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchEllipse p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchRoundedRectangle p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchPie p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchNetLabel p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchJunction p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchParameter p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchTextFrame p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchImage p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchSymbol p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchEllipticalArc p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            SchPowerObject p => (p.OwnerPartId, p.OwnerPartDisplayMode),
            _ => (0, 0) // Unknown type — treat as visible in all parts
        };
    }
}
