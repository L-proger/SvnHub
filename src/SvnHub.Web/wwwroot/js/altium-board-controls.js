import * as THREE from '../lib/three/three.module.min.js';
import { InspectionControls } from './inspection-controls.js';

// Camera-space depth range of a static PCB assembly. Refine the near limit
// with cached object bounds when the enclosing box extends behind the eye.
export function fitBoardClipPlanes(camera, bounds, parts) {
    if (bounds.isEmpty()) return;
    camera.updateWorldMatrix(true, false);
    const view = camera.matrixWorldInverse.elements;
    const { min, max } = bounds;
    const x = -view[2], y = -view[6], z = -view[10];
    let nearest = -view[14] + x * (x < 0 ? max.x : min.x)
        + y * (y < 0 ? max.y : min.y) + z * (z < 0 ? max.z : min.z);
    const farthest = -view[14] + x * (x < 0 ? min.x : max.x)
        + y * (y < 0 ? min.y : max.y) + z * (z < 0 ? min.z : max.z);
    if (farthest <= 0) return;
    // A corner behind the eye can be far outside the viewport. At eye depth d
    // the perspective viewport spans d times the slopes of its four edge rays.
    // It cannot see the box until that rectangle reaches each of the box slabs.
    const world = camera.matrixWorld.elements, projection = camera.projectionMatrix.elements;
    function entryDepth(box) {
        let entry = 0, exit = farthest;
        for (let axis = 0; axis < 3; axis++) {
            const low = box.min.getComponent(axis) - world[12 + axis];
            const high = box.max.getComponent(axis) - world[12 + axis];
            const invX = world[axis] / projection[0], invY = world[4 + axis] / projection[5];
            const center = -world[8 + axis] + invX * projection[8] + invY * projection[9];
            const spread = Math.abs(invX) + Math.abs(invY);
            const loRay = center - spread, hiRay = center + spread;
            // At depth d, [loRay*d, hiRay*d] must overlap [low, high].
            if (low > 0) {
                if (hiRay <= 0) return Infinity;
                entry = Math.max(entry, low / hiRay);
            }
            if (high < 0) {
                if (loRay >= 0) return Infinity;
                entry = Math.max(entry, high / loRay);
            }
            if (loRay > 0) exit = Math.min(exit, high / loRay);
            if (hiRay < 0) exit = Math.min(exit, low / hiRay);
            if (entry > exit) return Infinity;
        }
        return entry;
    }
    const visibleEntry = entryDepth(bounds);
    if (Number.isFinite(visibleEntry)) {
        if (nearest <= 0 && parts) {
            let first = Infinity;
            for (const box of parts) {
                first = Math.min(first, entryDepth(box));
                if (first <= visibleEntry) break;
            }
            if (Number.isFinite(first)) nearest = first;
        }
        nearest = Math.max(nearest, visibleEntry);
    }
    // Leave room for selection outlines. Keep a small positive near plane
    // when inspecting a detail from inside the assembly's bounding box.
    const near = Math.max(Math.min(0.01, farthest * 0.001), nearest * 0.95);
    const far = farthest * 1.05;
    if (camera.near === near && camera.far === far) return;
    camera.near = near;
    camera.far = far;
    camera.updateProjectionMatrix();
}

export class BoardControls extends InspectionControls {
    constructor(camera, canvas, boardBody, components, board) {
        const ray = new THREE.Raycaster();
        const pointer = new THREE.Vector2();
        const setRay = (x, y) => {
            const rect = canvas.getBoundingClientRect();
            pointer.set(2 * (x - rect.left) / rect.width - 1, 1 - 2 * (y - rect.top) / rect.height);
            ray.setFromCamera(pointer, camera);
        };
        // Both surface modes share this physical hull. Copper relief has no selection IDs.
        const withComponents = [boardBody, components];
        const firstHit = () => (components.visible
            ? ray.intersectObjects(withComponents, true)
            : ray.intersectObject(boardBody, true)).find(hit => hit.object.visible);
        const pick = event => {
            setRay(event.clientX, event.clientY);
            return firstHit();
        };
        const face = new THREE.Plane(new THREE.Vector3(0, 0, 1));
        const focusAt = (x, y) => {
            setRay(x, y);
            // The entry plane supplies a stable inspection depth even through an open drill.
            const top = camera.position.z >= board.thickness;
            face.constant = top ? -board.thickness : 0;
            const surface = ray.ray.intersectPlane(face, new THREE.Vector3());
            if ((top || camera.position.z <= 0) && surface
                && Math.abs(surface.x) <= board.width / 2 && Math.abs(surface.y) <= board.height / 2) {
                if (components.visible) {
                    const hit = ray.intersectObject(components, true)[0];
                    if (hit && hit.distance < surface.distanceTo(camera.position)) return hit.point;
                }
                return surface;
            }
            return firstHit()?.point;
        };
        super(camera, canvas, focusAt);
        this.pick = pick;
    }
}
