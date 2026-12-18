# Reading saved SOLIDWORKS graphics

The reader has two independent layers. Neither layer needs SVN, ASP.NET or Three.js.

- `SolidWorksDocument.FindStream` locates a named packed stream and returns a view over the original buffer. `SolidWorksGraphics.Extract` packages the optional assembly tree and the required display lists without decompressing or recompressing either stream.
- [The JavaScript modules](../../wwwroot/js/solidworks/) decode the saved graphics. `readGraphics(blob)` reads a little-endian 32-bit tree length in bytes, the optional gzip tree and the remaining gzip display lists. Tree parsing needs a browser DOM. `unpack(blob, limit)` validates the compressed data and bounds the output. `decodeDisplayLists(bytes, assembly, tree)` also works directly on uncompressed display lists in Node.js.

The result contains shared positions, optional normals, triangle indices and material groups. Each group's `start` and `count` are measured in indices. The material holds sRGB colour as 0xRRGGBB, normalized lighting coefficients, transparency, the physical material string and the shader name when present. A null material requests a neutral surface. Check `appearancesComplete` to detect unsupported or damaged appearance records.

The reader uses the first entry of each saved display state map. A component override takes priority, followed by the face, body, part and document. The archive also counts hidden geometry and other display states when resolving shared object references. The renderer chooses how to represent the decoded properties under its own lighting. It never resolves paths embedded in a model.

The optional shader record supplies `reflectivity`, `specularColor` (0xRRGGBB), `specularSpread` and `ior`. The three scalar fields use single precision. The [legacy roughness property](https://help.solidworks.com/2026/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IRenderMaterial~Roughness.html) describes specular spread. Keep `physicalMaterial` verbatim because some files store a bare name such as `Steel` and others contain a [database, name and material ID](https://help.solidworks.com/2026/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IPartDoc~MaterialIdName.html).

## Object identity and visibility

`objects` lists the rendered assembly instances or standalone part bodies in vertex order. Each record starts at vertex `start` and ends before the next record or the end of the position buffer. Assembly records carry the full placement `path`. Part records carry a body `name`, which may be empty or repeated. If the body records cannot be decoded, the part remains selectable as a single object.

The [object tree](../../wwwroot/js/solidworks-parts.js) groups assembly paths and slash-separated body names. Each triangle and saved edge belongs to one vertex range. The viewer selects objects by vertex index and changes draw groups when visibility changes. Surfaces, highlights, shadows and section passes reuse the same mesh buffers. Hidden and suppressed instances excluded during decoding stay outside the preview.

## Model edges and silhouettes

The fourth and fifth arrays of each face in `DisplayLists` encode edge IDs and per-strip record lengths. The [edge reader](../../wwwroot/js/solidworks/edges.js) returns two additional buffers that reuse the mesh vertices.

- `edges` contains pairs of vertex indices for the saved model edges, including tangent joins. A shared edge is taken from one face of its body. Unsupported edge records leave the shaded mesh available.
- `adjacency` contains pairs of offsets into the triangle index buffer. Each offset starts a directed side, ending at the next corner of that triangle. Internal sides within a strip pair directly. Across strip breaks, only exact reversed endpoints within one face pair up.

For a perspective camera, `writeSilhouette` finds internal sides whose two triangles face opposite ways relative to the eye. It writes pairs of vertex indices into a reusable output buffer. The eye and vertices must be in the same coordinate system. The viewer depth-tests the lines and masks rear edges even on translucent parts. Precision is limited by the tessellation saved with the document.

During an orbit drag the viewer keeps the saved model edges visible and skips silhouette calculation. The first frame after release restores the silhouette for the final viewpoint. Panning and zooming keep both kinds of lines visible.

## Section view

The [section viewer](../../wwwroot/js/solidworks-section.js) shares one world-space clipping plane across the model, visible lines and depth masks. The slider spans the centred bounding box along the selected axis. Offsets are shown in millimetres from its midpoint. Flip changes the retained side while keeping the plane in place. Moving the plane reuses the mesh and the current silhouette.

Fill uses the [Three.js stencil clipping technique](https://threejs.org/examples/webgl_clipping_stencil.html). Two passes count back and front faces with opposite signs, using the same geometry buffers. A quad at the cut supplies colour and depth where the count is nonzero. This assumes closed, consistently oriented solids. Turn Fill off for sheet bodies or incomplete meshes. Picking uses the same half-space and crossing count for the zoom and rotation anchor. The viewer disables the fixed studio shadow map during sectioning because it still contains the removed geometry.

## Rendering appearances

SOLIDWORKS distinguishes [legacy and DSPBR appearances](https://help.solidworks.com/2026/english/SolidWorks/sldworks/HIDD_DVE_MATERIALS_COLOR_IMAGE_parts.htm). The following paths are relative to the SOLIDWORKS 2026 installation used for comparison.

- `shaders/appearancedefinitions.xml` selects the same `PerPixelLighting2` template for `defaultplastic`, `chromiumplate` and `polishedgold`. The presets differ in environment blending and angular response.
- `shaders/template/perpixellighting2.glsl` computes the angle-dependent reflection weight around lines 725–766. The `PVColorEnvBlend` path modulates ambient and diffuse light with the environment around lines 996–1034 and adds the specular highlight separately around line 1189. See also `shaders/template/common.glsl` around line 935 for the highlight exponent.
- `data/dspbr/shaderToDspbr.dat` maps shader IDs to PBR presets. The [generated lookup](../../wwwroot/js/solidworks-finishes.js) groups IDs with equal scalar properties. It uses the matching `data/graphics/Materials` defaults to interpret changes to legacy spread only when they agree for a given ID.

The [Three.js adapter](../../wwwroot/js/solidworks-rendering.js) looks up the exact shader ID ignoring case. Only the preset determines metalness. The model supplies colour, opacity, specular tint and environment intensity. A saved refractive index above 1 takes precedence. Otherwise the adapter uses a specific preset index when available or estimates reflectance from the specular coefficient. For an edited spread it scales preset roughness by the ratio of approximate highlight widths. Unmapped surfaces use the saved shininess and a dielectric response.

This is an approximation under studio lighting. It omits external textures, anisotropy and the legacy shader's exact blending. No SOLIDWORKS installation is required to build or serve SvnHub. To refresh the scalar lookup from a local installation, run `node scripts/generate-solidworks-finishes.mjs "<SOLIDWORKS installation>/data"` from the repository root. Review the resulting changes before committing.

## Format references

The packed streams and strip arrays follow the layout described by [sldprt-export](https://github.com/XRTC5/sldprt-export). The object references follow the [MFC archive format](https://learn.microsoft.com/en-us/cpp/mfc/tn002-persistent-object-data-format?view=msvc-170). The [SOLIDWORKS material property API](https://help.solidworks.com/2024/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IFace2~SetMaterialPropertyValues2.html) describes the visual coefficients. The binary appearance records and their placement were inferred from sample documents. Other writers and versions may use different layouts.

Run `node --test tests/solidworks-*.test.mjs` from the repository root to exercise the reader with synthetic archives and check the rendering adapter.
