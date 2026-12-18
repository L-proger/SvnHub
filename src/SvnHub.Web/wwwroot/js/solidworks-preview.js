import * as THREE from '../lib/three/three.module.min.js';
import { InspectionControls } from './inspection-controls.js';
import { lightStudio, modelEdges, modelParts, surfaceMeshes } from './solidworks-rendering.js';
import { bindParts, objectTree } from './solidworks-parts.js';
import { bindSection, modelSection } from './solidworks-section.js';
import { readGraphics } from './solidworks/graphics.js';

const root = document.querySelector('[data-model-preview]');
const stage = root.querySelector('[data-model-stage]');
const status = root.querySelector('[data-model-status]');
const reset = root.querySelector('[data-model-reset]');
const edgeToggle = root.querySelector('[data-model-edges]');

async function loadMesh(file) {
    const response = await fetch(file.url, { mode: 'same-origin' });
    if (response.status === 422) throw new Error('No supported saved 3D graphics in this file.');
    if (!response.ok) throw new Error('Could not load the model (HTTP ' + response.status + ').');
    if (response.headers.get('Content-Type') !== 'application/octet-stream')
        throw new Error('Could not load the model. Try signing in again.');

    const packed = await response.blob();
    const { tree, graphics } = await readGraphics(packed);
    return new Promise((resolve, reject) => {
        const worker = new Worker(new URL('./solidworks-worker.js', import.meta.url), { type: 'module' });
        worker.onmessage = ({ data }) => {
            worker.terminate();
            if (data.error) reject(new Error(data.error));
            else resolve(data);
        };
        worker.onerror = () => {
            worker.terminate();
            reject(new Error('Could not start the SOLIDWORKS reader.'));
        };
        worker.postMessage({ graphics, tree, assembly: /\.sldasm$/i.test(file.name) });
    });
}

