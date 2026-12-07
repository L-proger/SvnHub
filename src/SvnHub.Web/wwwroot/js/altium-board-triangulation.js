import { forEachProfileCurveEdge } from './altium-board-profile.js';
import { ShapeUtils, Vector2 } from '../lib/three/three.core.min.js';
import { maskShoulderWidthMm, maskEdgeWeight, maskDrop, maskDropSlope } from './altium-mask-relief.js';

// Flatten curves after expanding strokes and mapping them to board coordinates.
// A chord tolerance of 0.001 mm also keeps lettering independent of the camera.
function flatten(path, arcs, steps) {
    const rings = [];
    const curvedRings = new Set();
    let ring, start;
    for (const [verb, ...p] of path.toCmds()) {
        if (verb === 0) {
            ring = [[p[0], p[1]]];
            rings.push(ring);
        } else if (verb === 1) {
            ring.push(p);
        } else if (verb !== 5) {
            curvedRings.add(ring);
            start = ring.at(-1);
            const end = verb === 4 ? p.slice(4, 6) : p.slice(2, 4);
            function at(t) {
                const u = 1 - t;
                if (verb === 4)
                    return [0, 1].map(
                        (i) =>
                            u * u * u * start[i] +
                            3 * u * u * t * p[i] +
                            3 * u * t * t * p[2 + i] +
                            t * t * t * end[i]
                    );
                const w = verb === 3 ? p[4] : 1;
                return [0, 1].map(
                    (i) =>
                        (u * u * start[i] + 2 * u * t * w * p[i] + t * t * end[i]) / (u * u + 2 * u * t * w + t * t)
                );
            }
            // The stroke expander also emits Beziers for round ends and joins.
            // Keep their tangents on the same chords used by the polygon mesh.
            function normalAt(t) {
                const u = 1 - t;
                const derivative = i => {
                    if (verb === 4) return u * u * (p[i] - start[i]) +
                        2 * u * t * (p[2 + i] - p[i]) + t * t * (end[i] - p[2 + i]);
                    const w = verb === 3 ? p[4] : 1;
                    return u * u * w * (p[i] - start[i]) + u * t * (end[i] - start[i]) + t * t * w * (end[i] - p[i]);
                };
                const dx = derivative(0), dy = derivative(1), length = Math.hypot(dx, dy);
                return [dy / length, -dx / length];
            }
            function subdivide(a, b, pa, pb, depth) {
                const mid = (a + b) / 2,
                    pm = at(mid);
                // Test both halves as well to catch the inflection of an S-shaped cubic.
                const error = (t) => {
                    const v = at(a + (b - a) * t);
                    return Math.hypot(v[0] - (pa[0] + (pb[0] - pa[0]) * t), v[1] - (pa[1] + (pb[1] - pa[1]) * t));
                };
                if (depth < 16 && Math.max(error(0.25), error(0.5), error(0.75)) > 0.001) {
                    subdivide(a, mid, pa, pm, depth + 1);
                    subdivide(mid, b, pm, pb, depth + 1);
                } else {
                    ring.push(pb);
                    if (arcs) arcs.add(pa, pb, normalAt(a), normalAt(b));
                }
            }
            subdivide(0, 1, start, end, 0);
        }
    }
    return rings
        .map((points, index) => {
            const unique = points.filter(([x, y], i) => {
                const previous = points[(i + points.length - 1) % points.length];
                return x !== previous[0] || y !== previous[1];
            });
            if (arcs && steps?.[index]) arcs.addQuarters(points, steps[index]);
            else if (arcs && !curvedRings.has(points)) arcs.addSampledQuadratics(unique);
            return unique;
        })
        .filter((points) => points.length >= 3);
}

// Preserve the tangent of the source arc on any part of a chord surviving
// polygon booleans. Clipping can reverse the edge or introduce new endpoints.
const clipTolerance = 0.00002; // endpoint rounding at the 10 nm clipping grid
class WallArcs {
    cells = new Map();

