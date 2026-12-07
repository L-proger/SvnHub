import { forEachProfileCurveEdge } from './altium-board-profile.js';
import * as THREE from '../lib/three/three.module.min.js';
import { BoardControls, fitBoardClipPlanes } from './altium-board-controls.js';
import { studioEnvironment, studioLights, fitStudioShadows, applyStudioShadows, applyBoardOcclusion } from './altium-board-lighting.js';
import { boardSurface, exposedCopper } from './altium-board-surface.js';
import { importStepModels } from './altium-step-pool.js';
import { sceneStats } from './altium-scene-stats.js';
import { surfaceLayerCss } from './altium-board-layers.js';
import { applySelectionDimming } from './altium-board-selection.js';
import { sceneRuler } from './altium-board-ruler-3d.js';

const radians = THREE.MathUtils.degToRad;
const vectors = points => points.map(([x, y]) => new THREE.Vector2(x, y));
const boreKind = { square: 1, slot: 2, via: 3 };

function drillPath(hole, wallNormals) {
    const radius = hole.diameter / 2;
    const rotation = radians(hole.rotation);
    let points = [];
    if (hole.kind === boreKind.square) {
        points = vectors([[-radius, -radius], [-radius, radius], [radius, radius], [radius, -radius]]);
    } else {
        const offset = hole.kind === boreKind.slot ? Math.max(0, (hole.length - hole.diameter) / 2) : 0;
        // An open contour with no duplicate seam vertices, shared by the faces and the wall normals.
        // Limit the chord error in mm and keep vertices at all four quadrant extrema.
        const via = hole.kind === boreKind.via;
        const maxChordError = via ? 0.002 : 0.0005;
        const quadrantSegments = Math.max(via ? 4 : 8, Math.ceil(Math.PI / (4 *
            Math.acos(1 - Math.min(1, maxChordError / radius)))));
        const halfSegments = 2 * quadrantSegments;
        for (const sign of [1, -1]) {
            for (let i = 0; i < halfSegments + (offset > 0 ? 1 : 0); i++) {
                const angle = i * Math.PI / halfSegments - sign * Math.PI / 2;
                points.push(new THREE.Vector2(sign * offset + radius * Math.cos(angle), radius * Math.sin(angle)));
                if (wallNormals) wallNormals.push(new THREE.Vector2(-Math.cos(angle + rotation), -Math.sin(angle + rotation)));
            }
        }
    }
    const origin = new THREE.Vector2(...hole.position);
    const zero = new THREE.Vector2();
    return new THREE.Path(points.map(p => p.rotateAround(zero, rotation).add(origin)));
}

function maskCaps(ring, cap) {
    if (cap === true) return [new THREE.Shape(ring)];
    if (!cap?.length) return [];
    const paths = new THREE.ShapePath();
    let outerArea = 0;
    for (const ring of cap) {
        if (ring.length < 3) continue;
        paths.moveTo(...ring[0]);
        for (let i = 1; i < ring.length; i++) paths.lineTo(...ring[i]);
        paths.currentPath.closePath();
        const area = THREE.ShapeUtils.area(vectors(ring));
        if (Math.abs(area) > Math.abs(outerArea)) outerArea = area;
    }
    return paths.toShapes(outerArea > 0);
}

