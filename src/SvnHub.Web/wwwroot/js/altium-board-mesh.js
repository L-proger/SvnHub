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
    const world = new DOMMatrix()
        .scale(bottom ? -1 : 1, -1)
        .translate(-width / 2, -height / 2)
        .scale(width / box.width, height / box.height);
    const palette = {};
    function collect(root, material, skipGroups = false, reference = root) {
        const records = [];
        if (!root) return records;
        function matrix(node) {
            return node.transform?.baseVal.consolidate()?.matrix ?? new DOMMatrix();
        }
        const ancestors = [];
        for (let node = reference.parentElement; node; node = node.parentElement) ancestors.unshift(node);
        const parent = ancestors.reduce((m, node) => m.multiply(matrix(node)), world);
        function visit(node, m, paint) {
            m = m.multiply(matrix(node));
            const attr = (name) => node.getAttribute(name);
            if (node.localName === 'g' || node.localName === 'clipPath') {
                for (const child of node.children)
                    if (!skipGroups || child.localName !== 'g') visit(child, m, paint);
                return;
            }
            const stroke = attr('stroke');
            const color = stroke ?? paint ?? attr('fill') ?? '';
            if (node.localName === 'use') {
                const glyph = svg.getElementById(attr('href').slice(1));
                if (glyph) visit(glyph, m, color);
                return;
            }
            const match = /var\(--([\w-]+),\s*(#[\da-f]+)/i.exec(color);
            // The SVG paints via bores over copper for the flat artwork. In the
            // mesh the shared barrel contour already cuts every physical layer.
            if (material === 'copper' && match?.[1] === 'drill') return;
            if (match) palette[match[1]] ??= { color: match[2], opacity: Number(attr('opacity') ?? 1) };
            let path;
            const num = (name) => Number(attr(name));
            switch (node.localName) {
                case 'path':
                    path = attr('d');
                    break;
                case 'line':
                    path = `M${num('x1')} ${num('y1')}L${num('x2')} ${num('y2')}`;
                    break;
                case 'polygon':
                case 'polyline':
                    path = 'M' + attr('points') + (node.localName === 'polygon' ? 'Z' : '');
                    break;
                case 'ellipse':
                case 'circle': {
                    const x = num('cx'),
                        y = num('cy'),
                        rx = num('rx') || num('r'),
                        ry = num('ry') || rx;
                    path = `M${x - rx} ${y}a${rx} ${ry} 0 1 0 ${2 * rx} 0a${rx} ${ry} 0 1 0 ${-2 * rx} 0Z`;
                    break;
                }
                case 'rect': {
                    const x = num('x'),
                        y = num('y'),
                        w = num('width'),
                        h = num('height');
                    const rx = Math.min(w / 2, num('rx') || num('ry')),
                        ry = Math.min(h / 2, num('ry') || rx);
                    const arc = `a${rx} ${ry} 0 0 1 `;
                    path =
                        rx && ry
                            ? `M${x + rx} ${y}h${w - 2 * rx}${arc}${rx} ${ry}v${h - 2 * ry}${arc}${-rx} ${ry}h${2 * rx - w}${arc}${-rx} ${-ry}v${2 * ry - h}${arc}${rx} ${-ry}Z`
                            : `M${x} ${y}h${w}v${h}h${-w}Z`;
                    break;
                }
                default:
                    throw new Error('Unsupported board artwork element: ' + node.localName);
            }
            records.push({
                path,
                arcSteps: attr('data-arc-steps')?.split(' ').map(Number),
                transform: [m.a, m.c, m.e, m.b, m.d, m.f, 0, 0, 1],
                subtract: !!material && match?.[1] !== material,
                evenOdd: attr('fill-rule') === 'evenodd',
                stroke: stroke ? num('stroke-width') : 0,
                round: attr('stroke-linecap') === 'round'
            });
        }
        visit(root, parent);
        return records;
    }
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
                mesh.userData.pcbLayer = { copper: bottom ? 32 : 1, silk: bottom ? 34 : 33, mask: bottom ? 38 : 37 }[name];
                // Heights in this mesh start at the laminate. Both outer layers
                // are already included in the nominal full stack thickness.
                mesh.position.z = bottom
                    ? side.copperMm + side.maskMm
                    : data.thickness - side.copperMm - side.maskMm;
                mesh.scale.z = bottom ? -1 : 1;
                if (name === 'mask' && material.transparent) coating?.addFilm(mesh, i, shoulderProfile);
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
