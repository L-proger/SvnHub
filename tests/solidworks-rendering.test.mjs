import assert from 'node:assert/strict';
import test from 'node:test';
import * as THREE from '../src/SvnHub.Web/wwwroot/lib/three/three.module.min.js';
import { modelEdges, modelParts, surfaceMaterial, surfaceMeshes } from '../src/SvnHub.Web/wwwroot/js/solidworks-rendering.js';
import { objectTree } from '../src/SvnHub.Web/wwwroot/js/solidworks-parts.js';
import { modelSection } from '../src/SvnHub.Web/wwwroot/js/solidworks-section.js';

const finish = {
    rgb: 0xffd577, diffuse: 1, specular: 0.5, shininess: 0.4, emission: 0,
    transparency: 0, shader: 'defaultplastic', physicalMaterial: '',
};

test('metalness follows a recognized finish independently of tint and engineering material', () => {
    const pin = surfaceMaterial(finish);
    assert.ok(pin.isMeshPhysicalMaterial);
    assert.equal(pin.color.getHex(), 0xffd577);
    assert.equal(pin.metalness, 0);
    assert.equal(surfaceMaterial({ ...finish, physicalMaterial: 'Steel' }).metalness, 0);
    assert.equal(surfaceMaterial({ ...finish, shader: 'clearglass', physicalMaterial: 'Steel' }).metalness, 0);
    for (const shader of ['chromiumplate', 'polishedaluminum', 'polishedgold', 'mattesteel', 'WroughtCopper'])
        assert.equal(surfaceMaterial({ ...finish, shader, rgb: 0x444444 }).metalness, 1);
    assert.equal(surfaceMaterial({ ...finish, shader: 'my-polishedgold' }).metalness, 0);
    assert.equal(surfaceMaterial(null).metalness, 0);
});

test('the same legacy spread can map to different PBR finishes and custom edits change the highlight', () => {
    const polished = { ...finish, shader: 'polishedaluminum', specularSpread: Math.fround(0.7) };
    assert.equal(surfaceMaterial(polished).roughness, 0.1);
    assert.equal(surfaceMaterial({ ...polished, shader: 'aluminumtreadplate' }).roughness, 1);
    assert.equal(surfaceMaterial({ ...finish, shader: 'mattesteel', specularSpread: 0.9 }).roughness, 0.525);
    assert.ok(surfaceMaterial({ ...polished, specularSpread: 0.9 }).roughness > 0.1);
    assert.ok(surfaceMaterial({ ...polished, specularSpread: 0.3 }).roughness < 0.1);
    assert.equal(surfaceMaterial({ ...finish, shader: 'blackcarpaint' }).clearcoat, 1);
});

test('saved reflection, tint and refractive index are independent of metalness and opacity', () => {
    const pin = surfaceMaterial({ ...finish, ior: 1, reflectivity: 0, specularSpread: 0.6 });
    assert.equal(pin.envMapIntensity, 0);
    assert.equal(pin.metalness, 0);
    assert.equal(pin.roughness, 0.2);
    assert.ok(Math.abs(pin.ior - 1.5) < 1e-6);
    const glass = surfaceMaterial({ ...finish, shader: 'clearglass', ior: 1.52,
        reflectivity: 0.02, specularColor: 0x997755, transparency: 0.6 });
    assert.equal(glass.envMapIntensity, 0.02);
    assert.equal(glass.ior, 1.52);
    assert.equal(glass.specularColor.getHex(), 0x997755);
    assert.equal(glass.opacity, 0.4);
    assert.equal(glass.metalness, 0);
});

test('unmapped appearances use the saved Phong coefficients', () => {
    const unknown = { ...finish, shader: '' };
    const matte = surfaceMaterial({ ...unknown, specular: 0, shininess: 0 });
    const gloss = surfaceMaterial({ ...unknown, specular: 1, shininess: 1 });
    const middle = surfaceMaterial(unknown);
    assert.equal(matte.roughness, 1);
    assert.ok(gloss.roughness > 0 && gloss.roughness < middle.roughness && middle.roughness < 1);
    assert.equal(matte.ior, 1);
    assert.ok(Math.abs(middle.ior - 1.5) < 1e-6);
    assert.ok(gloss.ior > middle.ior);
});

