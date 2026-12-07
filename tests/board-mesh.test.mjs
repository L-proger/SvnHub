import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import test from 'node:test';
import { triangulateBoardSide } from '../src/SvnHub.Web/wwwroot/js/altium-board-triangulation.js';
import { contourPicker, rulerContours } from '../src/SvnHub.Web/wwwroot/js/altium-board-ruler-contours.js';
import { maskDrop, maskDropSlope, maskEdgeWeight } from '../src/SvnHub.Web/wwwroot/js/altium-mask-relief.js';
import { filmOpticalDensity } from '../src/SvnHub.Web/wwwroot/js/altium-board-coating.js';
import { Color } from '../src/SvnHub.Web/wwwroot/lib/three/three.module.min.js';

const require = createRequire(import.meta.url);
async function load(path) {
    const base = '../src/SvnHub.Web/wwwroot/lib/' + path;
    return require(base + '.js')({ wasmBinary: await readFile(new URL(base + '.wasm', import.meta.url)) });
}
const [paths, polygons] = await Promise.all([load('pathkit/pathkit'), load('clipper2/clipper2z')]);

test('2D ruler snaps to finished pad/spoke junctions and the rim of a drill', () => {
    const square = [{ path: 'M-5 -5H5V5H-5Z' }];
    const pick = contourPicker(rulerContours(paths, polygons, {
        board: square, mask: square, opacity: .7, openings: [{ path: 'M-2 -2H2V2H-2Z' }],
        copper: [{ path: 'M-1 -1H1V1H-1Z' }, { path: 'M0 .2H3V.45H0Z' }],
        holes: [{ path: 'M-.5 0a.5 .5 0 1 0 1 0a.5 .5 0 1 0 -1 0Z' }], cutouts: [], recess: [], silk: []
    }));
    for (const [x, y] of [[1, .2], [1, .45], [2, .2]]) {
        const corner = pick(x + .01, y - .01, .05);
        assert.ok(corner.corner && Math.hypot(corner.x - x, corner.y - y) < .00001);
    }
    assert.equal(pick(0, .45, .02), null); // overlapped primitive inside the hole
    const rim = pick(.52, 0, .05);
    assert.ok(!rim.corner && Math.abs(Math.hypot(rim.x, rim.y) - .5) < .001);
});

test('axis-constrained ruler snaps at an edge intersection and ignores nearby off-axis corners', () => {
    const pick = contourPicker([[0, 0, 8, 4, 8, 0]]);
    const horizontal = pick(3.9, 2, .2, { direction: [1, 0] });
    assert.ok(!horizontal.corner && horizontal.y === 2 && Math.abs(horizontal.x - 4) < 1e-12);
    const vertical = pick(4, 2.1, .2, { direction: [0, 1] });
    assert.ok(!vertical.corner && vertical.x === 4 && Math.abs(vertical.y - 2) < 1e-12);
    assert.deepEqual(pick(7.9, 3.95, .2, { direction: [1, 0] }), { x: 7.9, y: 3.95, corner: false });
    assert.equal(pick(8.03, 2, .1, { direction: [0, 1] }), null);
    assert.deepEqual(pick(5, 0, .2, { direction: [1, 0] }), { x: 5, y: 0, corner: false });
    assert.deepEqual(pick(7.95, 0, .2, { direction: [1, 0] }), { x: 8, y: 0, corner: true });
});

test('perpendicular ruler measures a rotated trace from either edge', () => {
    // Parallel edges have tangent (4, 3) and are 2.5 mm apart.
    const pick = contourPicker([[0, 0, 8, 6, 6.5, 8, -1.5, 2]]);
    for (const [a, b] of [[[4, 3], [2.5, 5]], [[2.5, 5], [4, 3]]]) {
        const start = pick(...a, .1, { wantNormal: true });
        const [ux, uy] = start.normal;
        assert.ok(Math.abs(4 * ux + 3 * uy) < 1e-12);
        const end = pick(b[0] + .03 * ux, b[1] + .03 * uy, .1, { direction: start.normal });
        assert.ok(Math.hypot(end.x - b[0], end.y - b[1]) < 1e-12);
        assert.ok(Math.abs(Math.hypot(end.x - start.x, end.y - start.y) - 2.5) < 1e-12);
    }
    assert.equal(pick(0, 0, .1, { wantNormal: true }).normal, undefined);
});

