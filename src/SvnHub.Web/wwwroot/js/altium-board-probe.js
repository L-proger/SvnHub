import * as THREE from '../lib/three/three.module.min.js';
import { isOnBoardLayer, onPick } from './altium-probe-geometry.js';
import { componentShell, selectionAnimation } from './altium-board-selection.js';

export function attachBoardProbe(stage, camera, highlights, components, data, surfaces, render, phase, pick, selectionActive) {
    const lifecycle = new AbortController();
    const animate = selectionAnimation(stage, phase, render, lifecycle.signal);
    const canvas = stage.querySelector('canvas');
    onPick(canvas, e => {
        if (stage.closest('.is-measuring')) return;
        const hit = pick(e);
        let object = hit?.object;
        while (object && object.userData.component == null) object = object.parent;
        const point = hit?.point;
        const detail = hit ? { component: object?.userData.component, componentsVisible: components.visible, x: point.x, y: -point.y,
            layer: point.z < data.thickness / 2 ? 32 : 1 } : {};
        stage.dispatchEvent(new CustomEvent('board-pick', { detail }));
    }, lifecycle.signal);

    let shell, lastEntries, hasSweep = false;
    function clearShell() {
        if (!shell) return;
        highlights.remove(shell);
        shell.traverse(object => {
            object.geometry.dispose();
            object.material.dispose();
        });
        shell = null;
    }
    stage.addEventListener('board-highlight', e => {
        const { entries, component } = e.detail;
        selectionActive.value = entries.length > 0;
        clearShell();
        if (component >= 0) {
            const bounds = new THREE.Box3();
            for (const object of components.children)
                if (object.userData.component === component) bounds.expandByObject(object);
            if (!bounds.isEmpty()) {
                shell = componentShell(bounds, camera, stage, phase);
                highlights.add(shell);
            }
        }
        // Loading STEP bodies can change the selected component's shell while
        // its pads and traces keep the same selection textures.
        if (entries !== lastEntries) {
            const topSweep = surfaces[0].setSelection(entries.filter(({ shape }) => isOnBoardLayer(shape, 1)));
            const bottomSweep = surfaces[1].setSelection(entries.filter(({ shape }) => isOnBoardLayer(shape, 32)));
            hasSweep = topSweep || bottomSweep;
            lastEntries = entries;
        }
        animate(Boolean(shell || hasSweep));
        render();
    }, { signal: lifecycle.signal });
    stage.dispatchEvent(new Event('board-probe-ready'));
    return () => { lifecycle.abort(); clearShell(); };
}
