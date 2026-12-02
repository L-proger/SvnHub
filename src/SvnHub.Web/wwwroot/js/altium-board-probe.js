import * as THREE from '../lib/three/three.module.min.js';
import { isOnBoardLayer, onPick } from './altium-probe-geometry.js';
import { componentShell, selectionAnimation } from './altium-board-selection.js';

export function attachBoardProbe(stage, camera, scene, assembly, data, surfaces, render, phase) {
    const lifecycle = new AbortController();
    const animate = selectionAnimation(stage, phase, render, lifecycle.signal);
    const canvas = stage.querySelector('canvas');
    const ray = new THREE.Raycaster();
    onPick(canvas, e => {
        const r = canvas.getBoundingClientRect();
        ray.setFromCamera(new THREE.Vector2(2*(e.clientX-r.left)/r.width-1, 1-2*(e.clientY-r.top)/r.height), camera);
        const hit = ray.intersectObjects(assembly.children, true)[0];
        let object = hit?.object;
        while (object && object.userData.component == null) object = object.parent;
        const point = hit?.point;
        const detail = hit ? { component: object?.userData.component, x: point.x, y: -point.y,
            layer: point.z < data.thickness / 2 ? 32 : 1 } : {};
        stage.dispatchEvent(new CustomEvent('board-pick', { detail }));
    }, lifecycle.signal);

    let shell;
    function clearShell() {
        if (!shell) return;
        scene.remove(shell);
        shell.traverse(object => {
            object.geometry.dispose();
            object.material.dispose();
        });
        shell = null;
    }
    stage.addEventListener('board-highlight', e => {
        const { entries, component } = e.detail;
        clearShell();
        if (component >= 0) {
            const bounds = new THREE.Box3();
            for (const object of assembly.children)
                if (object.userData.component === component) bounds.expandByObject(object);
            if (!bounds.isEmpty()) {
                shell = componentShell(bounds, camera, stage, phase);
                scene.add(shell);
            }
        }
        const topSweep = surfaces[0].setSelection(entries.filter(({ shape }) => isOnBoardLayer(shape, 1)));
        const bottomSweep = surfaces[1].setSelection(entries.filter(({ shape }) => isOnBoardLayer(shape, 32)));
        animate(Boolean(shell || topSweep || bottomSweep));
        render();
    }, { signal: lifecycle.signal });
    stage.dispatchEvent(new Event('board-probe-ready'));
    return () => { lifecycle.abort(); clearShell(); };
}