test('mask shoulder normals follow the height through the outer roll-off', () => {
    for (const copper of [0.009, 0.01800098, 0.07]) {
        const mask = 0.01016, weight = maskEdgeWeight(copper, mask);
        assert.ok(Math.abs(copper * maskDrop(0.5, weight) - Math.min(mask, copper) / 2) < 1e-12);
        for (let i = 1; i < 100; i++) {
            const t = i / 100, step = 1e-5;
            const measured = (maskDrop(t + step, weight) - maskDrop(t - step, weight)) / (2 * step);
            assert.ok(measured >= 0 && Math.abs(maskDropSlope(t, weight) - measured) < 1e-6);
        }
    }
});

test('a continuous coloured mask filters a metal reflection on both traversals', () => {
    // PewCB solder mask and exposed finish, converted from sRGB to linear light.
    const tint = new Color(0x2b8d3b), finish = new Color(0xe0b532);
    const { x, y, z, w } = filmOpticalDensity(tint, 0.69);
    const roundTrip = [x, y, z].map(channel => Math.exp(-2 * (channel + w)));
    const reflected = finish.toArray().map((c, i) => c * roundTrip[i]);
    assert.ok(reflected[1] > 2 * reflected[0] && reflected[1] > reflected[2]);
    // Doubling pigment concentration squares each channel's transmission
    // after factoring out the achromatic loss.
    const half = filmOpticalDensity(tint, 0.345);
    for (const [i, channel] of half.toArray().slice(0, 3).entries())
        assert.ok(Math.abs(Math.exp(-4 * channel) - roundTrip[i] / Math.exp(-2 * w)) < 1e-12);
});

test('a drilled copper rim carries the barrel normals through clipping', () => {
    const ring = [], normals = new Float32Array(64);
    for (let i = 0; i < 32; i++) {
        const angle = i * Math.PI / 16, x = Math.cos(angle), y = Math.sin(angle);
        ring.push([x, y]);
        normals.set([-x, -y], i * 2);
    }
    const board = [{ path: 'M-3 -3H3V3H-3Z' }];
    // This pad terminates partway across the drill, introducing two new rim vertices.
    const edgeX = 0.3;
    const copper = [{ path: 'M-2 -2H0.3V2H-2Z' }];
    const meshes = triangulateBoardSide(paths, polygons, {
        bores: [{ ring, normals }],
        layer: { board, copper, mask: board, openings: [], silk: [], cutouts: [], copperMm: 0.035, maskMm: 0.01 }
    });
    const { positions, normals: result } = meshes.find(m => m.name === 'copper');
    let rim = 0, straight = 0, clipped = 0;
    for (let i = 0; i < positions.length; i += 3) {
        if (result[i + 2] !== 0) continue;
        const x = positions[i], y = positions[i + 1], r = Math.hypot(x, y);
        if (r > 1.001) continue;
        const nx = result[i], ny = result[i + 1];
        if (Math.abs(x - edgeX) < 0.00002 && nx === 1 && ny === 0) { straight++; continue; }
        assert.ok(Math.hypot(nx + x / r, ny + y / r) < 0.00003);
        rim++;
        if (Math.abs(x - edgeX) < 0.00002) clipped++;
    }
    assert.ok(rim >= 32 && clipped >= 2 && straight >= 2);
});

test('the clipped copper and mask walls share the curved laminate normals', () => {
    const ring = Array.from({length: 24}, (_, i) => [Math.cos(i * Math.PI / 12), Math.sin(i * Math.PI / 12)]);
    const layers = [{ path: 'M-2 -2H2V2H-2Z' }];
    const meshes = triangulateBoardSide(paths, polygons, { bores: [], layer: {
        profile: [ring], profileCurves: [{ring: 0, start: 0, normals: [...ring, ring[0]].flat()}],
        copper: layers, mask: layers, silk: [], openings: [], copperMm: 0.035, maskMm: 0.015
    } });
    for (const name of ['copper', 'mask']) {
        const {positions, normals} = meshes.find(mesh => mesh.name === name);
        let checked = 0;
        for (let i = 0; i < positions.length; i += 3) {
            if (normals[i + 2] !== 0) continue;
            const x = positions[i], y = positions[i + 1], r = Math.hypot(x, y);
            assert.ok(Math.hypot(normals[i] - x/r, normals[i+1] - y/r) < 0.00003);
            checked++;
        }
        assert.ok(checked >= ring.length, name);
    }
});

