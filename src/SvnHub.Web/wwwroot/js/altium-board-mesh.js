import { artworkReader, boardArtworkTransform } from './altium-board-artwork.js';
import * as THREE from '../lib/three/three.module.min.js';
import { exposedCopper, solderMaskRoughness } from './altium-board-surface.js';
import { applySurfaceRelief, maskShoulderWidthMm, maskEdgeWeight } from './altium-mask-relief.js';

const finishes = {
    copper: exposedCopper,
    core: { roughness: 0.75 },
    silk: { roughness: 0.3, polygonOffset: true, polygonOffsetFactor: -1, polygonOffsetUnits: -1 },
    mask: { roughness: solderMaskRoughness }
};

// Consume the material groups of our own vector artwork. Keep the opening clip
// itself; the objects redrawn inside that clip only composite the textured view.
function layers(side, width, height, bottom, profile) {
    const svg = new DOMParser().parseFromString(side.artwork.trim(), 'image/svg+xml');
    const box = svg.documentElement.viewBox.baseVal;
    const world = boardArtworkTransform(box, width, height, bottom);
    const palette = {};
    const collect = artworkReader(svg.documentElement, world, palette);
    const group = (id) => svg.getElementById(id);
    const mask = group('soldermask');
    const clip = mask?.querySelector('[clip-path]');
    const id = clip?.getAttribute('clip-path').match(/^url\(#(.+)\)$/)?.[1];
    return {
        profile,
        board: profile ? [] : collect(group('substrate')),
        copper: collect(group('copper'), 'copper'),
        mask: collect(mask, 'mask', true),
        openings: collect(group(id), null, false, clip),
        silk: collect(group('silkscreen'), 'silk'),
        cutouts: profile ? [] : collect(group('cutouts')),
        palette,
        copperMm: side.copperMm,
        maskMm: side.maskMm
    };
}

export async function buildMeshSurface(data, bores, surfaces, coating) {
    const worker = new Worker(new URL('./altium-board-mesh-worker.js', import.meta.url));
    const group = new THREE.Group();
    try {
        for (const [i, side] of [data.top, data.bottom].entries()) {
            const bottom = i === 1;
            const layer = layers(side, data.width, data.height, bottom, data.profile);
            layer.profileCurves = data.profileCurves;
            const meshes = await new Promise((resolve, reject) => {
                worker.onerror = (e) => reject(new Error(e.message));
                worker.onmessage = ({ data }) =>
                    data.error ? reject(new Error(data.error)) : resolve(data.meshes);
                worker.postMessage({ layer, bores: bores[i] });
            });
            const color = (key, fallback) => new THREE.Color(layer.palette[key]?.color ?? fallback);
            const maskOpacity = side.maskOpacity ?? layer.palette.mask?.opacity ?? 1;
            const colors = {
                copper: color('copper', data.platingColor),
                core: color('substrate', data.coreColor),
                silk: color('silk', 0xffffff),
                mask: color('mask', data.coreColor)
            };
            const shoulderProfile = new THREE.Vector2(
                (bottom ? -1 : 1) * side.copperMm / maskShoulderWidthMm,
                maskEdgeWeight(side.copperMm, side.maskMm));
            for (const { name, positions, normals, indices, shoulder } of meshes) {
                if (name === 'mask' && maskOpacity === 0) continue;
                const geometry = new THREE.BufferGeometry();
                geometry.setAttribute('position', new THREE.BufferAttribute(positions, 3));
                geometry.setAttribute('normal', new THREE.BufferAttribute(normals, 3));
                if (shoulder) geometry.setAttribute('shoulder', new THREE.BufferAttribute(shoulder, 3, true));
                geometry.setIndex(new THREE.BufferAttribute(indices, 1));
                const material = new THREE.MeshStandardMaterial({
                    color: colors[name],
                    ...finishes[name],
                    ...(name === 'mask' && { opacity: maskOpacity, transparent: maskOpacity < 1, depthWrite: maskOpacity === 1 }),
                    side: THREE.DoubleSide
                });
                surfaces[i].applySelection(material);
                if (name === 'mask') applySurfaceRelief(material, shoulderProfile);
                if (name === 'copper') applySurfaceRelief(material);
                const mesh = new THREE.Mesh(geometry, material);
                mesh.userData.boardSide = i;
                mesh.userData.pcbLayer = { copper: bottom ? 32 : 1, silk: bottom ? 34 : 33, mask: bottom ? 38 : 37 }[name];
                // Heights in this mesh start at the laminate. Both outer layers
                // are already included in the nominal full stack thickness.
                mesh.position.z = bottom
                    ? side.copperMm + side.maskMm
                    : data.thickness - side.copperMm - side.maskMm;
                mesh.scale.z = bottom ? -1 : 1;
                if (name === 'mask' && material.transparent) {
                    mesh.renderOrder = -1;
                    coating?.addFilm(mesh, i, shoulderProfile);
                }
                if (name === 'copper' || name === 'core') coating?.applyToReceiver(material);
                group.add(mesh);
            }
        }
        return group;
    } catch (error) {
        group.traverse((mesh) => {
            mesh.geometry?.dispose();
            mesh.material?.dispose();
        });
        throw error;
    } finally {
        worker.terminate();
    }
}
