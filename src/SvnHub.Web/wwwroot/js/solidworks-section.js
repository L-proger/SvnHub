import * as THREE from '../lib/three/three.module.min.js';

// The model is centred in world space. Positive plane distance is the
// retained half. All passes share the original position and index buffers.
export function modelSection(geometry, meshes, outlines, highlight) {
    const plane = new THREE.Plane();
    const planes = [plane];
    const layer = new THREE.Group();
    layer.renderOrder = -1;
    layer.visible = false;
    const materials = new Set(meshes.flatMap(mesh => mesh.material));
    highlight?.material.forEach(material => materials.add(material));
    outlines?.layer.traverse(object => {
        if (Array.isArray(object.material)) object.material.forEach(m => materials.add(m));
        else if (object.material) materials.add(object.material);
    });

    // Count oriented intersections behind the cut. Front/back pairs
    // cancel through holes. A nonzero winding count means solid material.
    function crossings(side, operation, order) {
        const material = new THREE.MeshBasicMaterial({
            side, clippingPlanes: planes, colorWrite: false, depthWrite: false, depthTest: false,
            stencilWrite: true, stencilZPass: operation,
        });
        // Material arrays make Three.js respect the visible draw groups.
        const pass = new THREE.Mesh(geometry, [material]);
        pass.renderOrder = order;
        layer.add(pass);
    }
    geometry.clearGroups();
    geometry.addGroup(0, geometry.index.count, 0);
    crossings(THREE.BackSide, THREE.IncrementWrapStencilOp, 0);
    crossings(THREE.FrontSide, THREE.DecrementWrapStencilOp, 1);

    const size = geometry.boundingBox.getSize(new THREE.Vector3());
    const extent = Math.max(size.x, size.y, size.z);
    const cap = new THREE.Mesh(new THREE.PlaneGeometry(extent, extent), new THREE.MeshBasicMaterial({
        color: 0xf2ad60, toneMapped: false, stencilWrite: true, stencilFunc: THREE.NotEqualStencilFunc,
    }));
    cap.renderOrder = 2;
    layer.add(cap);
    const forward = new THREE.Vector3(0, 0, 1);
    let enabled = false, filled = false;

    return {
        layer,
        setEnabled(value) {
            enabled = value;
            for (const material of materials) material.clippingPlanes = enabled ? planes : null;
            // The static studio shadow map still contains the removed half.
            for (const mesh of meshes) mesh.receiveShadow = !enabled;
        },
        setPlane(axis, fraction, flipped, fill) {
            const offset = fraction * size[axis] / 2;
            cap.position.set(0, 0, 0);
            cap.position[axis] = offset;
            plane.normal.set(0, 0, 0);
            plane.normal[axis] = flipped ? 1 : -1;
            plane.constant = -plane.normal[axis] * offset;
            cap.quaternion.setFromUnitVectors(forward, plane.normal.clone().negate());
            filled = fill;
            return offset;
        },
        update(eye) {
            layer.visible = enabled && filled && plane.distanceToPoint(eye) < 0;
        },
        pick(ray, hits, ownerOf) {
            if (!enabled) return hits[0];
            // Raycaster ignores GPU clipping. Use the same winding rule for
            // the orbit pivot and zoom anchor as for the displayed section.
            const fromCut = filled && plane.distanceToPoint(ray.origin) < 0;
            const parts = fromCut && ownerOf ? new Map() : null;
            let first, winding = 0;
            for (const hit of hits) {
                if (plane.distanceToPoint(hit.point) < 0) continue;
                if (!fromCut) return hit;
                first ??= hit;
                const sign = Math.sign(hit.face.normal.dot(ray.direction));
                winding += sign;
                if (parts) {
                    const owner = ownerOf(hit.face.a);
                    if (!parts.has(owner)) parts.set(owner, { hit, count: 0 });
                    parts.get(owner).count += sign;
                }
            }
            if (!winding) return first;
            // An uncut object further behind the cap can be closer than
            // the exit face of the solid that actually intersects the plane.
            const surface = parts ? [...parts.values()].find(part => part.count).hit : first;
            return { ...surface, point: ray.intersectPlane(plane, new THREE.Vector3()) };
        },
        dispose() {
            for (const pass of layer.children) {
                for (const material of [pass.material].flat()) material.dispose();
            }
            cap.geometry.dispose();
        },
    };
}

export function bindSection(root, section, renderer, render) {
    const toggle = root.querySelector('[data-model-slice]');
    if (!toggle) return;
    const panel = root.querySelector('#model-slice-panel');
    const position = panel.querySelector('[data-slice-position]');
    const value = panel.querySelector('[data-slice-value]');
    const flip = panel.querySelector('[data-slice-flip]');
    const fill = panel.querySelector('[data-slice-fill]');
    if (!renderer.getContext().getContextAttributes()?.stencil) {
        fill.checked = false;
        fill.disabled = true;
    }
    function update() {
        const axis = panel.querySelector('[name="slice-axis"]:checked').value;
        const offset = section.setPlane(axis, position.valueAsNumber / Number(position.max),
            flip.classList.contains('active'), fill.checked);
        const label = (offset * 1000).toFixed(2) + ' mm';
        value.value = label;
        position.setAttribute('aria-valuetext', label);
        render();
    }
    toggle.hidden = false;
    toggle.addEventListener('click', () => {
        const enabled = panel.hidden;
        panel.hidden = !enabled;
        toggle.classList.toggle('active', enabled);
        toggle.setAttribute('aria-expanded', String(enabled));
        renderer.localClippingEnabled = enabled;
        section.setEnabled(enabled);
        update();
    });
    panel.addEventListener('input', update);
    flip.addEventListener('click', () => {
        const flipped = flip.classList.toggle('active');
        flip.setAttribute('aria-pressed', String(flipped));
        update();
    });
    panel.querySelector('[data-slice-center]').addEventListener('click', () => {
        position.value = '0';
        update();
    });
}
