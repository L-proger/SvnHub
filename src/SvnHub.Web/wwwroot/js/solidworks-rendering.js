import * as THREE from '../lib/three/three.module.min.js';
import { RoomEnvironment } from '../lib/three/RoomEnvironment.js';
import { findFinish } from './solidworks-finishes.js';
import { writeSilhouette } from './solidworks/edges.js';

const defaultReflection = 0.22;

function phongRoughness(shininess) {
    // Convert the normalized Phong exponent to a half-vector exponent,
    // then match the GGX peak. Three.js squares perceptual roughness.
    const halfVectorExponent = 4 * (128 * shininess);
    return Math.pow(2 / (halfVectorExponent + 2), 0.25);
}

function surfaceRoughness(appearance, finish) {
    if (!finish) return phongRoughness(appearance.shininess);
    if (finish.spread == null || appearance.specularSpread == null) return finish.roughness;

    // Anchor the highlight at the matching PBR preset. Approximate edits
    // by the relative change in lobe width on the legacy scale.
    const saved = phongRoughness(1 - Math.fround(appearance.specularSpread));
    const original = phongRoughness(1 - Math.fround(finish.spread));
    return Math.min(1, finish.roughness * (saved / original));
}

export function surfaceMaterial(appearance) {
    if (!appearance) return new THREE.MeshStandardMaterial({
        color: 0xa8bed5, roughness: 0.52, envMapIntensity: defaultReflection,
        side: THREE.DoubleSide, shadowSide: THREE.BackSide,
    });
    const { rgb, diffuse, specular, emission, transparency, shader } = appearance;
    // The same engineering material can have painted and bare surfaces.
    const finish = findFinish(shader);
    const color = new THREE.Color(rgb);
    // An IOR of 1 is common even on opaque, glossy legacy appearances.
    // Map the conventional specular midpoint to 4% normal-incidence
    // reflectance and invert the Fresnel equation for a dielectric in air.
    const sqrtF0 = Math.sqrt(0.08 * specular);
    const ior = appearance.ior > 1 ? appearance.ior : finish?.ior ?? (1 + sqrtF0) / (1 - sqrtF0);
    return new THREE.MeshPhysicalMaterial({
        color: color.clone().multiplyScalar(finish?.metalness ? 1 : diffuse),
        emissive: color, emissiveIntensity: emission,
        metalness: finish?.metalness ?? 0,
        roughness: surfaceRoughness(appearance, finish),
        ior, specularColor: new THREE.Color(appearance.specularColor ?? 0xffffff),
        specularIntensity: specular === 0 ? 0 : finish?.specular ?? 1,
        clearcoat: finish?.clearcoat ?? 0, clearcoatRoughness: finish?.clearcoatRoughness ?? 0,
        envMapIntensity: appearance.reflectivity ?? defaultReflection,
        transparent: transparency > 0, opacity: 1 - transparency,
        depthWrite: transparency === 0, side: THREE.DoubleSide, shadowSide: THREE.BackSide,
    });
}

// Three.js enables shadow casting per mesh. Give translucent surfaces their
// own draw groups while keeping the same vertex and index buffers on the GPU.
export function surfaceMeshes(geometry, groups) {
    const meshes = new Map();
    for (const { start, count, material } of groups) {
        const surface = surfaceMaterial(material);
        let mesh = meshes.get(surface.transparent);
        if (!mesh) {
            const buffer = new THREE.BufferGeometry();
            buffer.setIndex(geometry.index);
            buffer.setAttribute('position', geometry.attributes.position);
            buffer.setAttribute('normal', geometry.attributes.normal);
            buffer.boundingSphere = geometry.boundingSphere;
            mesh = new THREE.Mesh(buffer, []);
            mesh.castShadow = !surface.transparent;
            mesh.receiveShadow = true;
            meshes.set(surface.transparent, mesh);
        }
        mesh.geometry.addGroup(start, count, mesh.material.length);
        mesh.material.push(surface);
    }
    return [...meshes.values()];
}