test('transparent surfaces share buffers and keep their own groups without casting opaque shadows', () => {
    const geometry = new THREE.BoxGeometry();
    const meshes = surfaceMeshes(geometry, [
        { start: 0, count: 6, material: finish },
        { start: 6, count: 12, material: { ...finish, transparency: 0.6 } },
        { start: 18, count: 18, material: null },
    ]);
    assert.equal(meshes.length, 2);
    const solid = meshes.find(mesh => mesh.castShadow);
    const clear = meshes.find(mesh => !mesh.castShadow);
    assert.equal(clear.material[0].opacity, 0.4);
    assert.equal(clear.material[0].depthWrite, false);
    assert.deepEqual(clear.geometry.groups, [{ start: 6, count: 12, materialIndex: 0 }]);
    assert.deepEqual(solid.geometry.groups, [
        { start: 0, count: 6, materialIndex: 0 },
        { start: 18, count: 18, materialIndex: 1 },
    ]);
    for (const mesh of meshes) {
        assert.equal(mesh.geometry.index, geometry.index);
        assert.equal(mesh.geometry.attributes.position, geometry.attributes.position);
        assert.equal(mesh.geometry.attributes.normal, geometry.attributes.normal);
    }
});

test('edge display reuses positions, masks rear lines and restores normal shading when disabled', () => {
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute('position', new THREE.Float32BufferAttribute([
        0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1,
    ], 3));
    geometry.setIndex([0, 1, 2, 1, 0, 3]);
    geometry.computeVertexNormals();
    const meshes = surfaceMeshes(geometry, [
        { start: 0, count: 3, material: finish },
        { start: 3, count: 3, material: { ...finish, transparency: 0.6 } },
    ]);
    const outline = modelEdges(geometry, meshes, new Uint32Array([1, 2]), new Uint32Array([0, 3]));
    const [fixed, moving, mask] = outline.layer.children;
    assert.equal(fixed.geometry.attributes.position, geometry.attributes.position);
    assert.equal(moving.geometry.attributes.position, geometry.attributes.position);
    assert.equal(mask.geometry, meshes[1].geometry);
    assert.equal(mask.material[0].colorWrite, false);
    assert.ok(mask.renderOrder < fixed.renderOrder);
    outline.setEnabled(true);
    outline.update({ x: 0, y: -2, z: 1 });
    assert.equal(moving.geometry.drawRange.count, 2);
    const version = moving.geometry.index.version;
    outline.update({ x: 1, y: -2, z: 1 }, true);
    assert.equal(moving.geometry.drawRange.count, 0);
    assert.equal(moving.geometry.index.version, version);
    assert.equal(fixed.geometry.drawRange.count, Infinity);
    assert.equal(outline.layer.visible, true);
    outline.update({ x: 1, y: -2, z: 1 });
    assert.equal(moving.geometry.drawRange.count, 2);
    assert.equal(moving.geometry.index.version, version + 1);
    outline.update({ x: 1, y: -2, z: 1 });
    assert.equal(moving.geometry.index.version, version + 1);
    outline.update({ x: 0, y: 2, z: 1 });
    assert.equal(moving.geometry.drawRange.count, 0);
    const eye = new THREE.Vector3(1, -2, 1);
    outline.update(eye);
    assert.equal(moving.geometry.drawRange.count, 2);
    outline.setVisibility(new Uint8Array(4));
    outline.update(eye);
    assert.equal(moving.geometry.drawRange.count, 0);
    assert.deepEqual(fixed.geometry.groups, []);
    outline.setVisibility(new Uint8Array(4).fill(1));
    outline.update(eye);
    assert.equal(moving.geometry.drawRange.count, 2);
    assert.equal(fixed.geometry.groups[0].count, 2);
    outline.setEnabled(false);
    assert.equal(outline.layer.visible, false);
    assert.ok(meshes.every(mesh => !mesh.material[0].polygonOffset));
    outline.dispose();
});