test('physical profile nesting, overlapping drills and partial mask caps keep their fill rules', () => {
    const rect = (left, bottom, right, top) => [[left, bottom], [right, bottom], [right, top], [left, top]];
    const tented = rect(1, 1, 4, 4);
    const edgeBore = rect(8, 2, 9.5, 3); // extends across a milled edge
    const layer = {
        profile: [rect(0, 0, 10, 10), rect(6, 1, 9, 4), rect(7, 2, 8, 3)],
        mask: [{ path: 'M0 0H10V10H0Z' }], copper: [], silk: [], openings: [], copperMm: 0.035, maskMm: 0.01
    };
    const meshes = triangulateBoardSide(paths, polygons, {
        layer,
        bores: [
            { ring: tented, cap: [tented, rect(2, 2, 3, 3)] },
            { ring: rect(3, 1, 5, 4).reverse() },
            { ring: edgeBore, cap: [edgeBore] }
        ]
    });
    function area(name) {
        const { positions, indices } = meshes.find(mesh => mesh.name === name);
        let sum = 0;
        for (let i = 0; i < indices.length; i += 3) {
            const a = indices[i] * 3, b = indices[i + 1] * 3, c = indices[i + 2] * 3;
            sum += ((positions[b] - positions[a]) * (positions[c + 1] - positions[a + 1])
                - (positions[c] - positions[a]) * (positions[b + 1] - positions[a + 1])) / 2;
        }
        return sum;
    }
    assert.equal(area('core'), 100 - 9 + 1 - 12 - 0.5);
    assert.equal(area('mask'), area('core') + 9 - 1 + 0.5);
});

test('rounded copper and mask walls use arc normals without changing the mesh', () => {
    const outline = [{ path: 'M-6 -6H6V6H-6Z' }];
    const steps = 8, radius = 0.4;
    const points = [];
    for (const [k, [cx, cy]] of [[1, -1], [1, 1], [-1, 1], [-1, -1]].entries()) {
        for (let j = 0; j <= steps; j++) {
            const angle = (k - 1 + j / steps) * Math.PI / 2;
            points.push([cx + radius * Math.cos(angle), cy + radius * Math.sin(angle)]);
        }
    }
    const path = 'M' + points.map(p => p.join(' ')).join('L') + 'Z';
    function build(arcSteps) {
        return triangulateBoardSide(paths, polygons, { bores: [], layer: {
            board: outline, mask: outline, silk: [], cutouts: [], maskMm: 0.01, copperMm: 0.035,
            copper: [{ path, arcSteps }],
            openings: [{ path, arcSteps, transform: [1, 0, 3, 0, 1, 0, 0, 0, 1] }]
        } });
    }
    const faceted = build(), smooth = build([steps]);
    for (const name of ['mask', 'copper']) {
        const original = faceted.find(m => m.name === name), actual = smooth.find(m => m.name === name);
        assert.deepEqual(actual.positions, original.positions);
        assert.deepEqual(actual.indices, original.indices);
        if (name === 'mask') assert.equal(actual.shoulder.length, actual.positions.length);
        let checked = 0, shoulder = 0;
        for (let i = 0; i < actual.positions.length; i += 3) {
            const [x, y] = actual.positions.subarray(i, i + 2);
            const [nx, ny, nz] = actual.normals.subarray(i, i + 3);
            if (nz !== 0) {
                assert.ok(Math.abs(nz - original.normals[i + 2]) < 1e-5);
                // Near a flat rim the Float32 z component can round to 1
                // while a small, representable lateral slope remains.
                assert.ok(Math.abs(Math.hypot(nx, ny, nz) - 1) < 1e-7);
                const t = actual.shoulder?.[i + 2] / 32767;
                if (Math.abs(t - 0.75) < 0.01 && x > 1 && y > 1 && x < 2) {
                    const angleError = Math.abs(nx * (y - 1) - ny * (x - 1));
                    assert.ok(angleError < 0.003 && nx * (x - 1) + ny * (y - 1) > 0);
                    const [dx, dy] = actual.shoulder.subarray(i, i + 2);
                    assert.ok(Math.hypot(dx / 32767 - nx / Math.hypot(nx, ny),
                                         dy / 32767 - ny / Math.hypot(nx, ny)) < 0.0001);
                    shoulder++;
                }
                continue;
            }
            if (name === 'mask') assert.equal(actual.shoulder[i + 2], -32767);
            const dx = x - (name === 'mask' ? 4 : 1), dy = y - 1;
            if (dx <= 0 || dy <= 0 || Math.abs(Math.hypot(dx, dy) - radius) > 0.00002) continue;
            const sign = name === 'mask' ? -1 : 1;
            assert.ok(Math.hypot(nx - sign * dx / radius, ny - sign * dy / radius) < 0.0001);
            checked++;
        }
        assert.ok(checked >= steps, name);
        if (name === 'mask') assert.ok(shoulder > 0);
    }
});

