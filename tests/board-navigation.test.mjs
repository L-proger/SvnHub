import assert from 'node:assert/strict';
import test from 'node:test';
import * as THREE from '../src/SvnHub.Web/wwwroot/lib/three/three.module.min.js';
import { boardBody } from '../src/SvnHub.Web/wwwroot/js/altium-board-3d.js';
import { sceneRuler } from '../src/SvnHub.Web/wwwroot/js/altium-board-ruler-3d.js';
import { rulerRaycast } from '../src/SvnHub.Web/wwwroot/js/altium-ruler-raycast.js';
import { BoardControls, fitBoardClipPlanes } from '../src/SvnHub.Web/wwwroot/js/altium-board-controls.js';
import { detailRects } from '../src/SvnHub.Web/wwwroot/js/altium-board-surface.js';

const board = { width: 108, height: 168, thickness: 1.6 };
const pixels = { width: 1256, height: 910 };

test('3D ruler uses visible component creases, rejects face diagonals and occluded corners', async () => {
    const camera = new THREE.PerspectiveCamera(40, 1, .01, 100);
    camera.position.set(0, 0, 10);
    camera.updateMatrixWorld();
    const scene = new THREE.Group(), boardFaces = new THREE.Group();
    const part = new THREE.Mesh(new THREE.BoxGeometry(2, 2, 1), new THREE.MeshBasicMaterial());
    scene.add(part);
    const canvas = { clientWidth: 600, clientHeight: 600, getBoundingClientRect: () => ({ left: 0, top: 0, width: 600, height: 600 }) };
    const ruler = sceneRuler(camera, canvas, scene, boardFaces, board, () => new Set(), () => []);
    function pick(p, dx = 0, dy = 0) {
        const [x, y] = ruler.project(p.toArray());
        return ruler.pick({ clientX: x + dx, clientY: y + dy }, 9, () => {});
    }
    assert.equal(pick(new THREE.Vector3(0, 0, .5)).snapped, false);
    const corner = new THREE.Vector3(1, 1, .5);
    assert.deepEqual(pick(corner, -2, 2).point, corner.toArray());
    const cover = new THREE.Mesh(new THREE.BoxGeometry(.04, .04, .05), part.material);
    cover.position.copy(corner).multiplyScalar(.95);
    cover.position.z = .975;
    scene.add(cover);
    scene.updateMatrixWorld();
    assert.notDeepEqual(pick(corner, -3, 4).point, corner.toArray());

    cover.visible = false;
    camera.position.set(3, 2, 8);
    camera.lookAt(0, 0, 0);
    camera.updateMatrixWorld();
    const edge = new THREE.Vector3(.4, 1, .5);
    const hit = pick(edge);
    assert.ok(hit.snapped && new THREE.Vector3(...hit.point).distanceTo(edge) < .00001);
});

test('ruler ray culling preserves hits and occlusion distance on a transformed indexed mesh', () => {
    const mesh = new THREE.Mesh(new THREE.PlaneGeometry(8, 12, 70, 70), new THREE.MeshBasicMaterial());
    mesh.rotation.y = .4;
    mesh.position.set(2, 3, 1);
    mesh.updateMatrixWorld();
    const cast = rulerRaycast();
    const ray = new THREE.Raycaster(new THREE.Vector3(2, 3, 5), new THREE.Vector3(0, 0, -1));
    const hit = cast(ray, [mesh]);
    assert.equal(hit.object, mesh);
    assert.ok(hit.point.distanceTo(ray.intersectObject(mesh)[0].point) < 1e-7);
    ray.far = hit.distance - .00005;
    assert.equal(cast(ray, [mesh]), null);
});

test('overview depth buffer separates a 10 micron mask and contains the tilted assembly', () => {
    const bounds = new THREE.Box3(new THREE.Vector3(-54, -84, -4), new THREE.Vector3(54, 84, 12));
    for (const side of [-1, 1]) {
        for (const angle of [0, 45, 80]) {
            const camera = cameraAt(new THREE.Vector3(), angle, side);
            camera.position.setLength(2700);
            fitBoardClipPlanes(camera, bounds);
            for (const x of [bounds.min.x, bounds.max.x])
                for (const y of [bounds.min.y, bounds.max.y])
                    for (const z of [bounds.min.z, bounds.max.z])
                        assert.ok(Math.abs(new THREE.Vector3(x, y, z).project(camera).z) < 1);
            const depth24 = z => Math.round((new THREE.Vector3(0, 0, z).project(camera).z + 1) / 2 * 0xffffff);
            assert.notEqual(depth24(0), depth24(side * 0.01));
        }
    }
});

