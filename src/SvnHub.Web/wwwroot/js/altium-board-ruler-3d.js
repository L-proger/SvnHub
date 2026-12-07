import * as THREE from '../lib/three/three.module.min.js';
import { boardArtworkTransform } from './altium-board-artwork.js';
import { rulerArtwork, loadRulerContours } from './altium-board-ruler-contours.js';
import { rulerRaycast } from './altium-ruler-raycast.js';

function ringPath(rings) {
    return { path: rings.map(ring => 'M' + ring.join('L') + 'Z').join(''), evenOdd: true };
}

// Extract exposed borders and creases once per shared geometry. A sampling point
// on a straight or gently curving edge should not attract the ruler as a corner.
function featureEdges(geometry) {
    const edges = new THREE.EdgesGeometry(geometry, 20);
    const positions = edges.getAttribute('position'), vertices = new Map(), segments = [];
    const vertex = i => {
        const p = new THREE.Vector3().fromBufferAttribute(positions, i);
        const key = p.toArray().join(',');
        if (!vertices.has(key)) vertices.set(key, { p, adjacent: [] });
        return vertices.get(key);
    };
    for (let i = 0; i < positions.count; i += 2) {
        const a = vertex(i), b = vertex(i + 1);
        segments.push([a, b]);
        a.adjacent.push(b.p);
        b.adjacent.push(a.p);
    }
    edges.dispose();
    for (const v of vertices.values()) {
        const [a, b] = v.adjacent;
        v.corner = v.adjacent.length !== 2 || a.clone().sub(v.p).angleTo(b.clone().sub(v.p)) < 7 * Math.PI / 8;
    }
    return { vertices, segments };
}