// Every triangle and line belongs to exactly one object. Split draw calls
// only at visibility transitions, leaving all GPU buffers and face IDs intact.
function drawSubset(buffer, stride, included, groups) {
    const indices = buffer.index.array;
    buffer.clearGroups();
    for (const { start, count, materialIndex } of groups) {
        const end = start + count;
        let i = start;
        while (i < end) {
            while (i < end && !included[indices[i]]) i += stride;
            const first = i;
            while (i < end && included[indices[i]]) i += stride;
            if (i > first) buffer.addGroup(first, i - first, materialIndex);
        }
    }
}

export function modelParts(geometry, meshes, outlines) {
    const originals = meshes.map(mesh => mesh.geometry.groups.slice());
    const all = [{ start: 0, count: geometry.index.count, materialIndex: 0 }];
    const buffer = new THREE.BufferGeometry();
    buffer.setAttribute('position', geometry.attributes.position);
    buffer.setIndex(geometry.index);
    buffer.boundingSphere = geometry.boundingSphere;
    const tint = new THREE.MeshBasicMaterial({
        color: 0x16caff, transparent: true, opacity: 0.55, depthWrite: false, toneMapped: false,
        side: THREE.DoubleSide, forceSinglePass: true,
        polygonOffset: true, polygonOffsetFactor: -1, polygonOffsetUnits: -1,
    });
    const highlight = new THREE.Mesh(buffer, [tint]);
    highlight.renderOrder = 1;
    highlight.visible = false;
    return {
        highlight,
        setSelection(selected) {
            highlight.visible = !!selected;
            if (selected) drawSubset(buffer, 3, selected, all);
        },
        setVisibility(visible) {
            meshes.forEach((mesh, i) => drawSubset(mesh.geometry, 3, visible, originals[i]));
            drawSubset(geometry, 3, visible, all);
            outlines?.setVisibility(visible);
        },
        dispose() {
            buffer.dispose();
            tint.dispose();
        },
    };
}

export function modelEdges(geometry, meshes, edges, adjacency) {
    const layer = new THREE.Group();
    const positions = geometry.attributes.position;
    const indices = geometry.index.array;
    const facing = new Uint8Array(indices.length / 3);
    const lines = new THREE.LineBasicMaterial({
        color: 0x14171a, transparent: true, depthWrite: false, toneMapped: false,
    });
    function segments(index, grouped = false) {
        const buffer = new THREE.BufferGeometry();
        buffer.setAttribute('position', positions);
        buffer.setIndex(index);
        buffer.boundingSphere = geometry.boundingSphere;
        const object = new THREE.LineSegments(buffer, grouped ? [lines] : lines);
        if (grouped) buffer.addGroup(0, index.count, 0);
        object.renderOrder = 2;
        layer.add(object);
        return buffer;
    }
    const fixed = segments(new THREE.BufferAttribute(edges, 1), true);
    const allEdges = fixed.groups.slice();
    const moving = segments(new THREE.BufferAttribute(new Uint32Array(adjacency.length), 1)
        .setUsage(THREE.DynamicDrawUsage));
    let silhouetteEye, visible;

    // Translucent surfaces normally leave depth untouched. After blending
    // them, write just their depth so rear edges stay behind the front wall.
    const depth = new THREE.MeshBasicMaterial({
        transparent: true, colorWrite: false, side: THREE.DoubleSide, forceSinglePass: true,
        polygonOffset: true, polygonOffsetFactor: 1, polygonOffsetUnits: 1,
    });
    for (const mesh of meshes) {
        if (!mesh.material[0].transparent) continue;
        const mask = new THREE.Mesh(mesh.geometry, mesh.material.map(() => depth));
        mask.renderOrder = 1;
        layer.add(mask);
    }
    return {
        layer,
        setVisibility(mask) {
            visible = mask;
            drawSubset(fixed, 2, visible, allEdges);
            silhouetteEye = null;
        },
        setEnabled(enabled) {
            layer.visible = enabled;
            for (const mesh of meshes) {
                for (const material of mesh.material) {
                    material.polygonOffset = enabled;
                    material.polygonOffsetFactor = 1;
                    material.polygonOffsetUnits = 1;
                }
            }
        },
        update(eye, rotating = false) {
            if (!layer.visible || !adjacency.length) return;
            if (rotating) {
                moving.setDrawRange(0, 0);
                silhouetteEye = null;
                return;
            }
            // Moving a clipping plane only changes visibility on the GPU.
            if (silhouetteEye?.equals(eye)) return;
            silhouetteEye ??= new THREE.Vector3();
            silhouetteEye.copy(eye);
            const count = writeSilhouette(positions.array, indices, adjacency, eye, facing, moving.index.array, visible);
            moving.setDrawRange(0, count);
            if (count) {
                moving.index.addUpdateRange(0, count);
                moving.index.needsUpdate = true;
            }
        },
        dispose() {
            fixed.dispose();
            moving.dispose();
            depth.dispose();
            lines.dispose();
        },
    };
}

