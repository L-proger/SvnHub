import { assignAppearances } from './appearances.js';
import { readEdges } from './edges.js';

// Saved SOLIDWORKS DisplayLists, see https://github.com/XRTC5/sldprt-export.
// Fields are little endian and not necessarily aligned. Each mesh has six
// counted arrays: strip lengths, positions, normals, edge IDs, their strip
// lengths and a byte of flags per edge entry.
const layout = [[4, 8], [12, 100], [12, 100], [4, 8], [4, 8], [1, 8]];
const utf16 = new TextDecoder('utf-16le');
const identity = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1];

function readTable(view, offset) {
    const arrays = [];
    for (const [size, kind] of layout) {
        if (offset + 16 > view.byteLength || view.getUint32(offset, true) !== size ||
            view.getUint32(offset + 4, true) !== kind || view.getUint32(offset + 8, true) !== 2) return null;
        const count = view.getUint32(offset + 12, true);
        arrays.push({ start: offset + 16, count });
        offset += 16 + count * size;
    }
    const [strips, positions, normals, edgeIds, edgeLengths] = arrays;
    if (offset > view.byteLength || !strips.count || edgeLengths.count !== strips.count ||
        (normals.count && normals.count !== positions.count)) return null;
    let vertices = 0;
    for (let i = 0; i < strips.count; i++) {
        const length = view.getUint32(strips.start + i * 4, true);
        if (length < 3) return null;
        vertices += length;
    }
    if (vertices !== positions.count) return null;
    return { strips, positions, normals, edgeIds, edgeLengths, end: offset };
}

// An assembly instance begins with a length-prefixed UTF-16 instance path,
// e.g. Lens-1@Camera/Glass-2@Lens. Even nested placements are absolute.
// Rotation (optional), translation and uniform scale use double precision.
function readPlacement(bytes, view, offset) {
    if (bytes[offset + 1] !== 0xfe || bytes[offset + 2] !== 0xff) return null;
    let length = bytes[offset + 3];
    let start = offset + 4;
    if (length === 255) {
        length = view.getUint16(start, true);
        start += 2;
    }
    const end = start + 2 * length;
    const rotated = bytes[end];
    if (length > 4096 || (rotated !== 0 && rotated !== 1) ||
        end + (rotated ? 105 : 33) > bytes.length) return null;
    const path = utf16.decode(bytes.subarray(start, end));
    if (!/-\d+@/.test(path) || /[\x00-\x1f]/.test(path)) return null;

    const matrix = identity.slice();
    let cursor = end + 1;
    for (let i = rotated ? 0 : 9; i < 13; i++, cursor += 8) {
        matrix[i] = view.getFloat64(cursor, true);
    }
    if (!matrix.every(Number.isFinite) || matrix[12] <= 0) return null;
    return { matrix, path, end: cursor };
}

function isHidden(tree, path) {
    if (!tree) return false;
    let model = tree.root;
    for (const part of path.split('/')) {
        const instance = tree.models.get(model)?.get(part);
        if (!instance) return false;
        if (instance.hidden) return true;
        model = instance.model;
    }
    return false;
}

function writeVectors(view, array, matrix, output, vertex, isNormal) {
    const scale = isNormal ? 1 : matrix[12];
    for (let i = 0, offset = array.start; i < array.count; i++, offset += 12) {
        const x = view.getFloat32(offset, true);
        const y = view.getFloat32(offset + 4, true);
        const z = view.getFloat32(offset + 8, true);
        for (let axis = 0; axis < 3; axis++) {
            const rotated = x * matrix[axis] + y * matrix[axis + 3] + z * matrix[axis + 6];
            const value = Math.fround(rotated * scale + (isNormal ? 0 : matrix[axis + 9]));
            if (!Number.isFinite(value)) throw new Error('Invalid model coordinates.');
            output[(vertex + i) * 3 + axis] = value;
        }
    }
}

