import * as THREE from '../lib/three/three.module.min.js';
import { OrbitControls } from '../lib/three/OrbitControls.js';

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

export class BoardControls extends OrbitControls {
    #listeners = new AbortController();
    #focusAt;
    #forward = new THREE.Vector3();
    inspectionPoint = null;

    constructor(camera, canvas, boardBody, components, board) {
        super(camera, canvas);
        this.mouseButtons.LEFT = THREE.MOUSE.PAN;
        this.mouseButtons.RIGHT = THREE.MOUSE.ROTATE;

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
        this.pick = event => {
            setRay(event.clientX, event.clientY);
            return firstHit();
        };
        const face = new THREE.Plane(new THREE.Vector3(0, 0, 1));
        this.#focusAt = (x, y) => {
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

        let pivot;
        const localOffset = new THREE.Vector3();
        const inverseRotation = new THREE.Quaternion();
        const correction = new THREE.Vector3();
        canvas.addEventListener('pointerdown', event => {
            if (!event.isPrimary) {
                pivot = null;
                return;
            }
            if (event.button === 1) return;
            const modified = event.ctrlKey || event.metaKey || event.shiftKey;
            const rotating = event.pointerType === 'touch' || (modified ? event.button === 0 : event.button === 2);
            pivot = rotating ? this.#focusAt(event.clientX, event.clientY) : null;
            this.inspectionPoint = pivot;
            if (pivot) {
                const depth = this.#depth(pivot);
                this.target.copy(camera.position).addScaledVector(this.#forward, Math.max(this.minDistance, depth));
                localOffset.subVectors(pivot, this.target)
                    .applyQuaternion(inverseRotation.copy(camera.quaternion).invert());
            }
        }, { signal: this.#listeners.signal });

        this.addEventListener('change', () => {
            if (!pivot || this._pointers.length > 1) return;
            // OrbitControls rotates around its look-at target. Translate the whole
            // camera rig so the picked point keeps its original camera-space offset.
            correction.copy(localOffset).applyQuaternion(camera.quaternion).negate().add(pivot).sub(this.target);
            this.target.add(correction);
            camera.position.add(correction);
        });
        this.addEventListener('end', () => { pivot = null; });
    }

    #depth(point) {
        this.object.getWorldDirection(this.#forward);
        return new THREE.Vector3().subVectors(point, this.object.position).dot(this.#forward);
    }

    // OrbitControls supplies the wheel/drag/pinch scale. Apply it about the point
    // being inspected; the orbit target is only a rotation/navigation aid.
    _updateZoomParameters(x, y) {
        const touch = this._pointers.length > 1;
        const point = this.#focusAt(touch ? x - window.scrollX : x, touch ? y - window.scrollY : y);
        this.inspectionPoint = point ?? null;
    }

    _handleMouseDownDolly(event) {
        this._dollyStart.set(event.clientX, event.clientY);
        this._updateZoomParameters(event.clientX, event.clientY);
    }

    update(deltaTime) {
        if (this._scale !== 1 && this.inspectionPoint) {
            const depth = this.#depth(this.inspectionPoint);
            if (depth > 0) {
                const next = THREE.MathUtils.clamp(depth * this._scale,
                    Math.min(depth, this.minDistance), Math.max(depth, this.maxDistance));
                this.object.position.lerp(this.inspectionPoint, 1 - next / depth);
                this.target.copy(this.object.position).addScaledVector(this.#forward,
                    THREE.MathUtils.clamp(next, this.minDistance, this.maxDistance));
                this._scale = 1;
            }
        }
        return super.update(deltaTime);
    }

    dispose() {
        this.#listeners.abort();
        super.dispose();
    }
}