// Wind the outline with solid material on its left, and hole contours the other way.
// Each wall is built from its own contour and carries that feature's material.
function appendWalls(batch, points, low, high, interior, vertexNormals, curveEdges) {
    const ring = points.slice();
    if (ring.length > 1 && ring[0].equals(ring.at(-1))) ring.pop();
    if (ring.length < 3) return;
    const reversed = THREE.ShapeUtils.isClockWise(ring) !== interior;
    if (reversed) {
        ring.reverse();
        vertexNormals = vertexNormals?.slice().reverse();
    }
    for (let i = 0; i < ring.length; i++) {
        const j = (i + 1) % ring.length, a = ring[i], b = ring[j];
        if (a.equals(b)) continue;
        let na = vertexNormals?.[i] ?? new THREE.Vector2(b.y - a.y, a.x - b.x).normalize();
        let nb = vertexNormals?.[j] ?? na;
        const edge = curveEdges?.get(reversed ? b : a);
        if (edge) {
            const first = edge[reversed ? 1 : 0], last = edge[reversed ? 0 : 1];
            const sign = na.dot(first) >= 0 ? 1 : -1;
            na = first.clone().multiplyScalar(sign);
            nb = last.clone().multiplyScalar(sign);
        }
        batch.positions.push(a.x, a.y, low, b.x, b.y, low, b.x, b.y, high,
                             a.x, a.y, low, b.x, b.y, high, a.x, a.y, high);
        batch.normals.push(na.x, na.y, 0, nb.x, nb.y, 0, nb.x, nb.y, 0,
                           na.x, na.y, 0, nb.x, nb.y, 0, na.x, na.y, 0);
    }
}

function boardFace(geometry, width, height, z, bottom) {
    const { position, uv } = geometry.attributes;
    for (let i = 0; i < position.count; i++)
        uv.setXY(i, 0.5 + (bottom ? -1 : 1) * position.getX(i) / width, 0.5 + position.getY(i) / height);
    if (bottom) {
        const indices = geometry.index.array;
        for (let i = 0; i < indices.length; i += 3) [indices[i], indices[i + 1]] = [indices[i + 1], indices[i]];
        geometry.computeVertexNormals();
    }
    return geometry.translate(0, 0, z);
}

function containsPoint(ring, x, y) {
    let inside = false;
    for (let i = 0, j = ring.length - 1; i < ring.length; j = i++) {
        const a = ring[i], b = ring[j];
        if ((a.y > y) !== (b.y > y) && x < a.x + (b.x - a.x) * (y - a.y) / (b.y - a.y)) inside = !inside;
    }
    return inside;
}

// The boundary is the result of a polygon difference. Pair its shells and holes
// by containment, so a route can notch the perimeter, split the PCB or leave an island.
function boardIslands(contours) {
    const rings = contours.filter(points => points.length >= 3).map(points => {
        return { points, area: Math.abs(THREE.ShapeUtils.area(points)), depth: 0 };
    }).sort((a, b) => b.area - a.area);
    const islands = [];
    for (let i = 0; i < rings.length; i++) {
        const ring = rings[i], p = ring.points[0];
        let parent;
        for (let j = i - 1; j >= 0; j--) {
            if (containsPoint(rings[j].points, p.x, p.y)) { parent = rings[j]; break; }
        }
        ring.depth = parent ? parent.depth + 1 : 0;
        if (ring.depth % 2) parent.island.holes.push(ring.points);
        else {
            ring.island = { outline: ring.points, holes: [] };
            islands.push(ring.island);
        }
    }
    return islands;
}

// Keep the parsed footprint and drill contours for both the interactive hull and the optional relief mesh.
export function boardBody(data) {
    const { width, height } = data;
    const rectangle = [[-width/2,-height/2], [width/2,-height/2], [width/2,height/2], [-width/2,height/2]];
    const profile = data.profile ?? [data.outline.length >= 3 ? data.outline : rectangle, ...data.cutouts];
    const contours = profile.map(vectors);
    const curveEdges = new Map();
    forEachProfileCurveEdge(contours, data.profileCurves, (a, b, start, end) =>
        curveEdges.set(a, [new THREE.Vector2(...start), new THREE.Vector2(...end)]));
    const islands = boardIslands(contours);
    const drills = new Map();
    function contour(hole) {
        if (drills.has(hole)) return drills.get(hole);
        const [x, y] = hole.position;
        const owner = islands.findIndex(island => containsPoint(island.outline, x, y)
            && !island.holes.some(ring => containsPoint(ring, x, y)));
        let result;
        if (owner >= 0) {
            const wallNormals = hole.kind === boreKind.square ? undefined : [];
            const path = drillPath(hole, wallNormals);
            result = { owner, path, ring: path.getPoints(), wallNormals };
        }
        drills.set(hole, result);
        return result;
    }
    const build = (surfaces, bores, board, revealDrills) => boardMesh(data, islands, curveEdges, contour, surfaces, bores, board, revealDrills);
    build.apertures = (bottom, maskVisible) => {
        const apertures = [];
        for (const hole of data.holes) {
            if ((bottom ? hole.floorZ : hole.ceilingZ) != null) continue;
            const cap = maskVisible && (bottom ? hole.bottomCap : hole.topCap);
            if (cap === true) continue;
            const drill = contour(hole);
            if (drill) apertures.push([drill.ring.map(p => p.toArray()), ...(cap || [])]);
        }
        return apertures;
    };
    return build;
}