function studioEnvironment(renderer) {
    const room = new RoomEnvironment();
    // Vertical strip lights give curved surfaces continuous reflections
    // between the room's overhead softboxes. Dimensions are at unit distance.
    const plane = new THREE.PlaneGeometry();
    function strip(x, y, z, width, height, radiance) {
        const color = new THREE.Color().setScalar(radiance);
        const panel = new THREE.Mesh(plane, new THREE.MeshBasicMaterial({ color }));
        panel.position.set(x, y, z).normalize();
        panel.lookAt(0, 0, 0);
        panel.scale.set(width, height, 1);
        room.add(panel);
    }
    strip(1, 0, 0.1, 0.10, 1.35, 18);
    strip(-1, 0.25, -0.2, 0.12, 1.1, 24);
    strip(0.5, -0.12, -1, 0.10, 1.4, 46);

    const generator = new THREE.PMREMGenerator(renderer);
    try {
        return generator.fromScene(room, 0.02, 0.1, 100, { size: 128 });
    } finally {
        generator.dispose();
        room.dispose();
    }
}

export function lightStudio(renderer, scene, radius, meshes) {
    renderer.toneMapping = THREE.NeutralToneMapping;
    const environment = studioEnvironment(renderer);
    // Bind the same map directly so each surface keeps its own reflection
    // strength. A scene-wide environment would override envMapIntensity.
    for (const mesh of meshes) {
        for (const material of mesh.material) material.envMap = environment.texture;
    }

    const key = new THREE.DirectionalLight(0xfff9f2, 2.35);
    key.position.set(-4, 6, 3.6).setLength(3 * radius);
    const rim = new THREE.DirectionalLight(0xe1edff, 1.35);
    rim.position.set(1.2, 1, -4);
    // Diffuse fill also reaches surfaces with environment reflections disabled.
    scene.add(key, rim, new THREE.AmbientLight(0xffffff, 0.35));

    if (meshes.some(mesh => mesh.castShadow)) {
        // Rebuild on the first frame and whenever the set of visible parts changes.
        renderer.shadowMap.enabled = true;
        renderer.shadowMap.type = THREE.PCFShadowMap;
        renderer.shadowMap.autoUpdate = false;
        renderer.shadowMap.needsUpdate = true;
        key.castShadow = true;
        const shadow = key.shadow;
        shadow.camera = new THREE.OrthographicCamera(-radius, radius, radius, -radius, radius, 5 * radius);
        shadow.mapSize.setScalar(2048);
        shadow.radius = 2;
        shadow.intensity = 0.85;
        shadow.normalBias = radius / 1200;
        shadow.bias = -0.0001;
    }

    return () => {
        environment.dispose();
        key.dispose();
        rim.dispose();
    };
}