test('sampled copper tapers and round stroke caps retain tangents and sharp corners', () => {
    const board = [{ path: 'M-5 -5H5V5H-5Z' }];
    // Uniform samples of y = x², followed by two sharp square edges.
    const taper = 'M0 0L0.25 0.0625L0.5 0.25L0.75 0.5625L1 1V2H0Z';
    const copper = [{ path: taper }, { path: 'M-3 0H-2', stroke: 0.5, round: true }];
    const { positions, normals } = triangulateBoardSide(paths, polygons, { bores: [], layer: {
        board, mask: board, copper, openings: [], silk: [], cutouts: [], copperMm: 0.035, maskMm: 0.01
    } }).find(m => m.name === 'copper');
    let taperChecks = 0, capChecks = 0, cornerChecks = 0;
    for (let i = 0; i < positions.length; i += 3) {
        if (normals[i + 2] !== 0) continue;
        const [x, y] = positions.subarray(i, i + 2), [nx, ny] = normals.subarray(i, i + 2);
        if (x >= 0 && y === x*x && ny < 0) {
            const length = Math.hypot(2*x, 1);
            assert.ok(Math.hypot(nx - 2*x / length, ny + 1 / length) < 1e-5);
            taperChecks++;
        } else if (x < -3.001) {
            assert.ok(Math.hypot(nx - (x + 3) * 4, ny - y * 4) < 0.0001);
            capChecks++;
        } else if (x === 0 && y === 2) {
            assert.ok((nx === -1 && ny === 0) || (nx === 0 && ny === 1));
            cornerChecks++;
        }
    }
    assert.ok(taperChecks >= 8 && capChecks >= 8 && cornerChecks >= 4);
});

test('both mask rims follow the inner and outer bends of a curved copper trace', () => {
    const ring = radius => Array.from({ length: 128 }, (_, i) => {
        const angle = i * Math.PI / 64;
        return [radius * Math.cos(angle), radius * Math.sin(angle)];
    });
    const outer = ring(3), inner = ring(2.7);
    const path = points => 'M' + points.map(point => point.join(' ')).join('L') + 'Z';
    const board = [{ path: 'M-4 -4H4V4H-4Z' }];
    const { positions, indices } = triangulateBoardSide(paths, polygons, {
        layer: {
            board, mask: board, copper: [{ path: path(outer) + path(inner), evenOdd: true }],
            openings: [], silk: [], cutouts: [], copperMm: 0.035, maskMm: 0.01
        },
        bores: []
    }).find(mesh => mesh.name === 'mask');

    // For a regular polygon the closest supporting line has the largest
    // projection onto its outward normal. The offsets at the convex corners
    // differ from this line distance by less than the 1 µm contour tolerance.
    const halfStep = Math.PI / 128, apothem = Math.cos(halfStep);
    let area = 0;
    for (let i = 0; i < indices.length; i += 3) {
        const vertices = Array.from(indices.subarray(i, i + 3), j => positions.subarray(3 * j, 3 * j + 3));
        const [a, b, c] = vertices;
        const twiceArea = (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]);
        if (twiceArea === 0) continue;
        assert.ok(twiceArea > 0);
        area += twiceArea / 2;
        const [x, y, z] = [0, 1, 2].map(axis => (a[axis] + b[axis] + c[axis]) / 3);
        if (!vertices.every(p => Math.abs(p[2] - z) < 1e-6)) continue;
        const angle = Math.atan2(y, x);
        const normalAngle = (2 * Math.floor(angle / (2 * halfStep)) + 1) * halfStep;
        const projected = x * Math.cos(normalAngle) + y * Math.sin(normalAngle);
        const distance = Math.max(0, projected - 3 * apothem, 2.7 * apothem - projected);
        if (Math.abs(z - 0.045) < 1e-6) assert.ok(distance <= 0.001, 'upper plateau bridges a bend');
        if (Math.abs(z - 0.01) < 1e-6) assert.ok(distance >= 0.034, 'lower plateau cuts into the shoulder');
    }
    assert.ok(Math.abs(area - 64) < 1e-5, 'continuous sheet over the entire board');
});

