import * as THREE from '../lib/three/three.module.min.js';
import { geometry, onPick } from './altium-probe-geometry.js';

export function attachBoardProbe(stage, camera, scene, assembly, data, render) {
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
    });

    // Two sided copper overlays share one texture. A selection can reveal internal
    // routes under the mask, while component bodies retain their depth and shading.
    const image = document.createElement('canvas');
    const scale = 2048 / Math.max(data.width, data.height);
    image.width = Math.max(1, Math.round(data.width * scale));
    image.height = Math.max(1, Math.round(data.height * scale));
    const ctx = image.getContext('2d');
    const texture = new THREE.CanvasTexture(image);
    texture.colorSpace = THREE.SRGBColorSpace;
    const plane = new THREE.PlaneGeometry(data.width, data.height);
    const overlays = [THREE.FrontSide, THREE.BackSide].map((side, i) => {
        const material = new THREE.MeshBasicMaterial({ map: texture, transparent: true, depthWrite: false, side, toneMapped: false });
        const mesh = new THREE.Mesh(plane, material);
        mesh.position.z = i ? -0.005 : data.thickness + 0.005;
        mesh.renderOrder = 2;
        mesh.visible = false;
        scene.add(mesh);
        return mesh;
    });
    let box;
    stage.addEventListener('board-highlight', e => {
        const { entries, component } = e.detail;
        if (box) { scene.remove(box); box.dispose(); box = null; }
        if (component >= 0) {
            const bounds = new THREE.Box3();
            for (const object of assembly.children)
                if (object.userData.component === component) bounds.expandByObject(object);
            if (!bounds.isEmpty()) {
                box = new THREE.Box3Helper(bounds, 0xff9800);
                scene.add(box);
            }
        }
        ctx.setTransform(1,0,0,1,0,0);
        ctx.clearRect(0,0,image.width,image.height);
        ctx.setTransform(image.width/data.width,0,0,image.height/data.height,image.width/2,image.height/2);
        ctx.lineCap = ctx.lineJoin = 'round';
        for (const { shape, color } of entries) {
            const path = new Path2D(geometry(shape));
            ctx.fillStyle = ctx.strokeStyle = color;
            ctx.lineWidth = shape.kind === 'track' || shape.kind === 'arc' ? Math.max(shape.width, 2/scale) : 2/scale;
            ctx.stroke(path);
            if (shape.kind === 'pad' || shape.kind === 'via') ctx.fill(path);
        }
        texture.needsUpdate = true;
        for (const mesh of overlays) mesh.visible = entries.length > 0;
        render();
    });
    stage.dispatchEvent(new Event('board-probe-ready'));
}