// One range of indices per distinct appearance, even when the same colour
// was serialized repeatedly. Neither positions nor normals need to be copied.
function groupFaces(tables) {
    const palette = new Map();
    const byReference = new Map();
    for (const table of tables) {
        if (!table.matrix) continue;
        const material = table.appearance ?? null;
        let group = byReference.get(material);
        if (!group) {
            const key = JSON.stringify(material);
            group = palette.get(key);
            if (!group) {
                if (palette.size >= 4096) throw new Error('Too many materials for preview.');
                group = { material, count: 0 };
                palette.set(key, group);
            }
            byReference.set(material, group);
        }
        table.group = group;
        group.count += (table.positions.count - 2 * table.strips.count) * 3;
    }
    const groups = [];
    let offset = 0;
    for (const group of palette.values()) {
        groups.push({ start: offset, count: group.count, material: group.material });
        group.index = offset;
        offset += group.count;
    }
    return groups;
}

export function decodeDisplayLists(bytes, assembly, tree) {
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    const tables = [], instances = [];
    let matrix = assembly ? null : identity;
    let hidden = false;
    let vertices = 0, triangles = 0, hasNormals = true;
    for (let offset = 0; offset + 96 <= bytes.length;) {
        if (assembly && bytes[offset] === 0xff) {
            const placement = readPlacement(bytes, view, offset);
            if (placement) {
                if (instances.length >= 150000) throw new Error('Too many assembly instances.');
                instances.push({ start: offset, end: placement.end, path: placement.path });
                matrix = placement.matrix;
                hidden = isHidden(tree, placement.path);
                offset = placement.end;
                continue;
            }
        }
        const table = bytes[offset] === 4 && readTable(view, offset);
        if (!table) {
            offset++;
            continue;
        }
        table.start = offset;
        table.instance = instances.length - 1;
        offset = table.end;
        if (tables.length >= 150000) throw new Error('Too many faces.');
        tables.push(table);
        if (hidden) continue;
        if (!matrix) throw new Error('Unsupported SOLIDWORKS assembly placement.');
        if (vertices + table.positions.count > 4000000)
            throw new Error('Saved geometry is too large for preview.');
        table.matrix = matrix;
        vertices += table.positions.count;
        triangles += table.positions.count - 2 * table.strips.count;
        hasNormals &&= table.normals.count > 0;
    }
    if (!triangles) throw new Error('No supported saved 3D mesh in this file.');

    const appearancesComplete = assignAppearances(bytes, tables, instances);
    const groups = groupFaces(tables);
    const positions = new Float32Array(vertices * 3);
    const normals = hasNormals ? new Float32Array(vertices * 3) : null;
    const indices = new Uint32Array(triangles * 3);
    // Vertices retain file order even when triangles are batched by material.
    // Instances own all their bodies. Standalone parts can expose named bodies.
    const objects = [];
    let vertex = 0, previous;
    for (const table of tables) {
        if (!table.matrix) continue;
        const owner = assembly ? table.instance : appearancesComplete ? table.body : 0;
        if (owner !== previous) {
            objects.push(assembly
                ? { start: vertex, path: instances[owner].path }
                : { start: vertex, name: table.bodyName ?? '' });
            previous = owner;
        }
        let index = table.group.index;
        table.index = index;
        writeVectors(view, table.positions, table.matrix, positions, vertex, false);
        if (normals) writeVectors(view, table.normals, table.matrix, normals, vertex, true);
        for (let i = 0; i < table.strips.count; i++) {
            const length = view.getUint32(table.strips.start + i * 4, true);
            // Triangle strips alternate winding, restarting at every strip.
            for (let j = 2; j < length; j++) {
                indices[index++] = vertex + j - 2 + (j & 1);
                indices[index++] = vertex + j - 1 - (j & 1);
                indices[index++] = vertex + j;
            }
            vertex += length;
        }
        table.group.index = index;
    }
    const { edges, adjacency } = readEdges(view, tables, positions, indices);
    return { positions, normals, indices, groups, objects, appearancesComplete, edges, adjacency };
}
