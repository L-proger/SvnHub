import * as THREE from '../lib/three/three.module.min.js';
import { BoardControls } from './altium-board-controls.js';
import { studioEnvironment, studioLights, fitStudioShadows, applyStudioShadows, applyBoardOcclusion } from './altium-board-lighting.js';
import { boardSurface, detailRect } from './altium-board-surface.js';
import { importStepModels } from './altium-step-pool.js';

const radians = THREE.MathUtils.degToRad;
const vectors = points => points.map(([x, y]) => new THREE.Vector2(x, y));

function drillPath(hole) {
    const radius = hole.diameter / 2;
    const path = new THREE.Path();
    if (hole.kind === 1) {
        path.setFromPoints(vectors([[-radius,-radius], [-radius,radius], [radius,radius], [radius,-radius]]));
    } else {
        const offset = hole.kind === 2 ? Math.max(0, (hole.length - hole.diameter) / 2) : 0;
        path.absarc(offset, 0, radius, -Math.PI / 2, Math.PI / 2, false);
        path.absarc(-offset, 0, radius, Math.PI / 2, Math.PI * 1.5, false);
    }
    const origin = new THREE.Vector2(...hole.position);
    const angle = radians(hole.rotation);
    return new THREE.Path(path.getPoints(8).map(p => p.rotateAround(new THREE.Vector2(), angle).add(origin)));
}

function boardMesh(data, surfaces) {
    const { width, height, thickness } = data;
    const rectangle = [[-width/2,-height/2], [width/2,-height/2], [width/2,height/2], [-width/2,height/2]];
    const shape = new THREE.Shape(vectors(data.outline.length >= 3 ? data.outline : rectangle));
    shape.holes = data.cutouts.map(points => new THREE.Path(vectors(points))).concat(data.holes.map(drillPath));
    const geometry = new THREE.ExtrudeGeometry(shape, { depth: thickness, bevelEnabled: false, curveSegments: 8 });
    const { position, normal, uv } = geometry.attributes;
    // The SVG bottom view is mirrored around its centre. UVs on both caps use the same
    // framing bounds as RenderRealisticAsync, including pads protruding beyond the outline.
    geometry.clearGroups();
    let previous = -1;
    for (let i = 0; i < position.count; i += 3) {
        const z = normal.getZ(i);
        const index = z > 0.99 ? 0 : z < -0.99 ? 1 : 2;
        if (index !== previous) geometry.addGroup(i, 0, index);
        geometry.groups.at(-1).count += 3;
        previous = index;
        for (let j = i; j < i + 3; j++)
            uv.setXY(j, 0.5 + (index === 1 ? -1 : 1) * position.getX(j) / width, 0.5 + position.getY(j) / height);
    }
    const materials = surfaces.map(surface => surface.material);
    materials.push(new THREE.MeshStandardMaterial({ color: data.coreColor, roughness: 0.75,
        opacity: data.coreOpacity, transparent: data.coreOpacity < 1 }));
    return new THREE.Mesh(geometry, materials);
}

function meshGeometry(mesh) {
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute('position', new THREE.BufferAttribute(mesh.positions, 3));
    geometry.setIndex(new THREE.BufferAttribute(mesh.indices, 1));
    if (mesh.normals) geometry.setAttribute('normal', new THREE.BufferAttribute(mesh.normals, 3));
    else geometry.computeVertexNormals();
    mesh.groups.forEach((group, i) => geometry.addGroup(group.start, group.count, i));
    return geometry;
}

function bodyMaterial(body, group = {}) {
    const rgb = body.overrideColor ? null : group.rgb;
    const color = rgb ? new THREE.Color().setRGB(...rgb.slice(0, 3)) : new THREE.Color(body.color);
    const style = group.style || {};
    const opacity = THREE.MathUtils.clamp(body.opacity * (style.opacity ?? 1) * (rgb?.[3] ?? 1), 0, 1);
    return new THREE.MeshPhysicalMaterial({ color, opacity, transparent: opacity < 1, side: THREE.DoubleSide,
        roughness: THREE.MathUtils.clamp(style.roughness ?? 0.44, 0.02, 1),
        specularIntensity: THREE.MathUtils.clamp(style.specular ?? 0.5, 0, 1),
        specularColor: style.specularColor
            ? new THREE.Color().setRGB(...style.specularColor, THREE.SRGBColorSpace) : 0xffffff });
}