export function sceneRuler(camera, canvas, assembly, texturedBoard, data, hiddenLayers, apertures) {
    const cast = rulerRaycast(), features = new WeakMap(), sides = [];
    function picker(side) {
        const bottom = side === 1, hidden = hiddenLayers();
        const key = (bottom ? [32, 34, 38] : [1, 33, 37]).map(id => +hidden.has(id)).join('');
        if (sides[side]?.key === key) return sides[side].promise;
        sides[side]?.request.abort();
        const request = new AbortController(), surface = bottom ? data.bottom : data.top;
        const svg = new DOMParser().parseFromString(surface.artwork.trim(), 'image/svg+xml').documentElement;
        const world = boardArtworkTransform(svg.viewBox.baseVal, data.width, data.height, bottom);
        const art = rulerArtwork(svg, world, hidden, bottom);
        if (data.profile) { art.board = [ringPath(data.profile)]; art.cutouts = []; }
        art.holes.push(...apertures(bottom, !hidden.has(bottom ? 38 : 37)).map(ringPath));
        art.opacity = surface.maskOpacity ?? art.opacity;
        const promise = loadRulerContours(art, request.signal).catch(error => {
            if (sides[side]?.request === request) sides[side] = null;
            throw error;
        });
        sides[side] = { key, promise, request };
        return promise;
    }

    function project(point) {
        const p = new THREE.Vector3(...point).project(camera);
        if (p.z < -1 || p.z > 1) return null;
        return [(1 + p.x) * canvas.clientWidth / 2, (1 - p.y) * canvas.clientHeight / 2];
    }

    function pick(event, radius, centers) {
        const rect = canvas.getBoundingClientRect();
        const x = event.clientX - rect.left, y = event.clientY - rect.top;
        const ray = new THREE.Raycaster();
        ray.setFromCamera(new THREE.Vector2(2 * x / rect.width - 1, 1 - 2 * y / rect.height), camera);
        const forward = camera.getWorldDirection(new THREE.Vector3());
        const cosine = ray.ray.direction.dot(forward);
        ray.near = camera.near / cosine;
        ray.far = camera.far / cosine;
        const meshes = [];
        assembly.traverseVisible(o => { if (o.isMesh && camera.layers.test(o.layers)) meshes.push(o); });
        const hit = cast(ray, meshes);
        const free = hit ? { point: hit.point.toArray(), snapped: false } : null;
        if (!radius) return free;
        const projection = new THREE.Matrix4().multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse);
        const clip = new THREE.Vector4();
        const screen = (vx, vy, vz) => {
            clip.set(vx, vy, vz, 1).applyMatrix4(projection);
            if (clip.w <= 0 || Math.abs(clip.z) > clip.w) return null;
            return [(1 + clip.x / clip.w) * rect.width / 2 - x, (1 - clip.y / clip.w) * rect.height / 2 - y, clip.w];
        };
        const candidates = [];
        function consider(p, corner) {
            const s = screen(p.x, p.y, p.z);
            if (!s) return;
            const distance = Math.hypot(s[0], s[1]);
            if (distance <= radius) candidates.push({ p, corner, distance });
        }
        function visibleResult() {
            candidates.sort((a, b) => Number(b.corner) - Number(a.corner) || a.distance - b.distance);
            const sight = new THREE.Raycaster();
            sight.ray.origin.copy(ray.ray.origin);
            for (const { p } of candidates) {
                sight.ray.direction.copy(p).sub(sight.ray.origin).normalize();
                sight.near = camera.near / sight.ray.direction.dot(forward);
                sight.far = p.distanceTo(sight.ray.origin) - .00005;
                if (!cast(sight, meshes)) return { point: p.toArray(), snapped: true };
            }
            return free;
        }

        const object = hit?.object;
        // The pick radius straddles the outline and open holes. A ray just outside a face
        // can still reach its rim; the plane intersection alone is never a measurement.
        const side = hit ? object.userData.boardSide : Number(ray.ray.direction.z > 0);
        if (side !== undefined) {
            const bottom = side === 1, textured = texturedBoard.visible;
            const point = hit?.point ?? ray.ray.intersectPlane(new THREE.Plane(new THREE.Vector3(0, 0, 1),
                bottom ? 0 : -data.thickness), new THREE.Vector3());
            if (!point) return free;
            const z = point.z, projected = screen(point.x, point.y, z);
            if (!projected) return free;
            const mmPerPixel = 2 * projected[2] / (rect.height * camera.projectionMatrix.elements[5]);
            const reach = radius * mmPerPixel / Math.max(.001, Math.abs(ray.ray.direction.z));
            if (Math.abs(point.x) > data.width / 2 + reach || Math.abs(point.y) > data.height / 2 + reach) return free;
            const skin = meshes.filter(m => m.userData.boardSide === side);
            // A contour supplies XY. Recover Z from the actual visible relief on this
            // side so a click beside a mask opening cannot transfer its height to copper.
            function surfacePoint(vx, vy, corner) {
                if (textured) return consider(new THREE.Vector3(vx, vy, z), corner);
                const vertical = new THREE.Raycaster(new THREE.Vector3(vx, vy, bottom ? -1 : data.thickness + 1),
                    new THREE.Vector3(0, 0, bottom ? 1 : -1));
                const surface = cast(vertical, skin);
                if (surface) consider(surface.point, corner);
            }
            return picker(side).then(contour => {
                const border = contour(point.x, point.y, reach, { project: (vx, vy) => screen(vx, vy, z), pixelRadius: radius });
                if (border) surfacePoint(border.x, border.y, border.corner);
                centers(bottom ? 32 : 1, point.x, point.y, reach, (vx, vy) => surfacePoint(vx, vy, false));
                return visibleResult();
            });
        }

        let geometry = features.get(object.geometry);
        if (!geometry) {
            geometry = featureEdges(object.geometry);
            features.set(object.geometry, geometry);
        }
        const projected = new Map();
        for (const vertex of geometry.vertices.values()) {
            const p = vertex.p.clone().applyMatrix4(object.matrixWorld);
            projected.set(vertex, { p, s: screen(p.x, p.y, p.z) });
            if (vertex.corner) consider(p, true);
        }
        for (const [a, b] of geometry.segments) {
            const { p: pa, s: u } = projected.get(a), { p: pb, s: v } = projected.get(b);
            if (!u || !v) continue;
            const dx = v[0] - u[0], dy = v[1] - u[1];
            const t = Math.max(0, Math.min(1, -(u[0] * dx + u[1] * dy) / (dx * dx + dy * dy || 1)));
            if (Math.hypot(u[0] + t * dx, u[1] + t * dy) <= radius) {
                const f = t * u[2] / ((1 - t) * v[2] + t * u[2]);
                consider(pa.clone().lerp(pb, f), false);
            }
        }
        return visibleResult();
    }
    return { pick, project };
}
