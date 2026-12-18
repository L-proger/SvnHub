import * as THREE from '../lib/three/three.module.min.js';
import { OrbitControls } from '../lib/three/OrbitControls.js';

export class InspectionControls extends OrbitControls {
    #listeners = new AbortController();
    #focusAt;
    #forward = new THREE.Vector3();
    #orbitDrag = false;
    inspectionPoint = null;

    get isRotating() {
        return this.#orbitDrag && this._pointers.length === 1;
    }

    constructor(camera, canvas, focusAt) {
        super(camera, canvas);
        this.mouseButtons.LEFT = THREE.MOUSE.PAN;
        this.mouseButtons.RIGHT = THREE.MOUSE.ROTATE;

        this.#focusAt = focusAt;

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
            this.#orbitDrag = event.pointerType === 'touch' || (modified ? event.button === 0 : event.button === 2);
            pivot = this.#orbitDrag ? this.#focusAt(event.clientX, event.clientY) : null;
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
        this.addEventListener('end', () => {
            this.#orbitDrag = false;
            pivot = null;
        });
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