    // Altium copper regions can contain just the equally spaced parameter
    // samples of a quadratic. Consecutive chords then have a constant second
    // difference in position. Recover the derivative on those original edges,
    // before a boolean operation can split one or introduce a real corner.
    addSampledQuadratics(ring) {
        const count = ring.length;
        if (count < 5) return;
        const windows = [];
        for (let i = 0; i < count; i++) {
            const a = ring[i], b = ring[(i + 1) % count], c = ring[(i + 2) % count], d = ring[(i + 3) % count];
            const dx = b[0] - a[0], dy = b[1] - a[1];
            const ax = c[0] - b[0] - dx, ay = c[1] - b[1] - dy;
            // The third difference combines rounded coordinates with weights
            // -1, 3, -3, 1. Allow for rounding of the input samples.
            const tolerance = 8 * clipTolerance;
            if (Math.abs(d[0] - c[0] - (dx + 2 * ax)) > tolerance ||
                Math.abs(d[1] - c[1] - (dy + 2 * ay)) > tolerance ||
                Math.abs(dx * ay - dy * ax) <= tolerance * Math.hypot(dx, dy)) continue;
            windows[i] = true;
        }
        if (!windows.length) return;
        const normal = (dx, dy) => {
            const length = Math.hypot(dx, dy);
            return [dy / length, -dx / length];
        };
        for (let i = 0; i < count; i++) {
            const prev = (i + count - 1) % count, prev2 = (i + count - 2) % count;
            if (!windows[i] && !windows[prev] && !windows[prev2]) continue;
            const p = ring[prev], a = ring[i], b = ring[(i + 1) % count], c = ring[(i + 2) % count];
            // Central differences give the exact derivative of a quadratic,
            // shared at both ends of a joint. Use a one-sided derivative at
            // the ends of a run so a corner outside it stays sharp.
            const start = windows[prev] || windows[prev2]
                ? normal(b[0] - p[0], b[1] - p[1])
                : normal(4 * b[0] - 3 * a[0] - c[0], 4 * b[1] - 3 * a[1] - c[1]);
            const end = windows[i] || windows[prev]
                ? normal(c[0] - a[0], c[1] - a[1])
                : normal(3 * b[0] - 4 * a[0] + p[0], 3 * b[1] - 4 * a[1] + p[1]);
            this.add(a, b, start, end);
        }
    }

    addQuarters(ring, steps) {
        const stride = ring.length / 4;
        if (steps < 2 || (stride !== steps && stride !== steps + 1)) return;
        const sample = Math.floor(steps / 2), angle = Math.PI * sample / (2 * steps);
        const cos = Math.cos(angle), sin = Math.sin(angle);
        for (let quarter = 0; quarter < 4; quarter++) {
            const point = j => ring[(quarter * stride + j) % ring.length];
            const a = point(0), b = point(steps), mid = point(sample);
            // A quarter is C + U*cos(t) + V*sin(t), also after an affine
            // transform. One interior sample and the endpoints determine both axes.
            const center = a.map((v, k) => (cos * v + sin * b[k] - mid[k]) / (cos + sin - 1));
            const normal = j => {
                const angle = Math.PI * j / (2 * steps);
                const tangent = a.map((v, k) => (b[k] - center[k]) * Math.cos(angle) - (v - center[k]) * Math.sin(angle));
                const length = Math.hypot(...tangent);
                return [tangent[1] / length, -tangent[0] / length];
            };
            let n = normal(0);
            for (let j = 0; j < steps; j++) {
                const next = normal(j + 1);
                this.add(point(j), point(j + 1), n, next);
                n = next;
            }
        }
    }

    add([x, y], [a, b], start, end) {
        const dx = a - x, dy = b - y, length = Math.hypot(dx, dy);
        if (!length || !Number.isFinite(start[0] + start[1] + end[0] + end[1])) return;
        const edge = { x, y, dx, dy, length, start, end };
        const tol = clipTolerance;
        for (let i = Math.floor(Math.min(x, a) - tol); i <= Math.floor(Math.max(x, a) + tol); i++)
            for (let j = Math.floor(Math.min(y, b) - tol); j <= Math.floor(Math.max(y, b) + tol); j++) {
                const key = i + ',' + j;
                if (!this.cells.has(key)) this.cells.set(key, []);
                this.cells.get(key).push(edge);
            }
    }

