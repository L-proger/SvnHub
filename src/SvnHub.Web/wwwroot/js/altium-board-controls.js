import * as THREE from '../lib/three/three.module.min.js';
import { OrbitControls } from '../lib/three/OrbitControls.js';

export class BoardControls extends OrbitControls {
    #listeners = new AbortController();

    constructor(camera, canvas, assembly) {
        super(camera, canvas);
        this.mouseButtons.LEFT = THREE.MOUSE.PAN;
        this.mouseButtons.RIGHT = THREE.MOUSE.ROTATE;

        const ray = new THREE.Raycaster();
        const pointer = new THREE.Vector2();
        this.pick = event => {
            const rect = canvas.getBoundingClientRect();
            pointer.set(2 * (event.clientX - rect.left) / rect.width - 1,
                1 - 2 * (event.clientY - rect.top) / rect.height);
            ray.setFromCamera(pointer, camera);
            return ray.intersectObjects(assembly.children.filter(object => object.visible), true)[0];
        };

        let pivot;
        const localOffset = new THREE.Vector3();
        const inverseRotation = new THREE.Quaternion();
        const correction = new THREE.Vector3();
        canvas.addEventListener('pointerdown', event => {
            if (event.pointerType === 'touch' || !event.isPrimary) return;
            const modified = event.ctrlKey || event.metaKey || event.shiftKey;
            const rotating = modified ? event.button === 0 : event.button === 2;
            pivot = rotating ? this.pick(event)?.point : null;
            if (pivot) {
                localOffset.subVectors(pivot, this.target)
                    .applyQuaternion(inverseRotation.copy(camera.quaternion).invert());
            }
        }, { signal: this.#listeners.signal });

        this.addEventListener('change', () => {
            if (!pivot) return;
            // OrbitControls rotates around its look-at target. Translate the whole
            // camera rig so the picked point keeps its original camera-space offset.
            correction.copy(localOffset).applyQuaternion(camera.quaternion).negate().add(pivot).sub(this.target);
            this.target.add(correction);
            camera.position.add(correction);
        });
        this.addEventListener('end', () => { pivot = null; });
    }

    dispose() {
        this.#listeners.abort();
        super.dispose();
    }
}