function showModel({ positions, normals, indices, groups, edges, adjacency, objects }, fileName) {
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute('position', new THREE.BufferAttribute(positions, 3));
    geometry.setIndex(new THREE.BufferAttribute(indices, 1));
    if (normals) geometry.setAttribute('normal', new THREE.BufferAttribute(normals, 3));
    else geometry.computeVertexNormals();
    geometry.center();
    geometry.computeBoundingSphere();
    const radius = geometry.boundingSphere.radius;
    if (!(radius > 0)) throw new Error('The saved model has no visible geometry.');

    const renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true, stencil: true });
    renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
    const canvas = renderer.domElement;
    stage.replaceChildren(canvas);

    const scene = new THREE.Scene();
    const meshes = surfaceMeshes(geometry, groups);
    const camera = new THREE.PerspectiveCamera(35, 1, radius / 1000, radius * 200);
    scene.add(...meshes, camera);
    const disposeStudio = lightStudio(renderer, scene, radius, meshes);
    const outlines = edges.length || adjacency.length ? modelEdges(geometry, meshes, edges, adjacency) : null;
    if (outlines) {
        scene.add(outlines.layer);
        outlines.setEnabled(true);
        if (edgeToggle) {
            edgeToggle.hidden = false;
            edgeToggle.classList.add('active');
            edgeToggle.setAttribute('aria-pressed', 'true');
            edgeToggle.addEventListener('click', () => {
                const enabled = !outlines.layer.visible;
                outlines.setEnabled(enabled);
                edgeToggle.classList.toggle('active', enabled);
                edgeToggle.setAttribute('aria-pressed', String(enabled));
                render();
            });
        }
    }

    const tree = objectTree(objects, positions.length / 3, fileName);
    const parts = modelParts(geometry, meshes, outlines);
    scene.add(parts.highlight);
    const section = modelSection(geometry, meshes, outlines, parts.highlight);
    scene.add(section.layer);
    bindSection(root, section, renderer, render);

    const ray = new THREE.Raycaster();
    const pointer = new THREE.Vector2();
    function pick(x, y, ownerOf) {
        const rect = canvas.getBoundingClientRect();
        pointer.set(2 * (x - rect.left) / rect.width - 1, 1 - 2 * (y - rect.top) / rect.height);
        ray.setFromCamera(pointer, camera);
        return section.pick(ray.ray, ray.intersectObjects(meshes, false), ownerOf);
    }
    const controls = new InspectionControls(camera, canvas, (x, y) => pick(x, y)?.point);
    bindParts(root, canvas, tree, parts, pick, visibilityChanged => {
        if (visibilityChanged) renderer.shadowMap.needsUpdate = true;
        render();
    });
    controls.minDistance = radius / 100;
    controls.maxDistance = radius * 100;

    let frame, silhouetteDeferred = false;
    function render() {
        if (frame) return;
        frame = requestAnimationFrame(() => {
            frame = null;
            silhouetteDeferred = controls.isRotating;
            outlines?.update(camera.position, silhouetteDeferred);
            section.update(camera.position);
            renderer.render(scene, camera);
        });
    }
    // Fit the actual vertices to the initial perspective, including long thin parts.
    const direction = new THREE.Vector3(0.65, 0.55, 1).normalize();
    const right = new THREE.Vector3().crossVectors(camera.up, direction).normalize();
    const up = new THREE.Vector3().crossVectors(direction, right);
    let fitted = false;
    function fit() {
        const slope = 0.9 * Math.tan(THREE.MathUtils.degToRad(camera.fov / 2));
        const point = new THREE.Vector3();
        const members = tree.root.members;
        const visible = members.filter(member => member.visible);
        if (!visible.length) return;
        const center = new THREE.Vector3();
        if (visible.length < members.length) {
            const bounds = new THREE.Box3();
            for (const { start, end } of visible) {
                for (let v = start; v < end; v++) bounds.expandByPoint(point.fromArray(positions, v * 3));
            }
            bounds.getCenter(center);
        }
        let distance = controls.minDistance;
        for (const { start, end } of visible) {
            for (let v = start; v < end; v++) {
                point.fromArray(positions, v * 3).sub(center);
                const extent = Math.max(Math.abs(point.dot(right)) / camera.aspect, Math.abs(point.dot(up)));
                distance = Math.max(distance, point.dot(direction) + Math.max(camera.near * 2, extent / slope));
            }
        }
        controls.target.copy(center);
        camera.position.copy(center).addScaledVector(direction, distance);
        controls.update();
        fitted = true;
        render();
    }
    function resize() {
        const { clientWidth: width, clientHeight: height } = stage;
        if (!width || !height) return;
        const refit = fitted && camera.aspect !== width / height;
        camera.aspect = width / height;
        camera.updateProjectionMatrix();
        renderer.setSize(width, height, false);
        if (refit) fit();
        render();
    }
    controls.addEventListener('start', () => { fitted = false; });
    controls.addEventListener('change', render);
    controls.addEventListener('end', () => {
        // Releasing the pointer doesn't change the camera, but the final
        // orientation still needs its silhouette.
        if (silhouetteDeferred) render();
    });
    reset.addEventListener('click', fit);
    const observer = new ResizeObserver(resize);
    observer.observe(stage);
    window.addEventListener('pagehide', event => {
        if (event.persisted) return;
        cancelAnimationFrame(frame);
        observer.disconnect();
        controls.dispose();
        parts.dispose();
        section.dispose();
        outlines?.dispose();
        geometry.dispose();
        for (const mesh of meshes) {
            mesh.geometry.dispose();
            for (const material of mesh.material) material.dispose();
        }
        disposeStudio();
        renderer.dispose();
    });
    resize();
    fit();
}

async function preview() {
    reset.disabled = true;
    const [file] = JSON.parse(document.getElementById('model-preview-files').textContent);
    const mesh = await loadMesh(file);
    showModel(mesh, file.name);
    status.hidden = mesh.appearancesComplete;
    if (!mesh.appearancesComplete) status.textContent = 'Some saved appearances could not be read. Colours may differ.';
    reset.disabled = false;
}

preview().catch(error => {
    stage.hidden = true;
    status.classList.replace('alert-secondary', 'alert-warning');
    status.textContent = error.message;
});
