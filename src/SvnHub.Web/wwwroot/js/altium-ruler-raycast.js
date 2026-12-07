import * as THREE from '../lib/three/three.module.min.js';

// Board faces are large, static batches. Cull contiguous triangle ranges for ruler rays
// without copying vertex/index buffers or changing the geometry being drawn.
export function rulerRaycast() {
    const cache = new WeakMap(), proxy = new THREE.Mesh();
    const local = new THREE.Ray(), inverse = new THREE.Matrix4(), vertex = new THREE.Vector3();
    function ranges(geometry, count) {
        const view = new THREE.BufferGeometry();
        view.attributes = geometry.attributes;
        view.index = geometry.index;
        view.groups = geometry.groups;
        const boxes = [], size = 3 * 128;
        const pos = geometry.attributes.position;
        for (let start = 0; start < count; start += size) {
            const box = new THREE.Box3();
            for (let i = start; i < Math.min(start + size, count); i++)
                box.expandByPoint(vertex.fromBufferAttribute(pos, geometry.index?.getX(i) ?? i));
            boxes.push(box);
        }
        if (!geometry.boundingSphere) geometry.computeBoundingSphere();
        view.boundingSphere = geometry.boundingSphere;
        const entry = { view, boxes, size };
        cache.set(geometry, entry);
        return entry;
    }
    return (ray, meshes) => {
        const hits = [];
        for (const mesh of meshes) {
            const g = mesh.geometry, count = g.index?.count ?? g.attributes.position.count;
            if (count < 12000) {
                mesh.raycast(ray, hits);
                continue;
            }
            if (!g.boundingBox) g.computeBoundingBox();
            local.copy(ray.ray).applyMatrix4(inverse.copy(mesh.matrixWorld).invert());
            if (!local.intersectsBox(g.boundingBox)) continue;
            const { view, boxes, size } = cache.get(g) ?? ranges(g, count);
            proxy.geometry = view;
            proxy.material = mesh.material;
            proxy.matrixWorld.copy(mesh.matrixWorld);
            for (let i = 0; i < boxes.length; i++) {
                if (!local.intersectsBox(boxes[i])) continue;
                const start = Math.max(i * size, g.drawRange.start);
                const end = Math.min((i + 1) * size, g.drawRange.start + g.drawRange.count);
                if (end <= start) continue;
                view.setDrawRange(start, end - start);
                const first = hits.length;
                proxy.raycast(ray, hits);
                for (let j = first; j < hits.length; j++) hits[j].object = mesh;
            }
        }
        let nearest = null;
        for (const hit of hits) {
            const m = hit.object.material;
            const material = Array.isArray(m) ? m[hit.face.materialIndex] : m;
            if (material.visible && !(material.transparent && material.opacity === 0) &&
                (!nearest || hit.distance < nearest.distance)) nearest = hit;
        }
        return nearest;
    };
}