test('selection and visibility follow placements across interleaved subassemblies', () => {
    const tree = objectTree([
        { start: 0, path: 'Unit-1@Root/Lens-1@Unit' },
        { start: 3, path: 'Unit-2@Root/Lens-1@Unit' },
        { start: 6, path: 'Unit-1@Root/Holder-2@Unit' },
    ], 9);
    const first = tree.ownerOf(0), other = tree.ownerOf(3);
    assert.equal(first.name, 'Lens-1');
    assert.equal(other.name, first.name);
    assert.notEqual(first, other);
    assert.equal(tree.ownerOf(8).parent, first.parent);
    assert.equal(tree.ownerOf(9), undefined);
    tree.setVisibility(first.parent, true, true);
    const visible = tree.mask();
    assert.deepEqual([...visible], [1, 1, 1, 0, 0, 0, 1, 1, 1]);
    assert.deepEqual([...tree.mask(other)], Array(9).fill(0));
    assert.equal(visible[8], 1);
    tree.setVisibility(first, false);
    assert.deepEqual([...tree.mask(first.parent)], [0, 0, 0, 0, 0, 0, 1, 1, 1]);
    tree.setVisibility(tree.root, true);
    assert.equal(tree.mask(), visible);
    assert.ok(visible.every(Boolean));
});

test('multi-body parts retain distinct bodies with the same name and preserve imported groups', () => {
    const tree = objectTree([{ start: 0, name: 'U1/Pin' }, { start: 3, name: 'U1/Pin' }], 6);
    assert.equal(tree.ownerOf(1).parent.name, 'U1');
    assert.equal(tree.ownerOf(1).parent, tree.ownerOf(4).parent);
    assert.notEqual(tree.ownerOf(1), tree.ownerOf(4));
    assert.equal(objectTree([{ start: 0, name: '' }], 3, 'Lens.SLDPRT').ownerOf(0).name, 'Lens.SLDPRT');
});

test('hiding a front part exposes the rear hit while selection, masks and cuts reuse the shared buffers', () => {
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute('position', new THREE.Float32BufferAttribute([
        0, 0, 2, 1, 0, 2, 0, 1, 2, 1, 1, 2,
        0, 0, 1, 1, 0, 1, 0, 1, 1, 1, 1, 1,
    ], 3));
    geometry.setIndex([0, 1, 2, 4, 5, 6, 2, 1, 3, 6, 5, 7]);
    geometry.computeBoundingBox();
    geometry.computeVertexNormals();
    const meshes = surfaceMeshes(geometry, [
        { start: 0, count: 6, material: finish },
        { start: 6, count: 6, material: { ...finish, transparency: 0.6 } },
    ]);
    const parts = modelParts(geometry, meshes);
    const section = modelSection(geometry, meshes, null, parts.highlight);
    const ray = new THREE.Raycaster(new THREE.Vector3(0.2, 0.1, 10), new THREE.Vector3(0, 0, -1));
    assert.deepEqual(ray.intersectObjects(meshes).map(hit => hit.point.z), [2, 1]);
    const rear = new Uint8Array([0, 0, 0, 0, 1, 1, 1, 1]);
    parts.setVisibility(rear);
    parts.setSelection(rear);
    assert.deepEqual(ray.intersectObjects(meshes).map(hit => hit.point.z), [1]);
    const ranges = [{ start: 3, count: 3, materialIndex: 0 }, { start: 9, count: 3, materialIndex: 0 }];
    assert.deepEqual(geometry.groups, ranges);
    assert.deepEqual(parts.highlight.geometry.groups, ranges);
    assert.equal(parts.highlight.geometry.index, geometry.index);
    assert.equal(parts.highlight.geometry.attributes.position, geometry.attributes.position);
    assert.equal(parts.highlight.visible, true);
    section.setEnabled(true);
    assert.equal(parts.highlight.material[0].clippingPlanes, meshes[0].material[0].clippingPlanes);
    parts.setVisibility(new Uint8Array(8));
    parts.setSelection(null);
    assert.equal(parts.highlight.visible, false);
    assert.deepEqual(geometry.groups, []);
    assert.deepEqual(ray.intersectObjects(meshes), []);
    parts.setVisibility(new Uint8Array(8).fill(1));
    assert.deepEqual(ray.intersectObjects(meshes).map(hit => hit.point.z), [2, 1]);
    assert.deepEqual(geometry.groups, [{ start: 0, count: 12, materialIndex: 0 }]);
    section.dispose();
    parts.dispose();
});