    forEdge(x, y, a, b, nx, ny) {
        const cell = this.cells.get(Math.floor((x + a) / 2) + ',' + Math.floor((y + b) / 2));
        if (!cell) return;
        for (const e of cell) {
            const project = (px, py) => {
                const t = Math.max(0, Math.min(1, ((px - e.x) * e.dx + (py - e.y) * e.dy) / (e.length * e.length)));
                return Math.hypot(e.x + t * e.dx - px, e.y + t * e.dy - py) <= clipTolerance ? t : -1;
            };
            const u = project(x, y);
            if (u < 0) continue;
            const v = project(a, b);
            if (v < 0) continue;
            const sign = nx * e.start[0] + ny * e.start[1] >= 0 ? 1 : -1;
            const normal = t => {
                const x = (1 - t) * e.start[0] + t * e.end[0], y = (1 - t) * e.start[1] + t * e.end[1];
                const scale = sign / Math.hypot(x, y);
                return [x * scale, y * scale];
            };
            return [normal(u), normal(v)];
        }
    }
}

function edgeDistance(rings, radius, normalsForEdge) {
    // Only the narrow shoulder on either side of the copper edge queries this grid.
    const cells = new Map(),
        size = Math.max(0.5, 4 * radius);
    for (const ring of rings)
        for (let i = 0; i < ring.length; i++) {
            const [x, y] = ring[i],
                [a, b] = ring[(i + 1) % ring.length];
            const dx = a - x,
                dy = b - y,
                length2 = dx * dx + dy * dy;
            if (!length2) continue;
            const normals = normalsForEdge(x, y, a, b, dy, -dx);
            const segment = { x, y, dx, dy, length2, normals };
            const steps = Math.ceil(Math.max(Math.abs(dx), Math.abs(dy)) / size) || 1;
            for (let j = 0; j < steps; j++) {
                const x1 = x + (dx * j) / steps,
                    x2 = x + (dx * (j + 1)) / steps,
                    y1 = y + (dy * j) / steps,
                    y2 = y + (dy * (j + 1)) / steps;
                for (
                    let h = Math.floor((Math.min(x1, x2) - radius) / size);
                    h <= Math.floor((Math.max(x1, x2) + radius) / size);
                    h++
                )
                    for (
                        let k = Math.floor((Math.min(y1, y2) - radius) / size);
                        k <= Math.floor((Math.max(y1, y2) + radius) / size);
                        k++
                    ) {
                        const key = h + ',' + k;
                        if (!cells.has(key)) cells.set(key, []);
                        cells.get(key).push(segment);
                    }
            }
        }
    return (x, y, side) => {
        let best = radius * radius,
            vx = 0,
            vy = 0, segment, parameter;
        for (const s of cells.get(Math.floor(x / size) + ',' + Math.floor(y / size)) ?? []) {
            const t = Math.max(0, Math.min(1, ((x - s.x) * s.dx + (y - s.y) * s.dy) / s.length2));
            const dx = x - s.x - t * s.dx,
                dy = y - s.y - t * s.dy,
                d = dx * dx + dy * dy;
            // At a shared endpoint the curved edge carries its exact tangent.
            if (d < best || (d === best && s.normals && !segment?.normals)) {
                best = d;
                vx = dx;
                vy = dy;
                segment = s;
                parameter = t;
            }
        }
        const distance = Math.sqrt(best);
        if (segment?.normals) {
            const [a, b] = segment.normals;
            const nx = a[0] + parameter * (b[0] - a[0]), ny = a[1] + parameter * (b[1] - a[1]);
            const length = Math.hypot(nx, ny);
            return [distance, nx / length, ny / length];
        }
        if (segment && distance <= clipTolerance) {
            const length = Math.sqrt(segment.length2);
            return [distance, segment.dy / length, -segment.dx / length];
        }
        return [distance, side * vx / distance, side * vy / distance];
    };
}