test('camera inside the assembly bounds can inspect a nearby surface', () => {
    const camera = new THREE.PerspectiveCamera();
    camera.position.z = 1.6 + 0.5;
    fitBoardClipPlanes(camera, new THREE.Box3(new THREE.Vector3(-54, -84, 0), new THREE.Vector3(54, 84, 12)));
    assert.ok(camera.near > 0 && camera.near < 0.5);
    assert.ok(Math.abs(new THREE.Vector3(0, 0, 1.6).project(camera).z) < 1);
});

test('offscreen board corners and tall components do not consume mask depth precision', () => {
    const boardBox = new THREE.Box3(new THREE.Vector3(-54, -84, 0), new THREE.Vector3(54, 84, 1.6));
    const connector = new THREE.Box3(new THREE.Vector3(-42, -55, 1.6), new THREE.Vector3(-38, -52, 16));
    const assembly = boardBox.clone().union(connector);
    const parts = [boardBox, connector];
    const point = new THREE.Vector3(12, 38, 1.6);
    for (const side of [-1, 1]) {
        point.z = side > 0 ? 1.6 : 0;
        const camera = cameraAt(point, 60, side);
        fitBoardClipPlanes(camera, assembly, parts);
        assert.ok(camera.near > 1);
        const depth = z => (new THREE.Vector3(point.x, point.y, z).project(camera).z + 1) / 2;
        assert.ok(Math.abs(depth(point.z) - depth(point.z - side * 0.01)) * 0xffffff > 16);
        for (const box of parts) {
            for (let x = box.min.x; x <= box.max.x; x++)
                for (let y = box.min.y; y <= box.max.y; y++)
                    for (const z of [box.min.z, box.max.z]) {
                        const p = new THREE.Vector3(x, y, z).applyMatrix4(camera.matrixWorldInverse);
                        if (p.z >= 0) continue;
                        p.applyMatrix4(camera.projectionMatrix);
                        if (Math.abs(p.x) <= 1 && Math.abs(p.y) <= 1) assert.ok(Math.abs(p.z) < 1);
                    }
        }
    }
    const nearPin = new THREE.Vector3(-40, -54, 16);
    const camera = cameraAt(nearPin, 0, 1);
    camera.position.z = nearPin.z + 0.08;
    fitBoardClipPlanes(camera, assembly, parts);
    assert.ok(Math.abs(nearPin.project(camera).z) < 1);
});

function cameraAt(point, degrees, side) {
    const camera = new THREE.PerspectiveCamera(35, pixels.width / pixels.height, 0.01, 10000);
    const a = THREE.MathUtils.degToRad(degrees);
    camera.position.copy(point).addScaledVector(new THREE.Vector3(-Math.sin(a), 0, side * Math.cos(a)), 7);
    camera.lookAt(point);
    camera.updateMatrixWorld();
    return camera;
}

test('both display modes pick the physical hull, open slots, nested islands and visible components', () => {
    const canvas = new EventTarget();
    canvas.style = {};
    canvas.getRootNode = () => canvas;
    canvas.getBoundingClientRect = () => ({ left: 0, top: 0, ...pixels });
    const square = radius => [[-radius, -radius], [radius, -radius], [radius, radius], [-radius, radius]];
    const data = { ...board, profile: [square(2), square(6), square(4)],
        holes: [{ position: [0, 0], diameter: 0.5, kind: 3, rotation: 0, plated: true }],
        coreColor: 0, platingColor: 0 };
    const hull = boardBody(data)([0, 1].map(() => ({ material: new THREE.MeshBasicMaterial() })));
    const components = new THREE.Group();
    const chip = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshBasicMaterial());
    chip.position.set(3, 0, board.thickness + 0.5);
    components.add(chip);
    components.updateMatrixWorld(true);
    const camera = cameraAt(new THREE.Vector3(0, 0, board.thickness), 0, 1);
    const controls = new BoardControls(camera, canvas, hull, components, data);
    const pick = x => {
        const screen = new THREE.Vector3(x, 0, board.thickness).project(camera);
        return controls.pick({ clientX: (1 + screen.x) * pixels.width / 2, clientY: pixels.height / 2 });
    };
    try {
        for (const visible of [true, false]) {
            hull.visible = visible;
            components.visible = true;
            assert.equal(pick(0), undefined); // drill in the inner island
            assert.equal(pick(3).object, chip); // component over the slot
            assert.equal(pick(1).point.z, Math.fround(board.thickness));
            assert.equal(pick(5).point.z, Math.fround(board.thickness));
            components.visible = false;
            assert.equal(pick(3), undefined);
        }
        const ray = new THREE.Raycaster(new THREE.Vector3(3, 0, 0.8), new THREE.Vector3(1, 0, 0));
        assert.equal(ray.intersectObject(hull, true)[0].distance, 1);
    } finally {
        controls.dispose();
    }
});