function sectionFixture() {
    const geometry = new THREE.BoxGeometry(2, 4, 6);
    geometry.center();
    const meshes = surfaceMeshes(geometry, [{ start: 0, count: geometry.index.count, material: finish }]);
    const outlines = modelEdges(geometry, meshes, new Uint32Array([0, 1]), new Uint32Array());
    const section = modelSection(geometry, meshes, outlines);
    section.setEnabled(true);
    return { section, geometry, meshes, outlines };
}

test('the section reuses geometry and clips edges, surfaces and silhouette with a single plane', () => {
    const { section, geometry, meshes, outlines } = sectionFixture();
    const [back, front, cap] = section.layer.children;
    assert.equal(back.geometry, geometry);
    assert.equal(front.geometry, geometry);
    assert.equal(back.material[0].stencilZPass, THREE.IncrementWrapStencilOp);
    assert.equal(front.material[0].stencilZPass, THREE.DecrementWrapStencilOp);
    assert.equal(cap.material.stencilFunc, THREE.NotEqualStencilFunc);
    const [plane] = back.material[0].clippingPlanes;
    for (const object of [...meshes, ...outlines.layer.children]) {
        for (const material of [object.material].flat()) assert.equal(material.clippingPlanes[0], plane);
    }
    const eye = new THREE.Vector3(2, 3, 4);
    for (const axis of ['x', 'y', 'z']) {
        const offset = section.setPlane(axis, 0.5, false, true);
        assert.equal(offset, geometry.boundingBox.max[axis] / 2);
        assert.equal(plane.distanceToPoint(cap.position), 0);
        assert.ok(plane.distanceToPoint(eye) < 0);
        section.update(eye);
        assert.equal(section.layer.visible, true);
        section.setPlane(axis, 0.5, true, true);
        assert.equal(cap.position[axis], offset);
        assert.ok(plane.distanceToPoint(eye) > 0);
        section.update(eye);
        assert.equal(section.layer.visible, false);
    }
    section.setEnabled(false);
    assert.equal(meshes[0].material[0].clippingPlanes, null);
    assert.equal(meshes[0].receiveShadow, true);
    section.dispose();
    outlines.dispose();
});

test('orbit and zoom use the cut surface, ignore discarded hits and leave holes open', () => {
    const { section, meshes } = sectionFixture();
    const caster = new THREE.Raycaster(new THREE.Vector3(0.2, 0.1, 10), new THREE.Vector3(0, 0, -1));
    const hits = caster.intersectObjects(meshes);
    assert.deepEqual(hits.map(hit => hit.point.z), [3, -3]);
    section.setPlane('z', 0.5, false, true);
    assert.equal(section.pick(caster.ray, hits).point.z, 1.5);
    assert.equal(section.pick(caster.ray, []), undefined);
    section.setPlane('z', 0.5, false, false);
    assert.equal(section.pick(caster.ray, hits).point.z, -3);
    section.setPlane('z', 0.5, true, true);
    assert.equal(section.pick(caster.ray, hits).point.z, 3);
    section.setPlane('z', 0, false, true);
    const behind = { ...hits[0], point: new THREE.Vector3(0.2, 0.1, -1) };
    assert.equal(section.pick(caster.ray, [behind, hits[1]]).point.z, -1);
    const innerExit = { ...hits[1], point: new THREE.Vector3(0.2, 0.1, -2) };
    const outerExit = { ...hits[1], face: { ...hits[1].face, a: 50 } };
    const cut = section.pick(caster.ray, [behind, innerExit, outerExit], vertex => vertex >= 50);
    assert.equal(cut.face.a, 50);
    assert.equal(cut.point.z, 0);
    section.setEnabled(false);
    assert.equal(section.pick(caster.ray, hits).point.z, 3);
});