function boardMesh(data, islands, curveEdges, contour, surfaces, bores, board = new THREE.Group(), revealDrills = false) {
    const { width, height, thickness } = data;
    const facesFor = () => islands.map(island => {
        const shape = new THREE.Shape(island.outline);
        shape.holes = island.holes.map(points => new THREE.Path(points));
        return shape;
    });
    const top = surfaces && facesFor(), bottom = surfaces && facesFor();
    const core = { positions: [], normals: [] }, plating = { positions: [], normals: [] };
    const low = surfaces ? 0 : data.bottom.maskMm + data.bottom.copperMm;
    const high = surfaces ? thickness : thickness - data.top.maskMm - data.top.copperMm;
    for (const island of islands) {
        appendWalls(core, island.outline, low, high, false, null, curveEdges);
        for (const ring of island.holes) appendWalls(core, ring, low, high, true, null, curveEdges);
    }
    const caps = [[], []];
    let hasBlind = false;
    // A sealed bore can be seen through the mesh's translucent mask. The
    // composited texture already contains the appearance of both closed ends.
    const holes = surfaces && !revealDrills ? data.holes.filter(hole =>
        (hole.ceilingZ == null && hole.topCap !== true) || (hole.floorZ == null && hole.bottomCap !== true)) : data.holes;
    for (const hole of holes) {
        const drill = contour(hole);
        if (!drill) continue;
        const { owner, path, ring, wallNormals } = drill;
        if (surfaces) {
            caps[0].push(...maskCaps(ring, hole.topCap));
            caps[1].push(...maskCaps(ring, hole.bottomCap));
        }
        const batch = hole.plated ? plating : core;
        if (top && hole.ceilingZ == null) top[owner].holes.push(path);
        if (bottom && hole.floorZ == null) bottom[owner].holes.push(path);
        appendWalls(batch, ring, hole.floorZ ?? low, hole.ceilingZ ?? high, true, wallNormals);
        if (bores) {
            const points = ring.map(p => p.toArray());
            const normals = wallNormals && new Float32Array(2 * wallNormals.length);
            wallNormals?.forEach((normal, j) => normal.toArray(normals, j * 2));
            for (const [i, cap] of [hole.topCap, hole.bottomCap].entries())
                if ((i ? hole.floorZ : hole.ceilingZ) == null)
                    bores[i].push({ ring: points, normals, cap: cap === true ? [points] : cap });
        }
        if (hole.floorZ != null || hole.ceilingZ != null) {
            // A blind drill ends on its landing layer. Its far surface stays intact.
            hasBlind = true;
            const z = hole.floorZ ?? hole.ceilingZ;
            const up = hole.floorZ != null;
            const [x, y] = hole.position;
            const floorRing = THREE.ShapeUtils.isClockWise(ring) === up ? ring.slice().reverse() : ring;
            for (let i = 0; i < ring.length; i++) {
                const a = floorRing[i], b = floorRing[(i + 1) % floorRing.length];
                batch.positions.push(x, y, z, a.x, a.y, z, b.x, b.y, z);
                const nz = up ? 1 : -1;
                batch.normals.push(0, 0, nz, 0, 0, nz, 0, 0, nz);
            }
        }
    }

    for (const batch of [core, plating]) {
        if (!batch.positions.length) continue;
        const geometry = new THREE.BufferGeometry();
        geometry.setAttribute('position', new THREE.Float32BufferAttribute(batch.positions, 3));
        geometry.setAttribute('normal', new THREE.Float32BufferAttribute(batch.normals, 3));
        const material = new THREE.MeshStandardMaterial(batch === plating
            ? { color: data.platingColor, ...exposedCopper }
            : { color: data.coreColor, roughness: 0.75 });
        board.add(new THREE.Mesh(geometry, material));
    }

    if (!surfaces) return board;
    const topGeometry = new THREE.ShapeGeometry(top);
    const faces = [topGeometry, hasBlind ? new THREE.ShapeGeometry(bottom) : topGeometry.clone()];
    for (const [side, membranes] of caps.entries()) {
        const z = side === 0 ? thickness : 0;
        const material = surfaces[side].material;
        const face = new THREE.Mesh(boardFace(faces[side], width, height, z, side === 1), material);
        face.userData.boardSide = side;
        board.add(face);
        if (membranes.length) {
            material.side = THREE.DoubleSide;
            const cap = new THREE.Mesh(boardFace(new THREE.ShapeGeometry(membranes), width, height, z, side === 1), material);
            cap.userData.pcbLayer = side ? 38 : 37;
            cap.userData.boardSide = side;
            board.add(cap);
        }
    }
    return board;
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
    const material = new THREE.MeshPhysicalMaterial({ color, opacity, transparent: opacity < 1,
        visible: opacity > 0, depthWrite: opacity === 1, side: THREE.DoubleSide,
        roughness: THREE.MathUtils.clamp(style.roughness ?? 0.44, 0.02, 1),
        specularIntensity: THREE.MathUtils.clamp(style.specular ?? 0.5, 0, 1),
        specularColor: style.specularColor
            ? new THREE.Color().setRGB(...style.specularColor, THREE.SRGBColorSpace) : 0xffffff });
    if (style.ambient !== undefined || style.diffuse !== undefined || style.specular !== undefined) {
        if (style.specular !== undefined) material.defines.STEP_SPECULAR_REFLECTANCE = 1;
        material.onBeforeCompile = shader => {
            shader.uniforms.stepDiffuseWeights = { value: new THREE.Vector2(
                THREE.MathUtils.clamp(style.diffuse ?? 1, 0, 1),
                THREE.MathUtils.clamp(style.ambient ?? 1, 0, 1)) };
            shader.fragmentShader = shader.fragmentShader
                .replace('#include <common>', '#include <common>\nuniform vec2 stepDiffuseWeights;')
                .replace('#include <lights_physical_fragment>', `#include <lights_physical_fragment>
                    #ifdef STEP_SPECULAR_REFLECTANCE
                        // Use the authored reflection as GGX F0. Three's default
                        // dielectric interface would attenuate it by a further 0.04.
                        material.specularColor = specularColor * specularIntensity;
                    #endif`)
                .replace('#include <lights_fragment_end>', `#include <lights_fragment_end>
                    reflectedLight.directDiffuse *= stepDiffuseWeights.x;
                    reflectedLight.indirectDiffuse *= stepDiffuseWeights.y;`);
        };
    }
    return material;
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

export async function createBoardView(stage, url, status, onInteractive, onCameraChange) {
    const response = await fetch(url, { credentials: 'same-origin' });
    if (!response.ok) throw new Error('Board data: HTTP ' + response.status);
    const data = await response.json();
    const visibleBodies = data.bodies.filter(body => body.opacity !== 0);
    const renderer = new THREE.WebGLRenderer({ antialias: true });
    renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
    renderer.toneMapping = THREE.ACESFilmicToneMapping;
    renderer.toneMappingExposure = 0.86;
    renderer.shadowMap.enabled = true;
    renderer.shadowMap.type = THREE.PCFShadowMap;
    renderer.shadowMap.autoUpdate = false;
    stage.prepend(renderer.domElement);
    const scene = new THREE.Scene();
    const wireframeToggle = stage.querySelector('[data-board-wireframe]');
    const wireMaterial = new THREE.MeshBasicMaterial({ color: 0xb4dbed, wireframe: true, toneMapped: false });
    const wireBackground = new THREE.Color(0x18222b);
    const assembly = new THREE.Group();
    scene.add(assembly);
    const components = new THREE.Group();
    assembly.add(components);
    const blendedParts = [[], []];
    const partOrder = [0, 0];
    const highlights = new THREE.Group();
    scene.add(highlights);
    const inspection = new THREE.Group();
    scene.add(inspection);
    let layerState = { hidden: new Set(), overlays: [] };
    const inspectionMeshes = new Map();
    const camera = new THREE.PerspectiveCamera(35, 1, 0.01, 1000);
    camera.up.set(0, 1, 0);
    const buildBody = boardBody(data);
    let allTexturedDrills = false;
    const texturedBoard = new THREE.Group();
    const controls = new BoardControls(camera, renderer.domElement, texturedBoard, components, data);
    const bounds = new THREE.Box3();
    const boardBounds = new THREE.Box3();
    const partBounds = [boardBounds];
    let shadowsDirty = false;
    function render() {
        if (!stage.clientWidth || !stage.clientHeight) return;
        fitBoardClipPlanes(camera, components.visible ? bounds : boardBounds, components.visible ? partBounds : null);
        // A board-wide film cannot be Z-sorted against individual chips by its centre.
        // Composite far-side parts, then the film (order -1), then camera-side parts.
        for (let side = 0; side < 2; side++) {
            const behindFilm = side ? camera.position.z > 0 : camera.position.z < data.thickness;
            const order = geometryActive && behindFilm ? -2 : 0;
            if (partOrder[side] !== order) {
                partOrder[side] = order;
                for (const mesh of blendedParts[side]) mesh.renderOrder = order;
            }
        }
        if (scene.overrideMaterial === wireMaterial) {
            renderer.render(scene, camera);
        } else {
            if (shadowsDirty) renderer.shadowMap.needsUpdate = true;
            if (geometryActive && coating) coating.render(scene, camera);
            else renderer.render(scene, camera);
            shadowsDirty = false;
        }
        stats?.frame();
    }
    let surfaces, geometryBoard, coating, geometryActive = false;
    let detailTimer;
    function scheduleDetail() {
        if (scene.overrideMaterial || geometryActive || detailTimer || !surfaces || !stage.clientWidth || !stage.clientHeight) return;
        detailTimer = setTimeout(() => {
            detailTimer = null;
            const bottom = camera.position.z < 0;
            const z = bottom ? 0 : data.thickness;
            surfaces[bottom ? 0 : 1].clearDetail();
            surfaces[bottom ? 1 : 0].detailForCamera(camera, z, controls.inspectionPoint);
        }, 100);
    }
    function pauseDetail() {
        clearTimeout(detailTimer);
        detailTimer = null;
        surfaces?.forEach(surface => surface.pauseDetail());
    }
    function onModeChange() {
        if (stage.hidden) pauseDetail();
    }
    stage.addEventListener('board-mode-change', onModeChange);
    function updateView() {
        render();
        onCameraChange?.();
        scheduleDetail();
    }
    controls.addEventListener('change', updateView);
    // A zoom gesture can select a new point even at the travel limit.
    controls.addEventListener('end', scheduleDetail);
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
    scene.environmentIntensity = 1.1;
    function applyWireframe() {
        const enabled = wireframeToggle?.checked;
        scene.overrideMaterial = enabled ? wireMaterial : null;
        scene.background = enabled ? wireBackground : lighting.texture;
        if (enabled) pauseDetail();
    }
    function onWireframeChange() {
        applyWireframe();
        updateView();
    }
    applyWireframe();
    wireframeToggle?.addEventListener('change', onWireframeChange);
    scene.backgroundBlurriness = 0.46;
    scene.backgroundIntensity = 0.62;
    const lights = studioLights(scene);
    const footprints = { value: [] };
    const selectionActive = { value: false };
    const shadowMaterials = new WeakSet();
    let hasShadowCasters = false;
    function addObject(parent, object, bottom) {
        object.traverse(mesh => {
            if (!mesh.isMesh) return;
            const faces = Array.isArray(mesh.material) ? mesh.material : [mesh.material];
            if (parent === components && faces.some(face => face.visible && face.transparent)) {
                const side = bottom ? 1 : 0;
                blendedParts[side].push(mesh);
                mesh.renderOrder = partOrder[side];
            }
            mesh.castShadow = parent === components && faces.some(face => face.opacity >= 0.95);
            hasShadowCasters ||= mesh.castShadow;
            mesh.receiveShadow = true;
            for (const face of faces) {
                if (!shadowMaterials.has(face)) {
                    applySelectionDimming(face, selectionActive);
                    applyStudioShadows(face, footprints);
                    shadowMaterials.add(face);
                }
            }
        });
        parent.add(object);
        if (parent === components) {
            const box = new THREE.Box3().setFromObject(object);
            partBounds.push(box);
            bounds.union(box);
        } else {
            bounds.expandByObject(object);
        }
    }
    function updateShadows() {
        const castShadows = components.visible && hasShadowCasters;
        footprints.value = fitStudioShadows(lights, components.visible ? bounds : boardBounds, boardBounds, castShadows);
        shadowsDirty = castShadows;
    }
    function reset(side) {
        if (!stage.clientWidth || !stage.clientHeight) return;
        framed = true;
        const visibleBounds = components.visible ? bounds : boardBounds;
        const center = boardBounds.getCenter(new THREE.Vector3());
        const { min, max } = visibleBounds;
        camera.aspect = stage.clientWidth / stage.clientHeight;
        const sign = side === 'bottom' ? -1 : 1;
        // Frame protruding components while keeping the PCB itself centred.
        const halfWidth = Math.max(center.x - min.x, max.x - center.x);
        const halfHeight = Math.max(center.y - min.y, max.y - center.y);
        const depth = sign > 0 ? max.z - center.z : center.z - min.z;
        const distance = depth + 1.1 * Math.max(halfWidth / camera.aspect, halfHeight) / Math.tan(radians(camera.fov / 2));
        camera.updateProjectionMatrix();
        camera.position.set(center.x, center.y, center.z + sign * distance);
        controls.target.copy(center);
        controls.inspectionPoint = null;
        controls.minDistance = 0.5; // mm of optical depth at the inspected surface
        controls.maxDistance = distance * 10;
        controls.update();
        render();
    }
    const missing = new Set(data.missing);
    const selectionPhase = { value: -1 };
    let occlusion, detachProbe;
    const statsPanel = stage.querySelector('[data-scene-stats]');
    const stats = statsPanel && sceneStats(statsPanel, scene, () => [
        lighting.texture, ...lights.flatMap(light => [light.shadow.map?.texture, light.shadow.map?.depthTexture]),
        ...(surfaces ?? []).flatMap(surface => surface.textures()), ...(occlusion?.textures ?? []),
        ...(geometryActive && coating ? coating.textures : []), ...inspection.children.map(m => m.material.map)
    ]);
    let occlusionProgress = 0;
    function applySurfaceLayers() {
        if (!allTexturedDrills && (layerState.hidden.has(37) || layerState.hidden.has(38))) {
            // The fast initial hull skips completely tented vias. Expand it once, on inspection.
            for (const mesh of [...texturedBoard.children]) {
                mesh.geometry.dispose();
                if (!surfaces.some(s => s.material === mesh.material)) mesh.material.dispose();
                texturedBoard.remove(mesh);
            }
            buildBody(surfaces, undefined, texturedBoard, true);
            addObject(assembly, texturedBoard);
            if (occlusion) texturedBoard.traverse(m => {
                if (m.material && !surfaces.some(s => s.material === m.material)) occlusion.apply(m.material);
            });
            allTexturedDrills = true;
        }
        for (const mesh of texturedBoard.children) {
            if (mesh.userData.pcbLayer) mesh.visible = !layerState.hidden.has(mesh.userData.pcbLayer);
        }
        if (geometryActive) {
            geometryBoard.traverse(mesh => {
                if (mesh.userData.pcbLayer != null) mesh.visible = !layerState.hidden.has(mesh.userData.pcbLayer);
            });
            coating?.setLayers(layerState.hidden);
        } else {
            surfaces.forEach((surface, i) => surface.setLayerStyle(surfaceLayerCss(layerState.hidden, i === 1))
                .then(changed => { if (changed) scheduleDetail(); })
                .catch(error => status('Could not update board layers. ' + error.message)));
        }
    }
    function setLayers(state) {
        layerState = state;
        applySurfaceLayers();
        const visible = new Set(state.overlays.map(layer => layer.id));
        for (const [id, mesh] of inspectionMeshes) {
            if (visible.has(id)) continue;
            inspection.remove(mesh);
            mesh.material.map.dispose();
            mesh.material.dispose();
            mesh.geometry.dispose();
            inspectionMeshes.delete(id);
        }
        for (const [order, layer] of state.overlays.entries()) {
            const current = inspectionMeshes.get(layer.id);
            if (current) { current.renderOrder = 10 + order; continue; }
            // Technical artwork is an inspection overlay, visible through the stack.
            // Keep its physical Z where the document supplies one.
            const texture = new THREE.TextureLoader().load(layer.url, render, undefined, () => {
                const failed = inspectionMeshes.get(layer.id);
                if (failed?.material.map !== texture) return;
                status('Could not display ' + layer.name + '.');
                inspection.remove(failed);
                failed.geometry.dispose(); failed.material.dispose(); texture.dispose();
                inspectionMeshes.delete(layer.id);
            });
            texture.colorSpace = THREE.SRGBColorSpace;
            texture.anisotropy = Math.min(8, renderer.capabilities.getMaxAnisotropy());
            const material = new THREE.MeshBasicMaterial({ map: texture, transparent: true, side: THREE.DoubleSide,
                depthWrite: false, depthTest: false, toneMapped: false, opacity: layer.group === 'Dielectrics' ? 0.45 : 1 });
            material.forceSinglePass = true;
            material.allowOverride = false;
            const mesh = new THREE.Mesh(new THREE.PlaneGeometry(layer.width, layer.height), material);
            mesh.position.set(layer.x, layer.y, layer.z ?? data.thickness);
            mesh.userData.pcbLayer = layer.id;
            mesh.renderOrder = 10 + order;
            inspection.add(mesh);
            inspectionMeshes.set(layer.id, mesh);
        }
        render();
    }
    function setComponentsVisible(visible) {
        if (components.visible === visible) return;
        components.visible = visible;
        highlights.visible = visible;
        if (occlusion) occlusion.strength.value = visible ? occlusionProgress : 0;
        updateShadows();
        render();
    }
    async function setGeometryVisible(visible) {
        if (visible && !geometryBoard) {
            const { buildMeshSurface } = await import('./altium-board-mesh.js');
            const bores = [[], []];
            const walls = buildBody(null, bores);
            try {
                if ([data.top, data.bottom].some(s => s.maskOpacity > 0 && s.maskOpacity < 1) &&
                    renderer.extensions.has('EXT_color_buffer_float')) {
                    const { boardCoating } = await import('./altium-board-coating.js');
                    coating = boardCoating(renderer);
                    walls.traverse(m => { if (m.isMesh) coating.applyToReceiver(m.material); });
                }
                walls.add(await buildMeshSurface(data, bores, surfaces, coating));
            } catch (error) {
                coating?.dispose();
                coating = undefined;
                walls.traverse(m => { m.geometry?.dispose(); m.material?.dispose(); });
                throw error;
            }
            addObject(assembly, walls);
            if (occlusion) walls.traverse(m => { if (m.material) occlusion.apply(m.material); });
            geometryBoard = walls;
        }
        geometryActive = visible;
        texturedBoard.visible = !visible;
        if (geometryBoard) geometryBoard.visible = visible;
        applySurfaceLayers();
        if (!visible) coating?.releaseBuffers();
        clearTimeout(detailTimer);
        detailTimer = null;
        if (visible) surfaces.forEach(surface => surface.clearDetail());
        updateView();
    }
    function addExtrusion(body) {
        const geometry = new THREE.ExtrudeGeometry(new THREE.Shape(vectors(body.outline)),
            { depth: body.endZ - body.baseZ, bevelEnabled: false });
        const mesh = new THREE.Mesh(geometry, bodyMaterial(body));
        mesh.userData.component = body.component;
        mesh.position.z = body.bottom ? -body.endZ : data.thickness + body.baseZ;
        addObject(components, mesh, body.bottom);
    }
    try {
        surfaces = await Promise.all([data.top, data.bottom].map((side, i) =>
            boardSurface(side, data.width, data.height, i === 1, renderer, render, selectionPhase)));
        buildBody(surfaces, undefined, texturedBoard);
        addObject(assembly, texturedBoard);
        if (bounds.isEmpty()) {
            bounds.min.set(-data.width / 2, -data.height / 2, 0);
            bounds.max.set(data.width / 2, data.height / 2, data.thickness);
        }
        boardBounds.copy(bounds);
        for (const body of visibleBodies)
            if (body.model < 0 && body.outline) addExtrusion(body);
        updateShadows();
        resize.observe(stage);
        reset(stage.dataset.side);
        onInteractive?.({ reset, setComponentsVisible, setGeometryVisible, setLayers,
            ruler: sceneRuler(camera, renderer.domElement, assembly, texturedBoard, data, () => layerState.hidden, buildBody.apertures) });
        const { attachBoardProbe } = await import('./altium-board-probe.js');
        detachProbe = attachBoardProbe(stage, camera, highlights, components, data, surfaces, render, selectionPhase, controls.pick, selectionActive);
        const materials = new Map();
        const notes = [];
        if (visibleBodies.some(body => body.model >= 0)) status('Loading STEP models…');
        await importStepModels(url, data.revision, visibleBodies, (bodies, result) => {
            if (result.error) {
                for (const body of bodies) {
                    if (body.outline) addExtrusion(body);
                    else missing.add(body.name);
                }
            } else {
                const meshes = result.meshes.map(mesh => ({ geometry: meshGeometry(mesh), groups: mesh.groups }));
                for (const body of bodies) addObject(components, placeModel(body, meshes, data.thickness, materials), body.bottom);
            }
            updateShadows();
            render();
        }, (done, total) => status('Importing STEP models: ' + done + ' / ' + total))
            .catch(error => notes.push('Could not load STEP models. ' + error.message));
        stage.dispatchEvent(new Event('board-probe-ready'));
        const visible = components.visible;
        components.visible = true;
        try {
            occlusion = applyBoardOcclusion(renderer, assembly, bounds);
        } finally {
            components.visible = visible;
        }
        // Start the fade after the first frame has compiled the final materials.
        render();
        const start = performance.now();
        function fadeOcclusion(now) {
            occlusionProgress = components.visible && stage.clientWidth && stage.clientHeight
                ? Math.min(1, (now - start) / 350) : 1;
            occlusion.strength.value = components.visible ? occlusionProgress : 0;
            if (components.visible) render();
            if (occlusionProgress < 1) requestAnimationFrame(fadeOcclusion);
        }
        requestAnimationFrame(fadeOcclusion);
        if (!(data.hasOutline ?? (data.outline?.length >= 3))) notes.push('Board outline estimated from the layout bounds.');
        if (!data.hasStackThickness) notes.push('Board thickness estimated at ' + data.thickness + ' mm.');
        if (missing.size) notes.push('3D bodies unavailable: ' + [...missing].join(', '));
        return { reset, notice: notes.join(' ') };
    } catch (error) {
        stage.removeEventListener('board-mode-change', onModeChange);
        wireframeToggle?.removeEventListener('change', onWireframeChange);
        wireMaterial.dispose();
        detachProbe?.();
        for (const mesh of inspection.children) {
            mesh.material.map.dispose(); mesh.material.dispose(); mesh.geometry.dispose();
        }
        coating?.dispose();
        clearTimeout(detailTimer);
        surfaces?.forEach(surface => surface.dispose());
        resize.disconnect();
        controls.dispose();
        occlusion?.dispose();
        lighting.dispose();
        renderer.dispose();
        stats?.dispose();
        renderer.domElement.remove();
        throw error;
    }
}