test('lifting each mask exposes the corresponding end of a fully tented via', () => {
    const data = { ...board, profile: [[[-2,-2], [2,-2], [2,2], [-2,2]]],
        holes: [{ position: [0,0], diameter: 0.5, kind: 3, rotation: 0, plated: true, topCap: true, bottomCap: true }],
        coreColor: 0, platingColor: 0 };
    const surfaces = [0,1].map(() => ({ material: new THREE.MeshBasicMaterial() }));
    const hull = boardBody(data)(surfaces, undefined, undefined, true);
    hull.updateMatrixWorld(true);
    const ray = new THREE.Raycaster(new THREE.Vector3(0, 0, 3), new THREE.Vector3(0, 0, -1));
    const hit = () => ray.intersectObject(hull, true).find(h => h.object.visible);
    assert.equal(hit().object.userData.pcbLayer, 37);
    hit().object.visible = false;
    assert.equal(hit().object.userData.pcbLayer, 38);
    hit().object.visible = false;
    assert.equal(hit(), undefined);
});

test('board wall normals follow only declared arcs, including the closing seam of a cutout', () => {
    const u = Math.SQRT1_2;
    const outer = [[0, 0], [0, 4], [4*u, 4*u], [4, 0]]; // reversed for the wall mesh
    const hole = [[1.25, 1], [1, 1.25], [0.75, 1], [1, 0.75]];
    const data = { ...board, top: { maskMm: 0.015, copperMm: 0.035 }, bottom: { maskMm: 0.015, copperMm: 0.035 },
        holes: [], profile: [outer, hole], profileCurves: [
            { ring: 0, start: 1, normals: [0, 1, u, u, 1, 0] },
            { ring: 1, start: 0, normals: [1, 0, 0, 1, -1, 0, 0, -1, 1, 0] }
        ], coreColor: 0, platingColor: 0 };
    const build = boardBody(data);
    for (const body of [build([0, 1].map(() => ({material: new THREE.MeshBasicMaterial()}))), build(null, [[], []])]) {
        const { position, normal } = body.children[0].geometry.attributes;
        const normalsAt = (x, y) => {
            const set = new Set();
            for (let i = 0; i < position.count; i++)
                if (Math.hypot(position.getX(i) - x, position.getY(i) - y) < 1e-5)
                    set.add([normal.getX(i), normal.getY(i), normal.getZ(i)].map(v => +v.toFixed(4)).join(','));
            return [...set].sort();
        };
        assert.deepEqual(normalsAt(4*u, 4*u), ['0.7071,0.7071,0']);
        assert.deepEqual(normalsAt(0, 4), ['-1,0,0', '0,1,0']);
        assert.deepEqual(normalsAt(1.25, 1), ['-1,0,0']);
        assert.deepEqual(normalsAt(0, 0), ['-1,0,0', '0,-1,0']);
    }
});