test('physical board surface preserves openings, mask height, silk and tented bores', () => {
    const board = [{ path: 'M0 0H10V10H0Z' }];
    const layer = {
        board,
        copper: [{ path: 'M1 1H9V6H1Z' }],
        mask: board,
        openings: [{ path: 'M2 2H4V4H2Z' }],
        silk: [{ path: 'M5 2H6V3H5Z' }],
        cutouts: [{ path: 'M8 8H9V9H8Z' }],
        copperMm: 0.07,
        maskMm: 0.025
    };
    const open = [
        [2.5, 2.5],
        [3, 2.5],
        [3, 3],
        [2.5, 3]
    ];
    const tented = [
        [6.5, 2.5],
        [7, 2.5],
        [7, 3],
        [6.5, 3]
    ];
    const meshes = triangulateBoardSide(paths, polygons, {
        layer,
        bores: [{ ring: open }, { ring: tented, cap: [tented] }]
    });
    function sample(x, y) {
        const hits = [];
        for (const { name, positions, indices } of meshes) {
            for (let i = 0; i < indices.length; i += 3) {
                const [a, b, c] = indices.slice(i, i + 3).map((vertex) => vertex * 3);
                const side = (p, q) =>
                    (positions[q] - positions[p]) * (y - positions[p + 1]) -
                    (positions[q + 1] - positions[p + 1]) * (x - positions[p]);
                const u = side(b, c),
                    v = side(c, a),
                    w = side(a, b),
                    sum = u + v + w;
                if (sum > 0 && Math.min(u, v, w) >= 0)
                    hits.push([name, (u * positions[a + 2] + v * positions[b + 2] + w * positions[c + 2]) / sum]);
            }
        }
        return hits;
    }
    for (const [x, y, layers] of [
        [3.2, 3.35, { core: 0, copper: 0.07 }],
        [4.8, 2.13, { core: 0, copper: 0.07, mask: 0.095 }],
        [5.3, 2.4, { core: 0, copper: 0.07, mask: 0.095, silk: 0.095 }],
        [7.53, 7.26, { core: 0, mask: 0.025 }],
        [6.71, 2.79, { mask: 0.025 }]
    ]) {
        const hits = sample(x, y);
        assert.deepEqual(new Set(hits.map(([name]) => name)), new Set(Object.keys(layers)));
        assert.ok(hits.every(([name, height]) => Math.abs(height - layers[name]) < 1e-6), JSON.stringify({ x, y, hits }));
    }
    assert.deepEqual(sample(2.72, 2.81), []);
    assert.deepEqual(sample(8.32, 8.61), []);
    const shoulder = sample(4.5, 6.035);
    assert.ok(shoulder.some(([name, z]) => name === 'mask' && z > 0.025 && z < 0.095));
    assert.ok(shoulder.some(([name, z]) => name === 'core' && z === 0));
    const maskAt = y => sample(4.5, y).find(([name]) => name === 'mask')[1];
    const inside = maskAt(5.99), edge = maskAt(6), outside = maskAt(6.01);
    assert.ok(inside < 0.095 && inside > edge && edge > outside, 'the descent straddles the copper rim');
    assert.ok(Math.abs(edge - (0.07 + 0.025 / 2)) < 1e-6, 'film still covers the copper corner');
    // The mesh shoulder extends 60 µm either side of y = 6.
    // Check the actual triangulated surface, including a point on each slope.
    assert.ok(Math.abs(maskAt(6 - 0.061) - 0.095) < 1e-6);
    assert.ok(maskAt(6 - 0.058) < 0.095 - 1e-5);
    assert.ok(maskAt(6 + 0.058) > 0.025 + 1e-5);
    assert.ok(Math.abs(maskAt(6 + 0.061) - 0.025) < 1e-6);
});
