import { axisEpsilon, rulerArtwork, loadRulerContours } from './altium-board-ruler-contours.js';
import { isOnBoardLayer, onPick } from './altium-probe-geometry.js';

const snapRadius = 9; // CSS pixels at any zoom

export function boardRuler(root, frame, stage, controls, viewport, hiddenLayers) {
    const button = root.querySelector('[data-board-ruler]');
    const panel = root.querySelector('[data-ruler-panel]');
    const result = panel.querySelector('output');
    const snap = panel.querySelector('input');
    const overlay = root.querySelector('.pcb-ruler-overlay');
    const [line, first, second, target] = overlay.children;
    const dots = [first, second];
    let active = false, ends = [], svg, preview, guidedPreview = false, shiftDown = false, ctrlDown = false;
    let worker, pickContour, pending = [], hoverFrame = 0, lastPointer;
    let hoverTimer, hoverVersion = 0, pickVersion = 0, clicks = Promise.resolve();
    let centers;
    const changes = new MutationObserver(records => {
        if (records.some(({ target: el, addedNodes }) => el.matches?.('[data-layer-style], #drills, #drill-apertures path') ||
            Array.from(addedNodes).some(n => n.matches?.('#drills, #drill-apertures, defs')))) invalidate();
    });

    function invalidate() {
        worker?.abort();
        worker = pickContour = null;
        pending = [];
        preview = null;
        draw();
    }

    function transform2d() {
        const scale = Number(svg.dataset.unitsPerMm) || frame.pcbArtwork?.scale;
        const { width, height } = viewport();
        if (!(scale > 0)) return null;
        const bottom = new URL(svg.ownerDocument.URL).searchParams.get('side') === 'bottom';
        const screen = svg.getScreenCTM();
        return screen && DOMMatrix.fromMatrix(screen).translate(width / 2, height / 2)
            .scale(bottom ? -scale : scale, -scale);
    }

    async function prepareContours() {
        if (pickContour || worker || !svg || !stage.hidden) return;
        const matrix = transform2d();
        if (!matrix) return;
        const world = matrix.inverse().multiply(svg.getScreenCTM());
        const request = new AbortController();
        worker = request;
        try {
            const art = rulerArtwork(svg, world, hiddenLayers(), matrix.a < 0);
            const picker = await loadRulerContours(art, request.signal);
            if (request !== worker) return;
            worker = null;
            pickContour = picker;
            for (const sample of pending) accept(resolve2d(sample));
            pending = [];
            if (active && lastPointer) updateHover();
        } catch {
            if (request !== worker) return;
            worker = null;
            pending = [];
            result.textContent = 'Could not prepare snap geometry. Click to retry or turn snapping off.';
        }
    }

    function sampleAt(event) {
        const matrix = transform2d();
        if (!matrix) return null;
        const { x, y } = new DOMPoint(event.clientX, event.clientY).matrixTransform(matrix.inverse());
        return { x, y, radius: snapRadius / Math.hypot(matrix.a, matrix.b), layer: matrix.a < 0 ? 32 : 1 };
    }

    function nearbyCenters(layer, x, y, reach, visit) {
        if (!frame.pcbArtwork || hiddenLayers()?.has(layer)) return;
        centers ??= frame.pcbArtwork.shapes.filter(s => s.kind === 'pad' || s.kind === 'via')
            .sort((a, b) => a.points[0] - b.points[0]);
        let low = 0, high = centers.length;
        while (low < high) {
            const mid = (low + high) >>> 1;
            if (centers[mid].points[0] < x - reach) low = mid + 1;
            else high = mid;
        }
        for (let i = low; i < centers.length; i++) {
            const shape = centers[i], [ax, ay] = shape.points;
            if (ax > x + reach) break;
            if (Math.abs(ay + y) <= reach && isOnBoardLayer(shape, layer)) visit(ax, -ay);
        }
    }

    function resolve2d({ x, y, radius, layer, shift, ctrl }) {
        const start = ends.length === 1 ? ends[0] : null;
        let direction = ctrl && start?.normal;
        if (start && !direction && shift) {
            direction = Math.abs(x - start.point[0]) >= Math.abs(y - start.point[1]) ? [1, 0] : [0, 1];
        }
        if (direction) {
            const [ax, ay] = start.point, [ux, uy] = direction;
            const along = (x - ax) * ux + (y - ay) * uy;
            x = ax + along * ux;
            y = ay + along * uy;
        }
        const guided = Boolean(direction);
        if (!snap.checked || !pickContour) return { point: [x, y, 0], snapped: false, guided };
        const border = pickContour(x, y, radius, { direction, wantNormal: !start });
        let nearest = border, limit = border ? Math.hypot(border.x - x, border.y - y) : radius;
        if (!border?.corner) nearbyCenters(layer, x, y, limit, (ax, ay) => {
            if (direction && Math.abs(direction[0] * (ay - y) - direction[1] * (ax - x)) > axisEpsilon) return;
            const d = Math.hypot(ax - x, ay - y);
            if (d < limit) { nearest = { x: ax, y: ay }; limit = d; }
        });
        return { point: [nearest?.x ?? x, nearest?.y ?? y, 0], snapped: Boolean(nearest), normal: nearest?.normal, guided };
    }

    function click2d(event) {
        if (!active) return;
        const sample = sampleAt(event);
        if (!sample) return accept(null);
        sample.shift = event.shiftKey;
        sample.ctrl = event.ctrlKey;
        if (!snap.checked || pickContour) return accept(resolve2d(sample));
        pending.push(sample);
        result.textContent = 'Preparing snap geometry…';
        prepareContours();
    }

    function updateHover() {
        hoverFrame = 0;
        if (!active || !lastPointer) return;
        if (!stage.hidden) {
            if (!snap.checked) return;
            const version = ++hoverVersion;
            clearTimeout(hoverTimer);
            hoverTimer = setTimeout(async () => {
                try {
                    const hit = await controls()?.ruler.pick(lastPointer, snapRadius, nearbyCenters);
                    if (version !== hoverVersion) return;
                    preview = hit?.snapped ? hit.point : null;
                    draw();
                } catch {
                    if (version === hoverVersion) { preview = null; draw(); }
                }
            }, 65);
            return;
        }
        const sample = sampleAt(lastPointer);
        if (!sample) return;
        if (snap.checked && !pickContour) prepareContours();
        sample.shift = shiftDown;
        sample.ctrl = ctrlDown;
        const hit = resolve2d(sample);
        guidedPreview = hit.guided;
        preview = hit.snapped || hit.guided ? hit.point : null;
        target.classList.toggle('axis-only', hit.guided && !hit.snapped);
        draw();
    }

    function forgetHover() {
        hoverVersion++;
        clearTimeout(hoverTimer);
        lastPointer = preview = null;
        guidedPreview = false;
        target.classList.remove('axis-only');
        cancelAnimationFrame(hoverFrame);
        hoverFrame = 0;
        draw();
    }

    function draw() {
        if (!active) return;
        if (!ends.length && !preview) {
            overlay.setAttribute('hidden', '');
            return;
        }
        const flat = stage.hidden;
        const surface = flat ? frame : stage;
        const box = surface.getBoundingClientRect(), parent = root.getBoundingClientRect();
        const matrix = flat && svg && transform2d();
        const screen = ends.map(({ point }) => {
            if (!flat) return controls()?.ruler.project(point);
            if (!matrix) return null;
            const p = new DOMPoint(point[0], point[1]).matrixTransform(matrix);
            return [p.x, p.y];
        });
        overlay.toggleAttribute('hidden', screen.some(p => !p));
        if (overlay.hasAttribute('hidden')) return;
        overlay.style.left = box.left - parent.left + surface.clientLeft - root.clientLeft + 'px';
        overlay.style.top = box.top - parent.top + surface.clientTop - root.clientTop + 'px';
        overlay.style.width = surface.clientWidth + 'px';
        overlay.style.height = surface.clientHeight + 'px';
        const marker = preview && (flat
            ? matrix && new DOMPoint(preview[0], preview[1]).matrixTransform(matrix)
            : controls()?.ruler.project(preview));
        target.style.display = marker ? '' : 'none';
        if (marker) {
            target.setAttribute('cx', flat ? marker.x : marker[0]);
            target.setAttribute('cy', flat ? marker.y : marker[1]);
        }
        for (const [i, dot] of dots.entries()) {
            dot.style.display = screen[i] ? '' : 'none';
            if (!screen[i]) continue;
            const [x, y] = screen[i];
            dot.classList.toggle('snapped', ends[i].snapped);
            dot.setAttribute('cx', x);
            dot.setAttribute('cy', y);
            line.setAttribute('x' + (i + 1), x);
            line.setAttribute('y' + (i + 1), y);
        }
        const guide = flat && marker && ends.length === 1 && guidedPreview;
        if (guide) {
            line.setAttribute('x2', marker.x);
            line.setAttribute('y2', marker.y);
        }
        line.style.display = ends.length === 2 || guide ? '' : 'none';
    }

    function clear() {
        pickVersion++;
        ends = [];
        pending = [];
        forgetHover();
        overlay.setAttribute('hidden', '');
        result.textContent = 'Pick the first point.';
    }

    function accept(hit) {
        if (!hit) {
            if (ends.length === 2) return;
            result.textContent = stage.hidden ? 'Waiting for board dimensions.' : 'Pick a point on a visible surface.';
            return;
        }
        if (ends.length === 2) ends = [];
        ends.push(hit);
        if (ends.length === 1) {
            result.textContent = (hit.snapped ? 'Snapped. ' : '') + 'Pick the second point.' +
                (stage.hidden ? ' Hold Shift for X or Y.' : '') +
                (hit.normal ? ' Hold Ctrl for perpendicular.' : '');
        } else {
            const delta = hit.point.map((n, i) => n - ends[0].point[i]);
            const format = n => (Math.round(n * 1000) / 1000).toFixed(3);
            const components = delta.slice(0, stage.hidden ? 2 : 3)
                .map((n, i) => 'Δ' + 'XYZ'[i] + ' ' + format(n) + ' mm');
            result.textContent = ['Length ' + format(Math.hypot(...delta)) + ' mm', ...components].join('    ');
        }
        draw();
    }

    function toggle() {
        active = !active;
        panel.hidden = !active;
        root.classList.toggle('is-measuring', active);
        button.classList.toggle('active', active);
        button.setAttribute('aria-pressed', String(active));
        if (svg) svg.style.cursor = active ? 'crosshair' : '';
        clear();
        if (active && snap.checked) prepareContours();
    }
    function rulerKey(event) {
        if ((event.key === 'Shift' || event.key === 'Control') && active && stage.hidden) {
            shiftDown = event.shiftKey;
            ctrlDown = event.ctrlKey;
            if (lastPointer && !hoverFrame) hoverFrame = requestAnimationFrame(updateHover);
        }
        if (active && event.type === 'keydown' && event.key === 'Escape') {
            event.preventDefault();
            toggle();
            button.focus();
        }
    }
    function attachSvg(next) {
        svg = next;
        changes.disconnect();
        invalidate();
        changes.observe(svg, { subtree: true, attributes: true, attributeFilter: ['d'], childList: true });
        lastPointer = null;
        svg.style.cursor = active ? 'crosshair' : '';
        svg.ownerDocument.addEventListener('keydown', rulerKey);
        svg.ownerDocument.addEventListener('keyup', rulerKey);
        onPick(svg, click2d);
        svg.addEventListener('pointermove', movePointer);
        svg.addEventListener('pointerleave', forgetHover);
        svg.addEventListener('pointerdown', forgetHover);
        if (active && snap.checked) prepareContours();
        draw();
    }
    snap.addEventListener('change', () => {
        pickVersion++;
        pending = [];
        forgetHover();
        if (snap.checked) prepareContours();
    });
    root.ownerDocument.addEventListener('keydown', rulerKey);
    root.ownerDocument.addEventListener('keyup', rulerKey);
    function movePointer(event) {
        if (!active || event.buttons || (!snap.checked && !(stage.hidden && ends.length === 1))) return;
        if (!stage.hidden && event.target.tagName !== 'CANVAS') return forgetHover();
        shiftDown = event.shiftKey;
        ctrlDown = event.ctrlKey;
        lastPointer = event;
        if (!hoverFrame) hoverFrame = requestAnimationFrame(updateHover);
    }
    stage.addEventListener('pointermove', movePointer);
    stage.addEventListener('pointerleave', forgetHover);
    stage.addEventListener('pointerdown', forgetHover);
    onPick(stage, event => {
        if (!active || event.target.tagName !== 'CANVAS' || !controls()) return;
        const version = pickVersion;
        const hit = controls().ruler.pick(event, snap.checked ? snapRadius : 0, nearbyCenters);
        if (hit instanceof Promise) result.textContent = 'Measuring…';
        clicks = Promise.all([clicks, hit]).then(([, point]) => {
            if (version === pickVersion) accept(point);
        }).catch(() => {
            if (version === pickVersion) result.textContent = 'Could not prepare snap geometry. Click to retry or turn snapping off.';
        });
    });
    function viewChanged() {
        draw();
        if (active && lastPointer && !hoverFrame) hoverFrame = requestAnimationFrame(updateHover);
    }
    const resize = new ResizeObserver(viewChanged);
    for (const element of [frame, stage, root]) resize.observe(element);
    return { toggle, clear, draw: viewChanged, attachSvg };
}