// Ear clipping can bridge a bend with a chord between two vertices of the
// same rim. Prefer a diagonal connecting opposite rims, then the shorter
// diagonal. Each accepted swap improves one of these criteria without
// worsening the higher priority one, so the worklist converges.
// Only shared edges can flip, so openings, islands and printed boundaries stay fixed.
function connectShoulderRims(triangles, points, upperRim) {
    if (triangles.length < 2) return;
    const edges = new Map(), pending = [];
    const key = (a, b) => a * points.length + b;
    function register(i) {
        const [a, b, c] = triangles[i];
        edges.set(key(a, b), i);
        edges.set(key(b, c), i);
        edges.set(key(c, a), i);
        pending.push(i);
    }
    const cross = (a, b, c) => (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
    for (let i = 0; i < triangles.length; i++) register(i);
    while (pending.length) {
        const i = pending.pop(), triangle = triangles[i];
        for (let side = 0; side < 3; side++) {
            const a = triangle[side], b = triangle[(side + 1) % 3], c = triangle[(side + 2) % 3];
            const j = edges.get(key(b, a));
            if (j === undefined) continue;
            const other = triangles[j], d = other[(other.indexOf(a) + 1) % 3];
            const across = upperRim[a] !== upperRim[b], newAcross = upperRim[c] !== upperRim[d];
            if (across && !newAcross) continue;
            if (across === newAcross && points[c].distanceToSquared(points[d]) >= points[a].distanceToSquared(points[b])) continue;
            if (cross(points[c], points[d], points[b]) <= 0 || cross(points[d], points[c], points[a]) <= 0) continue;
            edges.delete(key(a, b));
            edges.delete(key(b, a));
            triangles[i] = [c, d, b];
            triangles[j] = [d, c, a];
            register(i);
            register(j);
            break;
        }
    }
}

export function triangulateBoardSide(PathKit, Clipper, { layer, bores }) {
    // The same drill cuts the laminate and both external layers. Carry its
    // barrel normals onto the parts of its boundary that survive clipping.
    const cutArcs = new WallArcs();
    forEachProfileCurveEdge(layer.profile, layer.profileCurves, (a, b, start, end) => cutArcs.add(a, b, start, end));
    for (const { ring, normals } of bores) {
        if (!normals) continue;
        for (let i = 0; i < ring.length; i++) {
            const j = (i + 1) % ring.length;
            cutArcs.add(ring[i], ring[j], normals.subarray(2 * i, 2 * i + 2), normals.subarray(2 * j, 2 * j + 2));
        }
    }
    let owned = new Set();
    function keep(path) {
        if (!path) throw new Error('Could not resolve board contours.');
        owned.add(path);
        return path;
    }
    // A boolean operation may return a borrowed input when there is nothing to
    // clip. Only a newly allocated result escapes a temporary scope.
    function withTemporaryPaths(build) {
        const parent = owned;
        owned = new Set();
        try {
            const result = build();
            if (owned.delete(result)) parent.add(result);
            return result;
        } finally {
            for (const path of owned) path.delete();
            owned = parent;
        }
    }
    const precision = 5; // 10 nm boolean grid in millimetres, well below the curve tolerance.
    const empty = keep(new Clipper.PathsD());
    const op = (a, b, type) => keep(Clipper.BooleanOpD(type, Clipper.FillRule.NonZero, a, b, precision));
    const intersect = (a, b) => a.size() && b.size() ? op(a, b, Clipper.ClipType.Intersection) : empty;
    const minus = (a, b) => a.size() && b.size() ? op(a, b, Clipper.ClipType.Difference) : a;
    const unite = (a, b) => op(a, b, Clipper.ClipType.Union);
    function release(path) {
        if (path !== empty && owned.delete(path)) path.delete();
    }
    function addRing(paths, ring) {
        const path = Clipper.MakePathD(ring.flat());
        try {
            paths.push_back(path);
        } finally {
            path.delete();
        }
    }
    function addFilled(paths, rings, fillRule) {
        const normalized = Clipper.BooleanOpD(Clipper.ClipType.Union, fillRule, rings, empty, precision);
        try {
            for (let i = 0; i < normalized.size(); i++) {
                const path = normalized.get(i);
                paths.push_back(path);
                path.delete();
            }
        } finally {
            normalized.delete();
        }
    }
    function addEvenOddContours(paths, contours) {
        const rings = new Clipper.PathsD();
        try {
            for (const contour of contours) addRing(rings, contour);
            addFilled(paths, rings, Clipper.FillRule.EvenOdd);
        } finally {
            rings.delete();
        }
    }
    function contours(paths, minimum = 3) {
        const rings = [];
        for (let i = 0; i < paths.size(); i++) {
            const path = paths.get(i),
                values = path.view(),
                ring = [];
            for (let j = 0; j < values.length; j += 3) ring.push([values[j], values[j + 1]]);
            path.delete();
            if (ring.length >= minimum) rings.push(ring);
        }
        return rings;
    }
    // Resolve the SVG fill rule of each primitive before combining its rings.
    // Batch consecutive paints of the same polarity, retaining knockout order.
    function region(records, arcs) {
        let out = empty,
            subtract = false;
        const batch = new Clipper.PathsD();
        function flush() {
            if (batch.size()) {
                const previous = out;
                out = subtract ? minus(out, batch) : unite(out, batch);
                if (out !== previous) release(previous);
            }
            batch.clear();
        }
        try {
            for (const r of records) {
                if (!!r.subtract !== subtract) {
                    flush();
                    subtract = !!r.subtract;
                }
                const path = PathKit.FromSVGString(r.path);
                if (!path) throw new Error('Invalid board vector path.');
                const rings = new Clipper.PathsD();
                try {
                    if (
                        r.stroke &&
                        !path.stroke({
                            width: r.stroke,
                            cap: r.round ? PathKit.StrokeCap.ROUND : PathKit.StrokeCap.BUTT,
                            join: PathKit.StrokeJoin.ROUND
                        })
                    )
                        throw new Error('Could not expand board stroke.');
                    if (r.transform) path.transform(...r.transform);
                    for (const ring of flatten(path, arcs, r.arcSteps)) addRing(rings, ring);
                    addFilled(batch, rings, r.evenOdd ? Clipper.FillRule.EvenOdd : Clipper.FillRule.NonZero);
                } finally {
                    path.delete();
                    rings.delete();
                }
            }
            flush();
            return out;
        } finally {
            batch.delete();
        }
    }
    function drillPaths() {
        const holes = keep(new Clipper.PathsD()), caps = keep(new Clipper.PathsD());
        for (const { ring, cap } of bores) {
            const hole = Clipper.MakePathD(ring.flat());
            try {
                // Round and square drills may have opposite windings. Each removes
                // material, including where two drills overlap.
                if (!Clipper.IsPositiveD(hole)) Clipper.ReversePathD(hole);
                holes.push_back(hole);
                if (cap?.length === 1 && cap[0] === ring) {
                    caps.push_back(hole);
                } else if (cap?.length) {
                    addEvenOddContours(caps, cap);
                }
            } finally {
                hole.delete();
            }
        }
        return { holes, caps };
    }
    const batches = new Map();
    function batch(name) {
        if (!batches.has(name)) batches.set(name, { name, positions: [], normals: [], indices: [], shoulder: name === 'mask' ? [] : null });
        return batches.get(name);
    }
    const flat = (z) => () => [z, 0, 0, 1];
    function face(path, name, profile, bandMidHeight) {
        const mesh = batch(name);
        if (!path.size()) return;
        // Region booleans can leave contours touching at a vertex. Triangulate
        // each filled island and its holes directly from Clipper's topology.
        const tree = new Clipper.PolyPathD();
        function pointsOf(node) {
            const polygon = node.polygon(), values = polygon.view(), points = [];
            for (let i = 0; i < values.length; i += 3) points.push(new Vector2(values[i], values[i + 1]));
            polygon.delete();
            return points;
        }
        function island(node) {
            const points = [pointsOf(node)];
            for (let i = 0; i < node.count(); i++) {
                const hole = node.child(i);
                points.push(pointsOf(hole));
                for (let j = 0; j < hole.count(); j++) island(hole.child(j));
            }
            const triangles = ShapeUtils.triangulateShape(points[0], points.slice(1));
            const offset = mesh.positions.length / 3;
            const upperRim = bandMidHeight === undefined ? null : [];
            for (const contour of points)
                for (const { x, y } of contour) {
                    const [z, nx, ny, nz, dx = 0, dy = 0, t = -1] = profile(x, y);
                    mesh.positions.push(x, y, z);
                    mesh.normals.push(nx, ny, nz);
                    if (mesh.shoulder) mesh.shoulder.push(
                        Math.round(dx * 32767), Math.round(dy * 32767), Math.round(t * 32767));
                    if (upperRim) upperRim.push(z > bandMidHeight);
                }
            if (upperRim) connectShoulderRims(triangles, points.flat(), upperRim);
            for (const [a, b, c] of triangles) mesh.indices.push(offset + a, offset + b, offset + c);
        }
        try {
            Clipper.BooleanOpOutD(Clipper.ClipType.Union, Clipper.FillRule.NonZero, path, empty, tree, precision);
            for (let i = 0; i < tree.count(); i++) island(tree.child(i));
        } finally {
            tree.delete();
        }
    }
    function wallStrips(lines, name, profile, baseZ, arcs) {
        const mesh = batch(name);
        for (const line of lines) {
            for (let i = 1; i < line.length; i++) {
                const [x, y] = line[i - 1],
                    [a, b] = line[i];
                const length = Math.hypot(a - x, b - y);
                if (!length) continue;
                const z = profile(x, y)[0],
                    h = profile(a, b)[0];
                const n = mesh.positions.length / 3;
                mesh.positions.push(x, y, baseZ, a, b, baseZ, a, b, h, x, y, z);
                const nx = (b - y) / length, ny = (x - a) / length;
                const [start, end] = cutArcs.forEdge(x, y, a, b, nx, ny)
                    ?? arcs.forEdge(x, y, a, b, nx, ny) ?? [[nx, ny], [nx, ny]];
                mesh.normals.push(...start, 0, ...end, 0, ...end, 0, ...start, 0);
                // The vertical cut face keeps its wall normal.
                if (mesh.shoulder) {
                    for (let vertex = 0; vertex < 4; vertex++) mesh.shoulder.push(0, 0, -32767);
                }
                mesh.indices.push(n, n + 1, n + 2, n, n + 2, n + 3);
            }
        }
    }

    // Clipper orients outer contours counterclockwise and holes clockwise. Cut
    // the sheet's perimeter at the same shoulder stations as its top face.
    // Clipping open lines also avoids building walls along internal partitions.
    function boundary(rings) {
        return rings.map((ring) => [...ring, ring[0]]);
    }
    function clipLines(lines, area, type) {
        const clip = new Clipper.ClipperD(precision);
        const output = keep(new Clipper.PathsD());
        const closed = new Clipper.PathsD();
        try {
            clip.AddOpenSubject(lines);
            clip.AddClip(area);
            if (!clip.ExecutePath(type, Clipper.FillRule.NonZero, closed, output))
                throw new Error('Could not clip the mask edge.');
            return output;
        } finally {
            clip.delete();
            closed.delete();
        }
    }
    try {
        const { holes, caps } = drillPaths();
        const board = withTemporaryPaths(() => {
            if (layer.profile) {
                const profile = keep(new Clipper.PathsD());
                addEvenOddContours(profile, layer.profile);
                return profile;
            }
            return minus(region(layer.board), region(layer.cutouts));
        });
        const solid = minus(board, holes);
        // A tent closes only the part of its bore inside the finished profile.
        const sheet = caps.size() ? withTemporaryPaths(() => minus(board, minus(holes, caps))) : solid;
        if (board !== solid && board !== sheet) release(board);
        release(holes);
        release(caps);
        const copperArcs = new WallArcs(), openingArcs = new WallArcs();
        const copper = withTemporaryPaths(() => intersect(region(layer.copper, copperArcs), solid));
        const copperMm = layer.copperMm,
            maskMm = layer.maskMm;
        const mask = withTemporaryPaths(() => intersect(minus(region(layer.mask), region(layer.openings, openingArcs)), sheet));
        const silk = withTemporaryPaths(() => intersect(region(layer.silk), sheet));
        if (sheet !== solid) release(sheet);
        // Each material can be hidden independently. Ink follows the same
        // height bands as the supporting surface, which stays continuous.
        function printedFace(area, name, profile, ink, bandMidHeight) {
            face(area, name, profile, bandMidHeight);
            face(intersect(area, ink), 'silk', profile, bandMidHeight);
        }
        withTemporaryPaths(() => {
            const inkInOpenings = minus(silk, mask);
            face(solid, 'core', flat(0));
            face(minus(inkInOpenings, copper), 'silk', flat(0));
            printedFace(copper, 'copper', flat(copperMm), inkInOpenings);
        });
        release(solid);
        const copperRings = contours(copper);
        wallStrips(boundary(copperRings), 'copper', flat(copperMm), 0, copperArcs);

        // A continuous mask sheet over the union of the copper, including its
        // tented drill depressions. Model the unknown cured shoulder by a smooth
        // profile with equal lateral reach on both sides of the artwork edge.
        const width = maskShoulderWidthMm;
        const weight = maskEdgeWeight(copperMm, maskMm);
        const nearest = edgeDistance(copperRings, width / 2 + 0.002, (x, y, a, b, nx, ny) =>
            cutArcs.forEdge(x, y, a, b, nx, ny) ?? copperArcs.forEdge(x, y, a, b, nx, ny));
        const shoulderHeight = t => maskMm + copperMm * (1 - maskDrop(t, weight));
        const slope = side => (x, y) => {
            const [d, dx, dy] = nearest(x, y, side);
            const t = Math.max(0, Math.min(1, 0.5 + side * d / width));
            const gradient = copperMm * maskDropSlope(t, weight) / width;
            const nx = gradient * dx,
                ny = gradient * dy,
                length = Math.hypot(nx, ny, 1);
            return [shoulderHeight(t), nx / length, ny / length, 1 / length, dx, dy, t];
        };
        const offsetCopper = distance => keep(Clipper.InflatePathsD(
            copper, distance, Clipper.JoinType.Round, Clipper.EndType.Polygon, 2, precision, 0.001));
        const plateau = offsetCopper(-width / 2);
        withTemporaryPaths(() => printedFace(intersect(mask, plateau), 'mask', flat(maskMm + copperMm), silk));
        let edges = keep(new Clipper.PathsD());
        for (const line of boundary(contours(mask))) addRing(edges, line);
        function cutEdge(area, profile, baseZ) {
            const previousEdges = edges;
            withTemporaryPaths(() => {
                const inside = clipLines(edges, area, Clipper.ClipType.Intersection);
                wallStrips(contours(inside, 2), 'mask', profile, baseZ, openingArcs);
            });
            edges = clipLines(edges, area, Clipper.ClipType.Difference);
            release(previousEdges);
        }
        cutEdge(plateau, flat(maskMm + copperMm), copperMm);
        let previous = plateau;
        let previousHeight = maskMm + copperMm;
        // Split exactly at the metal edge so interpolation can never cut
        // through the copper, even when erosion removes a narrow plateau.
        for (const fraction of [0.25, 0.5, 0.75, 1]) {
            const overCopper = fraction <= 0.5;
            const expanded = fraction === 0.5 ? copper : offsetCopper((fraction - 0.5) * width);
            const profile = slope(overCopper ? -1 : 1);
            const height = shoulderHeight(fraction);
            withTemporaryPaths(() =>
                printedFace(intersect(mask, minus(expanded, previous)), 'mask', profile, silk, (previousHeight + height) / 2));
            cutEdge(expanded, profile, overCopper ? copperMm : 0);
            if (previous !== copper) release(previous);
            previous = expanded;
            previousHeight = height;
        }
        withTemporaryPaths(() => printedFace(minus(mask, previous), 'mask', flat(maskMm), silk));
        wallStrips(contours(edges, 2), 'mask', flat(maskMm), 0, openingArcs);
    } finally {
        for (const path of owned) path.delete();
    }
    return [...batches.values()]
        .filter((b) => b.indices.length)
        .map((b) => ({
            name: b.name,
            positions: new Float32Array(b.positions),
            normals: new Float32Array(b.normals),
            indices: new Uint32Array(b.indices),
            shoulder: b.shoulder && new Int16Array(b.shoulder)
        }));
}
