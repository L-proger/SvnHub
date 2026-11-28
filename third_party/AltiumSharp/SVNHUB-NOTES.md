# SvnHub Integration Notes

SvnHub builds server-side previews from [issus/AltiumSharp at 5caeff2](https://github.com/issus/AltiumSharp/tree/5caeff2fc0b15c9b63f226ba3f872c65f7f39486), dated 2026-11-21. Upstream declares version `2.0.0-alpha.5`. The snapshot includes the later fix for rendering only the placed part of a multi-part schematic symbol.

The shared source directories match the submodule revisions pinned by that commit:

- `OriginalCircuit.Eda.Abstractions` at `114b40b94fcde0cd68a0c6a5db4d26b7aa3fb0f3`
- `OriginalCircuit.Eda.Rendering` at `b24200f06618cecd36f42ff966e9db9ea9491f35`

SvnHub imports only the projects required for SVG rendering:

- `OriginalCircuit.Altium`
- `OriginalCircuit.Altium.Generators`
- `OriginalCircuit.Altium.Rendering.Core`
- `OriginalCircuit.Altium.Rendering.Svg`
- `OriginalCircuit.Eda.Abstractions`
- `OriginalCircuit.Eda.Rendering.Core`
- `OriginalCircuit.Eda.Rendering.Svg`

Only the SVG project graph is built. A future switch to the `OriginalCircuit.Altium.Rendering.Svg` NuGet package also requires public access to the geometry used by iBOM.

`Directory.Build.props` is intentionally simplified for SvnHub build usage: packaging, SourceLink, documentation XML generation, and NuGet audit settings from the upstream repository are not needed for this vendored source dependency.

SvnHub adds small public facade files over existing rendering internals so the iBOM exporter can reuse upstream geometry without reflection:

- `src/OriginalCircuit.Altium.Rendering.Core/AltiumStrokeTextGeometry.cs`
- `src/OriginalCircuit.Altium.Rendering.Core/AltiumBarcodeTextGeometry.cs`

Keep these two files on refresh while the underlying geometry APIs are internal. They were introduced in SvnHub commit `89041a4`.

SvnHub also patches `SchComponentRenderer.cs` for schematic symbols with overlapping body graphics. Draw the body shapes in stable `IndexInSheet` order. Filled rectangles, rounded rectangles, and polygons retain the physical width of their thinnest outline and use half-opacity fill when marked transparent. Pin names and numbers use the sheet or custom pin font and the stored colors. The USB-C connector `USB_C_SHOUHAN_16PIN` has two columns of twelve contacts over a rounded shell. Each of its four striped contacts uses white polygons over a translucent black rectangle.

For rectangle records 10 and 14, the SchDoc and SchLib readers and writers treat `LineWidth` and `LineWidth_Frac` as a DXP distance. One whole unit is 10 mils. J1 uses this width on the black shell and eight gray contact borders. A zero width denotes a hairline, as on the striped contacts.

Placed components retain their sheet index and share a drawing order with wires and harness connectors. In `AltSocketUSB_SCH.SchDoc`, U2 has index 96 and the SWDIO, USB_D_P and NRST wires have indices 114, 115 and 120. Their paths cross the symbol's filled polygon.

Ellipse fills (record 8) use the stored area color when `IsSolid` is set. The `Transparent` flag gives that fill half opacity. The four M3 symbols B1–B4 in `AntennaTunning/Tunning.SchDoc` use both flags.

Circular arcs (record 12) use the same DXP stroke width as adjoining polylines, including `LineWidth_Frac`. In `AltDebugBoardSCH.SchDoc`, each of L2, L3 and L4 has four 40-mil-radius turns with 10-mil strokes. Their ellipse records have one zero radius, on different axes depending on orientation. Preserve both radii independently and omit degenerate ellipses from the drawing.

ANT1 on the same sheet uses two short Bézier records (type 5) for the antenna arms. Render the final two- or three-point segment as well as full cubics. Both Béziers and elliptical arcs (record 11) use physical stroke widths. The visible Comment references the hidden Footprint parameter, whose value is `=CurrentFootprint`; the preview resolves the chain to the selected PCB model.

Wires, polylines and lines (records 27, 6 and 13) also use DXP distances, including fractional widths. The renderer scales their stroke with the sheet geometry. The wires around U3 and the graphics of R0 and C18 in `AltMainSCH.SchDoc` use 10 mils, as do the pin leads and the standard power and ground strokes. A one-pixel minimum at full-sheet export would double these widths when zooming the SVG. [Wire width in the KiCad Altium reader](https://docs.kicad.org/doxygen/altium__parser__sch_8cpp_source.html#l00758)

The schematic renderer draws the unfilled triangle for IEEE symbol 11 (record 3) using the symbol's origin, scale, and orientation. In `Antilatency.VPSocket.IO.SchDoc`, D7, D8, D10, and D11 use this primitive between the anode lead and the separate cathode bar.

Pin direction arrows use a white fill and a hairline outline. On bidirectional pins the input arrow points toward the component body and the output arrow points along the lead, with 10 mils between their bases. U2C in `AltMainSCH.SchDoc` shows this on both sides of BANK5.

Pin names and designators are anchored to the body end of each pin. The default margins are 50 mils inside for names and 80 mils outside for designators. Both rows of vertical pins read bottom to top. The nRF52832 in `AltDebugBoardSCH.SchDoc` also contains ten red IEEE dot symbols (record 3, symbol 1), drawn as rings centred on their stored coordinates. [Altium pin margin settings](https://www.altium.com/documentation/altium-dxp-developer/schematic-api-design-objects-interfaces-reference)

Schematic blankets (record 225) can live in either the FileHeader or Additional stream. The reader exposes both and preserves the original Additional stream on save. The renderer paints blanket polygons behind the circuitry and draws the corner marker. SVG hairlines keep their width and dash spacing in display pixels when the viewer zooms. In `AltMainSCH.SchDoc` the Additional stream contains six large regions and a smaller one around the LVDS connections.

`AltAdapterBoard.SchDoc` contains five expanded Compile Masks (record 211). Draw each mask in its stored colours and dim fully enclosed objects, including the pins and captions of enclosed symbols. A mask with `COLLAPSED=T` only shows its corner marker. Pin names such as JLINK pin 15 (`RESET`) carry overline markers per character. SVG text decoration uses the displayed font for the length of each marked run.

The SchDoc and SchLib readers decode the explicit `%UTF8%TEXT` field for text frames (record 28) and parameters. It takes precedence over the legacy `TEXT` copy even when that copy appears first. The note above U3 in `AltMainSCH.SchDoc` contains both spellings separated by three pipes. The renderer uses the decoded frame text directly.

For built-in title blocks the renderer uses the inner sheet frame and the layout selected by `DocumentBorderStyle`. A sheet of paper size A can use the Standard block. The grid on `Antilatency.VPSocket.IO.SchDoc` is 3500 × 800 mils, shares its right and bottom edges with the sheet frame, and uses the sheet font. SvnHub passes the SVN filename and repository path when reading a SchDoc stream. [Built-in title block layouts](https://github.com/wavenumber-eng/altium_monkey/blob/main/src/py/altium_monkey/sch_paint_ir/_producer_titleblock.py)

The sheet flag `ShowTemplateGraphics` controls the visibility of graphics owned by a SchDot template independently of `TitleBlockOn`. The A3 sheet `Alt.Tester.Jigs.A.Electronics.SchDoc` retains 33 objects from an A2 template with both flags off. A hidden template also leaves the built-in frame and title block available when their respective flags are enabled.

Free-standing special-string labels can appear anywhere on the sheet. On `McuHarness.SchDoc`, `=DocumentName` and `=ProjectName` are headings in the upper left. The sheet also requests the standard A3 title block in the lower right.

For `=ProjectName` the SVN preview supplies the filename of a readable PrjPCB that references the sheet at the requested revision. This takes precedence over the stored sheet parameter (a `*` placeholder in `Alt.Tester.Main.SchDoc`).

The schematic sheet background uses record 31's `AREACOLOR`, `VISIBLEGRIDON` and `VISIBLEGRIDSIZE`. For example, `AltSocketUSB_SCH.SchDoc` enables a 100-mil visible grid. Its lines follow the sheet origin, end at the inner frame and use a stronger stroke colour every tenth division.

The sheet renderer draws parameter set directives (record 43) and their visible child parameters (record 41). In `McuHarness.SchDoc` the SPI and I²C class names have their own sheet coordinates and fonts. The directive supplies the orientation, colour and caption of the information marker. The three `DIFFPAIR` directives on that sheet use the paired-trace symbol.

On `UsbPd.SchDoc` all 18 generated junctions (record 29, `IndexInSheet=-1`) omit the marker size. The preview uses a navy 40-mil disk for automatic wire junctions, based on the Altium view at the 100-mil pin pitch of J4. Altium configures their appearance in the editor preferences. [Schematic connectivity](https://www.altium.com/documentation/altium-designer/schematic/creating-circuit-connectivity)

Sheet ports use their stored style for the body, text rotation, bounds and second terminal. For example, style 4 on `UI_HO0` in `McuHarness.SchDoc` places a rectangle above the anchor. For wire highlights, SvnHub passes the referencing PrjPCB's `[NetInfos]` colours to the renderer. It matches sheet nets to those colours and draws their wire paths behind the conductors. [Altium net colour overrides](https://www.altium.com/documentation/altium-designer/sch-pcb/using-net-highlight-color)

SvnHub supplies the schematic SVG renderer with the em-to-cell height ratio of each font face, including the embedded GOST faces. Altium's stored font size specifies a cell height of 10 mils per size unit. SVG needs the em height. For Arial Regular with 2048 units per em and cell metrics 1854 + 434, a size-10 cell spans 100 mils and its em spans 89.51 mils. [Schematic font conversion](https://github.com/wavenumber-eng/altium_monkey/blob/main/src/py/altium_monkey/sch_paint_ir/_producer_label.py) and [OpenType metric selection](https://github.com/wavenumber-eng/altium_monkey/blob/main/src/py/altium_monkey/altium_ttf_metrics.py)

The original import in SvnHub commit `946322a` also patched `SchDocReader`, `SchTemplate`, and `SchDocument` to keep template-owned graphics out of the sheet's top-level primitives. Upstream now handles record 39 ownership, draws the template graphics behind the schematic, and skips the built-in title block when the template supplies one. Use upstream's `SchTemplate.OwnedPrimitives` on future refreshes. [Upstream ownership fix](https://github.com/issus/AltiumSharp/commit/ce72437f30cd54f549601d4e0ca5846d21272150)