test('zoom at an off-centre open drill reaches the same depth with different orbit targets', () => {
    const canvas = new EventTarget();
    canvas.style = {};
    canvas.getRootNode = () => canvas;
    canvas.getBoundingClientRect = () => ({ left: 0, top: 0, ...pixels });
    for (const side of [1, -1]) {
        const point = new THREE.Vector3(-46, 76, side > 0 ? board.thickness : 0);
        const camera = cameraAt(point, 0, side);
        const controls = new BoardControls(camera, canvas, new THREE.Group(), new THREE.Group(), board);
        controls.minDistance = 0.5;
        try {
            for (const degrees of [0, 67, 25, 75, 0]) {
                const pose = cameraAt(point, degrees, side);
                camera.position.copy(pose.position);
                camera.lookAt(point.clone().add(new THREE.Vector3(0, 0.6, 0)));
                const forward = camera.getWorldDirection(new THREE.Vector3());
                controls.target.copy(camera.position).addScaledVector(forward, degrees ? 0.5 : 50);
                controls.update();
                camera.updateMatrixWorld();
                const screen = point.clone().project(camera);
                const wheel = Object.assign(new Event('wheel', { cancelable: true }), {
                    clientX: (1 + screen.x) * pixels.width / 2, clientY: (1 - screen.y) * pixels.height / 2,
                    deltaY: -24000, deltaMode: 0
                });
                canvas.dispatchEvent(wheel);
                camera.updateMatrixWorld();
                const after = point.clone().project(camera);
                assert.ok(Math.abs(point.clone().sub(camera.position).dot(forward) - 0.5) < 1e-8);
                assert.ok(Math.hypot(after.x - screen.x, after.y - screen.y) < 1e-8);
            }
        } finally {
            controls.dispose();
        }
    }
});

test('bringing the distant edge into view preserves detail around the inspected drill', () => {
    const resolution = 2048;
    for (const side of [1, -1]) {
        const point = new THREE.Vector3(-46, 76, side > 0 ? board.thickness : 0);
        let previous = [];
        for (const angle of [0, 55, 62, 65, 68, 75, 85, 68, 62]) {
            const camera = cameraAt(point, angle, side);
            previous = detailRects(camera, board.width, board.height, point.z, side < 0,
                pixels.width, pixels.height, resolution, previous, point);
            for (const [dx, dy] of [[0, 0], [1.75, 0], [-1.75, 0], [0, 1.75], [0, -1.75]]) {
                const p = point.clone().add(new THREE.Vector3(dx, dy, 0));
                const u = 0.5 + side * p.x / board.width, v = 0.5 + p.y / board.height;
                const tile = previous.filter(r => r && u > r.x + 0.06 * r.z && u < r.x + 0.94 * r.z
                    && v > r.y + 0.06 * r.w && v < r.y + 0.94 * r.w).at(-1);
                assert.ok(tile, `uncovered rim at ${angle}°`);
                const density = resolution / Math.max(tile.z * board.width, tile.w * board.height);
                const step = 0.0001;
                const a = p.clone().project(camera);
                const b = p.add(new THREE.Vector3(0, step, 0)).project(camera);
                const pixelsPerMm = Math.abs(b.y - a.y) * pixels.height / (2 * step);
                assert.ok(density / pixelsPerMm > 0.85, `under-resolved rim at ${angle}°`);
            }
        }
    }
});

test('zoom uses the visible component surface when it is in front of the board', () => {
    const canvas = new EventTarget();
    canvas.style = {};
    canvas.getRootNode = () => canvas;
    canvas.getBoundingClientRect = () => ({ left: 0, top: 0, ...pixels });
    const components = new THREE.Group();
    const chip = new THREE.Mesh(new THREE.BoxGeometry(2, 2, 1), new THREE.MeshBasicMaterial());
    chip.position.z = board.thickness + 0.5;
    components.add(chip);
    components.updateMatrixWorld();
    const camera = cameraAt(new THREE.Vector3(0, 0, board.thickness), 0, 1);
    const controls = new BoardControls(camera, canvas, new THREE.Group(), components, board);
    controls.minDistance = 0.5;
    try {
        for (const visible of [true, false]) {
            components.visible = visible;
            canvas.dispatchEvent(Object.assign(new Event('wheel', { cancelable: true }), {
                clientX: pixels.width / 2, clientY: pixels.height / 2, deltaY: -24000, deltaMode: 0
            }));
            camera.updateMatrixWorld();
            assert.ok(Math.abs(camera.position.z - board.thickness - (visible ? 1 : 0) - 0.5) < 1e-8);
        }
    } finally {
        controls.dispose();
        chip.geometry.dispose();
        chip.material.dispose();
    }
});
