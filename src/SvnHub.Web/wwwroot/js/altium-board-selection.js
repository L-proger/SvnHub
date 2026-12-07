import * as THREE from '../lib/three/three.module.min.js';
import { boardSelectionBrightness, selectionColors } from './altium-probe-geometry.js';

const sweepHalfWidth = 0.345;
const dimLinear = new THREE.Color().setRGB(boardSelectionBrightness, boardSelectionBrightness,
    boardSelectionBrightness, THREE.SRGBColorSpace).r;

// The material output is linear at this point. Insert the dimming before
// the selection tint and leave the background and selection meshes alone.
export function applySelectionDimming(material, active) {
    const previous = material.onBeforeCompile;
    const key = material.customProgramCacheKey();
    material.customProgramCacheKey = () => key + '/selection-dimming';
    material.onBeforeCompile = function(shader, renderer) {
        previous.call(this, shader, renderer);
        shader.uniforms.dimBoardForSelection = active;
        shader.fragmentShader = 'uniform bool dimBoardForSelection;\n' + shader.fragmentShader.replace(
            '#include <tonemapping_fragment>', `#include <tonemapping_fragment>
            if (dimBoardForSelection) gl_FragColor.rgb *= ${dimLinear};`);
    };
}

export const sweepShader = `
    uniform float sweepPhase;
    float selectionGlint(float progress) {
        float distanceToBand = abs(progress - sweepPhase);
        return 1.0 - smoothstep(0.045, ${sweepHalfWidth}, distanceToBand);
    }`;

export function componentShell(bounds, camera, stage, phase) {
    const geometry = new THREE.BoxGeometry();
    const tint = new THREE.Color(selectionColors.primary);
    const material = new THREE.ShaderMaterial({
        uniforms: { sweepPhase: phase, tint: { value: tint } },
        transparent: true, depthWrite: false,
        vertexShader: `
            varying float progress;
            void main() {
                progress = 0.5 + dot(position, vec3(0.48, 0.34, 0.18));
                gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0);
            }`,
        fragmentShader: `
            varying float progress;
            uniform vec3 tint;
            ${sweepShader}
            void main() {
                float glint = selectionGlint(progress);
                gl_FragColor = vec4(mix(tint, vec3(1.0, 0.91, 0.62), glint), mix(0.17, 0.68, glint));
                #include <colorspace_fragment>
            }`
    });
    const shell = new THREE.Mesh(geometry, material);
    const outline = new THREE.LineSegments(new THREE.EdgesGeometry(geometry),
        new THREE.LineBasicMaterial({ color: tint, transparent: true, depthWrite: false, toneMapped: false }));
    shell.renderOrder = 1;
    outline.renderOrder = 2;
    shell.add(outline);
    bounds.getCenter(shell.position);
    const size = bounds.getSize(new THREE.Vector3());
    shell.scale.copy(size);
    const viewCenter = new THREE.Vector3();
    shell.onBeforeRender = () => {
        // Leave one screen pixel between each face and the model, including at grazing angles.
        const depth = -viewCenter.copy(shell.position).applyMatrix4(camera.matrixWorldInverse).z;
        const pixel = 2 * Math.max(camera.near, depth) / (stage.clientHeight * camera.projectionMatrix.elements[5]);
        shell.scale.copy(size).addScalar(2 * pixel);
        shell.updateMatrixWorld(true);
    };
    return shell;
}

// The board otherwise renders on demand. Sleep between passes and when the 3D view is hidden.
export function selectionAnimation(stage, phase, redraw, signal) {
    const motion = matchMedia('(prefers-reduced-motion: reduce)');
    let active = false, visible = false, frame, timer, start;
    function tick(now) {
        const elapsed = (now - start) / 1100;
        if (elapsed >= 1) {
            phase.value = -1;
            redraw();
            timer = setTimeout(restart, 1500);
            return;
        }
        phase.value = -sweepHalfWidth + (1 + 2 * sweepHalfWidth) * elapsed;
        redraw();
        frame = requestAnimationFrame(tick);
    }
    function stop() {
        cancelAnimationFrame(frame);
        clearTimeout(timer);
        phase.value = -1;
    }
    function restart() {
        stop();
        if (active && visible && !document.hidden && !motion.matches) {
            start = performance.now();
            frame = requestAnimationFrame(tick);
        } else if (active && visible && !document.hidden) {
            redraw();
        }
    }
    const observer = new IntersectionObserver(([entry]) => {
        visible = entry.isIntersecting;
        restart();
    });
    observer.observe(stage);
    motion.addEventListener('change', restart, { signal });
    document.addEventListener('visibilitychange', restart, { signal });
    signal.addEventListener('abort', () => { observer.disconnect(); stop(); }, { once: true });
    return enabled => { active = enabled; restart(); };
}
