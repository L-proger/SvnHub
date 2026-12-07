// Reuse this worker's OCCT instance for successive models from the assembly.
importScripts('../lib/online-3d-viewer/occt/occt-import-js.js');
const engine = occtimportjs({ locateFile: name => new URL('../lib/online-3d-viewer/occt/' + name, self.location).href });

// OCCT supplies the face colours and normals. Its mesh export omits STEP presentation
// properties, so recover the optical properties associated with each rendering colour.
function renderingStyles(text) {
    const styles = new Map();
    if (!/SURFACE_STYLE_RENDERING_WITH_PROPERTIES/i.test(text)) return styles;
    const entities = new Map();
    const records = /#(\d+)\s*=\s*(COLOUR_RGB|SURFACE_STYLE_RENDERING_WITH_PROPERTIES|SURFACE_STYLE_REFLECTANCE_AMBIENT(?:_DIFFUSE(?:_SPECULAR)?)?|SURFACE_STYLE_TRANSPARENT)\s*\(([^;]*)\)\s*;/gi;
    for (const [, id, type, args] of text.matchAll(records)) entities.set(id, { type: type.toUpperCase(), args });
    function color(entity) {
        if (entity?.type !== 'COLOUR_RGB') return null;
        const rgb = entity.args.split(',').slice(-3).map(Number);
        return rgb.length === 3 && rgb.every(Number.isFinite) ? rgb : null;
    }
    for (const { type, args } of entities.values()) {
        if (type !== 'SURFACE_STYLE_RENDERING_WITH_PROPERTIES') continue;
        const refs = [...args.matchAll(/#(\d+)/g)].map(m => entities.get(m[1]));
        const channels = color(refs[0]);
        if (!channels) continue;
        const style = {};
        for (const property of refs.slice(1)) {
            if (property?.type === 'SURFACE_STYLE_TRANSPARENT') {
                const transparency = Number(property.args);
                if (Number.isFinite(transparency)) style.opacity = 1 - transparency;
            }
            if (property?.type.startsWith('SURFACE_STYLE_REFLECTANCE_')) {
                const [ambient, diffuse, specular, exponent] = property.args.split(',').map(Number);
                if (Number.isFinite(ambient)) style.ambient = ambient;
                if (Number.isFinite(diffuse)) style.diffuse = diffuse;
                if (Number.isFinite(exponent) && exponent >= 0) style.roughness = (2 / (exponent + 2)) ** 0.25;
                if (Number.isFinite(specular)) style.specular = specular;
                const id = /#(\d+)\s*$/.exec(property.args)?.[1];
                const tint = color(entities.get(id));
                if (tint) style.specularColor = tint;
            }
        }
        const key = colorKey(channels);
        // Two distinct finishes of the same colour cannot be disambiguated by this OCCT export.
        if (styles.has(key) && JSON.stringify(styles.get(key)) !== JSON.stringify(style)) styles.set(key, null);
        else styles.set(key, style);
    }
    return styles;
}

function colorKey(rgb, linear = false) {
    // OCCT returns Quantity_Color channels in linear RGB. STEP COLOUR_RGB is sRGB.
    return rgb?.slice(0, 3).map(c => {
        if (linear) c = c <= 0.0031308 ? 12.92 * c : 1.055 * c ** (1 / 2.4) - 0.055;
        return Math.round(c * 255);
    }).join(',');
}

const angularDeflection = 0.35;

// OCCT computes vertex normals on each triangulated B-rep face in isolation.
// Reconcile the two copies of a smooth boundary within the same solid. Matching
// whole edges avoids smoothing shells or details that merely touch at one point.
function smoothFaceSeams(mesh, normals) {
    if (!normals || !mesh.brep_faces?.length) return;
    const positions = mesh.attributes.position.array;
    const indices = mesh.index.array;
    const vertexCount = positions.length / 3;
    const boundaries = new Map();
    const coordinates = new Map();
    function pointId(vertex) {
        if (coordinates.has(vertex)) return coordinates.get(vertex);
        // Match in double precision before converting positions to GPU floats (mm).
        const i = 3 * vertex;
        const key = [0, 1, 2].map(axis => Math.round(positions[i + axis] * 1e7)).join(',');
        coordinates.set(vertex, key);
        return key;
    }
    for (const face of mesh.brep_faces) {
        const edges = new Map();
        const first = 3 * face.first, end = 3 * (face.last + 1);
        const reference = 3 * indices[first];
        let planar = true;
        for (let i = first; i < end; i += 3) {
            for (let j = 0; j < 3; j++) {
                const a = indices[i + j], b = indices[i + (j + 1) % 3];
                for (let k = 0; planar && k < 3; k++)
                    planar = Math.abs(normals[3 * a + k] - normals[reference + k]) < 1e-5;
                const key = Math.min(a, b) * vertexCount + Math.max(a, b);
                if (!edges.delete(key)) edges.set(key, [a, b]);
            }
        }
        for (const [a, b] of edges.values()) {
            const pa = pointId(a), pb = pointId(b);
            if (pa === pb) continue;
            const key = pa < pb ? pa + '/' + pb : pb + '/' + pa;
            const edge = { a, b, planar };
            if (boundaries.has(key)) boundaries.get(key).push(edge);
            else boundaries.set(key, [edge]);
        }
    }
    const parents = new Map();
    function root(i) {
        while (parents.has(i) && parents.get(i) !== i) {
            const parent = parents.get(i);
            parents.set(i, parents.get(parent));
            i = parent;
        }
        return i;
    }
    function join(a, b) {
        const ra = root(a), rb = root(b);
        parents.set(ra, rb);
        if (!parents.has(rb)) parents.set(rb, rb);
    }
    function dot(a, b) {
        return normals[a * 3] * normals[b * 3] + normals[a * 3 + 1] * normals[b * 3 + 1] + normals[a * 3 + 2] * normals[b * 3 + 2];
    }
    const smoothLimit = Math.cos(angularDeflection);
    const planeVertices = new Set();
    for (const edges of boundaries.values()) {
        if (edges.length !== 2) continue;
        const [left, right] = edges;
        if ((left.planar && right.planar) || pointId(left.a) !== pointId(right.b)) continue;
        if (dot(left.a, right.b) < smoothLimit || dot(left.b, right.a) < smoothLimit) continue;
        join(left.a, right.b);
        join(left.b, right.a);
        for (const edge of edges) if (edge.planar) {
            planeVertices.add(edge.a);
            planeVertices.add(edge.b);
        }
    }
    const sums = new Map();
    for (const vertex of parents.keys()) {
        const id = root(vertex);
        if (!sums.has(id)) sums.set(id, { xyz: [0, 0, 0], planar: false });
        const sum = sums.get(id);
        // The plane gives the exact normal at a tangent join with a fillet.
        if (planeVertices.has(vertex) && !sum.planar) {
            sum.xyz.fill(0);
            sum.planar = true;
        }
        if (!sum.planar || planeVertices.has(vertex))
            for (let k = 0; k < 3; k++) sum.xyz[k] += normals[3 * vertex + k];
    }
    for (const { xyz } of sums.values()) {
        const length = Math.hypot(...xyz);
        if (length) for (let k = 0; k < 3; k++) xyz[k] /= length;
    }
    for (const vertex of parents.keys()) normals.set(sums.get(root(vertex)).xyz, 3 * vertex);
}

self.onmessage = async ({ data }) => {
    try {
        const stream = data.stream().pipeThrough(new DecompressionStream('deflate'));
        const bytes = new Uint8Array(await new Response(stream).arrayBuffer());
        const styles = renderingStyles(new TextDecoder().decode(bytes));
        const result = (await engine).ReadStepFile(bytes, { linearUnit: 'millimeter',
            linearDeflectionType: 'absolute_value', linearDeflection: 0.025, angularDeflection });
        if (!result.success || !result.meshes?.length) throw new Error('No STEP surfaces');
        const buffers = [];
        const meshes = result.meshes.map(mesh => {
            const positions = new Float32Array(mesh.attributes.position.array);
            const normals = mesh.attributes.normal ? new Float32Array(mesh.attributes.normal.array) : null;
            smoothFaceSeams(mesh, normals);
            const indices = new Uint32Array(mesh.index.array);
            buffers.push(positions.buffer, indices.buffer);
            if (normals) buffers.push(normals.buffer);
            const groups = [];
            function group(start, end, rgb) {
                if (end <= start) return;
                const key = colorKey(rgb, true);
                const previous = groups.at(-1);
                if (previous && previous.key === key && previous.start + previous.count === start) previous.count += end - start;
                else groups.push({ start, count: end - start, key, rgb, style: styles.get(key) });
            }
            let cursor = 0;
            for (const face of mesh.brep_faces || []) {
                group(cursor, face.first * 3, mesh.color);
                cursor = (face.last + 1) * 3;
                group(face.first * 3, cursor, face.color || mesh.color);
            }
            group(cursor, indices.length, mesh.color);
            return { positions, normals, indices, groups };
        });
        self.postMessage({ meshes }, buffers);
    } catch (error) {
        self.postMessage({ error: error.message || 'STEP import failed' });
    }
};