function placeModel(body, meshes, thickness, materials) {
    const group = new THREE.Group();
    for (const mesh of meshes) {
        const palette = mesh.groups.map(face => {
            const key = JSON.stringify([body.overrideColor ? body.color : face.rgb ?? body.color, body.opacity, face.style]);
            if (!materials.has(key)) materials.set(key, bodyMaterial(body, face));
            return materials.get(key);
        });
        group.add(new THREE.Mesh(mesh.geometry, palette));
    }
    const [x, y, z] = body.rotation;
    // MODEL.2D.X/Y are already in board coordinates. The model's Euler rotations act
    // on its local axes before it is projected onto the board side.
    group.rotation.set(radians(x), radians(y), radians(z - body.rotation2D), 'ZYX');
    if (body.bottom) group.rotateOnWorldAxis(new THREE.Vector3(1, 0, 0), Math.PI);
    group.position.set(...body.position, body.bottom ? -body.dz : thickness + body.dz);
    group.name = body.name;
    group.userData.component = body.component;
    return group;
}

export async function createBoardView(stage, url, status, onInteractive) {
    const response = await fetch(url, { credentials: 'same-origin' });
    if (!response.ok) throw new Error('Board data: HTTP ' + response.status);
    const data = await response.json();
    const renderer = new THREE.WebGLRenderer({ antialias: true });
    renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
    renderer.toneMapping = THREE.ACESFilmicToneMapping;
    renderer.toneMappingExposure = 0.86;
    renderer.shadowMap.enabled = true;
    renderer.shadowMap.type = THREE.PCFShadowMap;
    renderer.shadowMap.autoUpdate = false;
    stage.replaceChildren(renderer.domElement);
    const scene = new THREE.Scene();
    const assembly = new THREE.Group();
    scene.add(assembly);
    const components = new THREE.Group();
    assembly.add(components);
    const highlights = new THREE.Group();
    scene.add(highlights);
    const camera = new THREE.PerspectiveCamera(35, 1, 0.01, 1000);
    camera.up.set(0, 1, 0);
    const controls = new BoardControls(camera, renderer.domElement, assembly);
    let shadowsDirty = false;
    function render() {
        if (!stage.clientWidth || !stage.clientHeight) return;
        if (shadowsDirty) renderer.shadowMap.needsUpdate = true;
        renderer.render(scene, camera);
        shadowsDirty = false;
    }
    let surfaces;
    let detailTimer;
    function updateView() {
        render();
        clearTimeout(detailTimer);
        if (!surfaces || !stage.clientWidth || !stage.clientHeight) return;
        detailTimer = setTimeout(() => {
            const bottom = camera.position.z < 0;
            const z = bottom ? 0 : data.thickness;
            surfaces[bottom ? 0 : 1].detail(null);
            surfaces[bottom ? 1 : 0].detail(detailRect(camera, data.width, data.height, z, bottom));
        }, 100);
    }
    controls.addEventListener('change', updateView);
    let framed = false;
    const resize = new ResizeObserver(() => {
        if (!stage.clientWidth || !stage.clientHeight) return;
        camera.aspect = stage.clientWidth / stage.clientHeight;
        camera.updateProjectionMatrix();
        renderer.setSize(stage.clientWidth, stage.clientHeight, false);
        if (framed) updateView();
        else reset(stage.dataset.side);
    });
    const lighting = studioEnvironment(renderer);
    scene.environment = lighting.texture;
    scene.environmentIntensity = 0.75;
    scene.background = lighting.texture;
    scene.backgroundBlurriness = 0.46;
    scene.backgroundIntensity = 0.62;
    const lights = studioLights(scene);
    const bounds = new THREE.Box3();
    const boardBounds = new THREE.Box3();
    const footprints = { value: [] };
    const shadowMaterials = new Set();
    function addObject(parent, object) {
        object.traverse(mesh => {
            if (!mesh.isMesh) return;
            const faces = Array.isArray(mesh.material) ? mesh.material : [mesh.material];
            mesh.castShadow = faces.some(face => face.opacity >= 0.95);
            mesh.receiveShadow = true;
            for (const face of faces) {
                if (!shadowMaterials.has(face)) {
                    applyStudioShadows(face, footprints);
                    shadowMaterials.add(face);
                }
            }
        });
        parent.add(object);
        bounds.expandByObject(object);
    }
    function updateShadows() {
        footprints.value = fitStudioShadows(lights, components.visible ? bounds : boardBounds);
        shadowsDirty = true;
    }
    function reset(side) {
        if (!stage.clientWidth || !stage.clientHeight) return;
        framed = true;
        const visibleBounds = components.visible ? bounds : boardBounds;
        const center = visibleBounds.getCenter(new THREE.Vector3());
        const halfSize = visibleBounds.getSize(new THREE.Vector3()).multiplyScalar(0.5);
        const radius = Math.max(halfSize.length(), 0.01);
        const aspect = stage.clientWidth / (stage.clientHeight || 1) || 1;
        const sign = side === 'bottom' ? -1 : 1;
        const direction = new THREE.Vector3(0.28 * sign, -0.66, sign).normalize();
        const right = new THREE.Vector3().crossVectors(camera.up, direction).normalize();
        const up = new THREE.Vector3().crossVectors(direction, right);
        const tanFov = Math.tan(radians(camera.fov / 2));
        let distance = 0;
        for (const x of [-halfSize.x, halfSize.x]) {
            for (const y of [-halfSize.y, halfSize.y]) {
                for (const z of [-halfSize.z, halfSize.z]) {
                    const corner = new THREE.Vector3(x, y, z);
                    const extent = Math.max(Math.abs(corner.dot(right)) / aspect, Math.abs(corner.dot(up)));
                    distance = Math.max(distance, corner.dot(direction) + 1.1 * extent / tanFov);
                }
            }
        }
        camera.near = radius / 1000;
        camera.far = Math.max(distance, radius) * 100;
        camera.updateProjectionMatrix();
        camera.position.copy(direction).multiplyScalar(distance).add(center);
        controls.target.copy(center);
        controls.minDistance = radius * 0.015;
        controls.maxDistance = distance * 10;
        controls.update();
        render();
    }
    const missing = new Set(data.missing);
    const selectionPhase = { value: -1 };
    let occlusion, detachProbe;
    let occlusionProgress = 0;
    function setComponentsVisible(visible) {
        if (components.visible === visible) return;
        components.visible = visible;
        highlights.visible = visible;
        if (occlusion) occlusion.strength.value = visible ? occlusionProgress : 0;
        updateShadows();
        render();
    }
    function addExtrusion(body) {
        const geometry = new THREE.ExtrudeGeometry(new THREE.Shape(vectors(body.outline)),
            { depth: body.endZ - body.baseZ, bevelEnabled: false });
        const mesh = new THREE.Mesh(geometry, bodyMaterial(body));
        mesh.userData.component = body.component;
        mesh.position.z = body.bottom ? -body.endZ : data.thickness + body.baseZ;
        addObject(components, mesh);
    }
    try {
        surfaces = await Promise.all([data.top, data.bottom].map((side, i) =>
            boardSurface(side, data.width, data.height, i === 1, renderer, render, selectionPhase)));
        addObject(assembly, boardMesh(data, surfaces));
        boardBounds.copy(bounds);
        for (const body of data.bodies)
            if (body.model < 0 && body.outline) addExtrusion(body);
        updateShadows();
        resize.observe(stage);
        reset(stage.dataset.side);
        onInteractive?.({ reset, setComponentsVisible });
        const { attachBoardProbe } = await import('./altium-board-probe.js');
        detachProbe = attachBoardProbe(stage, camera, highlights, components, data, surfaces, render, selectionPhase, controls.pick);
        const materials = new Map();
        const notes = [];
        if (data.bodies.some(body => body.model >= 0)) status('Loading STEP models…');
        await importStepModels(url, data.revision, data.bodies, (bodies, result) => {
            if (result.error) {
                for (const body of bodies) {
                    if (body.outline) addExtrusion(body);
                    else missing.add(body.name);
                }
            } else {
                const meshes = result.meshes.map(mesh => ({ geometry: meshGeometry(mesh), groups: mesh.groups }));
                for (const body of bodies) addObject(components, placeModel(body, meshes, data.thickness, materials));
            }
            updateShadows();
            render();
        }, (done, total) => status('Importing STEP models: ' + done + ' / ' + total))
            .catch(error => notes.push('Could not load STEP models. ' + error.message));
        stage.dispatchEvent(new Event('board-probe-ready'));
        const visible = components.visible;
        components.visible = true;
        try {
            occlusion = applyBoardOcclusion(renderer, assembly, bounds, data.thickness);
        } finally {
            components.visible = visible;
        }
        // Start the fade after the first frame has compiled the final materials.
        render();
        const start = performance.now();
        function fadeOcclusion(now) {
            occlusionProgress = Math.min(1, (now - start) / 350);
            occlusion.strength.value = components.visible ? occlusionProgress : 0;
            render();
            if (occlusionProgress < 1) requestAnimationFrame(fadeOcclusion);
        }
        requestAnimationFrame(fadeOcclusion);
        if (data.outline.length < 3) notes.push('Board outline estimated from the layout bounds.');
        if (!data.hasStackThickness) notes.push('Board thickness estimated at ' + data.thickness + ' mm.');
        if (missing.size) notes.push('3D bodies unavailable: ' + [...missing].join(', '));
        return { reset, notice: notes.join(' ') };
    } catch (error) {
        detachProbe?.();
        clearTimeout(detailTimer);
        surfaces?.forEach(surface => surface.dispose());
        resize.disconnect();
        controls.dispose();
        occlusion?.dispose();
        lighting.dispose();
        renderer.dispose();
        stage.replaceChildren();
        throw error;
    }
}
