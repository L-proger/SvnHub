// Each strip of N vertices has a marker followed by 2N-3 edge IDs.
// For vertices A B C D E the entries are 1, AB, AC, BC, BD, CD, CE, DE.
// Zero joins two triangles on the same face. A nonzero ID traces a model
// edge, including a tangent join where the adjacent normals agree.
function hasEdgeTable(view, face) {
    const { strips, edgeIds, edgeLengths } = face;
    if (edgeIds.count !== 2 * (face.positions.count - strips.count)) return false;
    let cursor = edgeIds.start;
    for (let i = 0; i < strips.count; i++) {
        const size = view.getUint32(strips.start + i * 4, true);
        const count = view.getUint32(edgeLengths.start + i * 4, true);
        if (count !== 2 * size - 2 || view.getUint32(cursor, true) !== 1) return false;
        cursor += count * 4;
    }
    return true;
}

// A directed triangle side is an offset into the final, material-grouped
// index buffer. Its endpoint wraps at the end of the triangle.
function nextCorner(side) {
    return side % 3 === 2 ? side - 2 : side + 1;
}

// Perspective projection. Only a change in facing across an internal side
// can put that side on the silhouette. The depth buffer handles occlusion.
export function writeSilhouette(positions, indices, adjacency, eye, facing, output, visible) {
    for (let i = 0; i < indices.length; i += 3) {
        const a = indices[i] * 3, b = indices[i + 1] * 3, c = indices[i + 2] * 3;
        const x = positions[a], y = positions[a + 1], z = positions[a + 2];
        const bx = positions[b] - x, by = positions[b + 1] - y, bz = positions[b + 2] - z;
        const cx = positions[c] - x, cy = positions[c + 1] - y, cz = positions[c + 2] - z;
        facing[i / 3] = (by * cz - bz * cy) * (eye.x - x) +
            (bz * cx - bx * cz) * (eye.y - y) + (bx * cy - by * cx) * (eye.z - z) > 0;
    }
    let count = 0;
    for (let i = 0; i < adjacency.length; i += 2) {
        const side = adjacency[i], twin = adjacency[i + 1];
        if (facing[Math.floor(side / 3)] === facing[Math.floor(twin / 3)]) continue;
        if (visible && !visible[indices[side]]) continue;
        output[count++] = indices[side];
        output[count++] = indices[nextCorner(side)];
    }
    return count;
}

export function readEdges(view, tables, positions, indices) {
    // At most one slot per triangle side. Store model sides from the start
    // and pairs of adjacent sides from the end of the same scratch buffer.
    const sides = new Uint32Array(indices.length);
    let count = 0, pairs = sides.length;
    const owners = new Map(), pending = [];
    let body;

    function comparePoints(i, j) {
        const a = indices[i] * 3, b = indices[j] * 3;
        return positions[a] - positions[b] || positions[a + 1] - positions[b + 1] ||
            positions[a + 2] - positions[b + 2];
    }

    // Sort strip breaks by the two endpoints in canonical order. This
    // places twins next to one another without rounding or merging points.
    function compareSides(a, b) {
        const c = nextCorner(a), d = nextCorner(b);
        const forwardA = comparePoints(a, c) < 0, forwardB = comparePoints(b, d) < 0;
        return comparePoints(forwardA ? a : c, forwardB ? b : d) ||
            comparePoints(forwardA ? c : a, forwardB ? d : b);
    }

    function boundary(face, id, side) {
        if (id) {
            // A curve may span many strips. Take all its segments from
            // one incident face, even if the other uses different samples.
            if (!owners.has(id)) owners.set(id, face);
            if (owners.get(id) === face) sides[count++] = side;
        } else pending.push(side);
    }

    for (const face of tables) {
        if (!face.matrix || !hasEdgeTable(view, face)) continue;
        if (face.body == null || face.body !== body) owners.clear();
        body = face.body;
        pending.length = 0;
        let triangle = face.index, cursor = face.edgeIds.start;
        for (let i = 0; i < face.strips.count; i++) {
            const size = view.getUint32(face.strips.start + i * 4, true);
            boundary(face, view.getUint32(cursor + 4, true), triangle);
            cursor += 8;
            for (let j = 2; j < size; j++, triangle += 3, cursor += 8) {
                // Odd triangles swap their first two vertices when unrolled.
                const odd = j & 1;
                boundary(face, view.getUint32(cursor, true), triangle + 2 - odd);
                const lastSide = triangle + 1 + odd;
                if (j === size - 1) boundary(face, view.getUint32(cursor + 4, true), lastSide);
                else {
                    // The shared diagonal inside a strip has a known twin.
                    sides[--pairs] = lastSide;
                    sides[--pairs] = triangle + 3;
                }
            }
        }
        // Join only oppositely oriented segments within the current face.
        pending.sort(compareSides);
        for (let i = 1; i < pending.length; i++) {
            const a = pending[i - 1], b = pending[i];
            if (comparePoints(a, nextCorner(b)) || comparePoints(b, nextCorner(a))) continue;
            sides[--pairs] = a;
            sides[--pairs] = b;
            i++;
        }
    }
    const edges = new Uint32Array(2 * count);
    for (let i = 0; i < count; i++) {
        edges[2 * i] = indices[sides[i]];
        edges[2 * i + 1] = indices[nextCorner(sides[i])];
    }
    return { edges, adjacency: sides.slice(pairs) };
}
