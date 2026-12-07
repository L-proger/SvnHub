import { axisEpsilon, rulerArtwork, routingRulerArtwork, loadRulerContours } from './altium-board-ruler-contours.js';
import { isOnBoardLayer, onPick } from './altium-probe-geometry.js';

const snapRadius = 9; // CSS pixels at any zoom

export function boardRuler(root, frame, stage, controls, viewport, hiddenLayers) {
    const button = root.querySelector('[data-board-ruler]');
    const panel = root.querySelector('[data-ruler-panel]');
    const result = panel.querySelector('output');
    const snap = panel.querySelector('input');
    const overlay = root.querySelector('.pcb-ruler-overlay');
    const [projections, line, first, second, target] = overlay.children;
    const dots = [first, second];
    const coordinates = panel.querySelector('table'), metrics = panel.querySelector('dl');
    const [lengthValue, angleValue, elevationValue] = metrics.querySelectorAll('dd');
    let active = false, ends = [], svg, preview, shiftDown = false, ctrlDown = false;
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
            const art = frame.pcbRouting ? await routingRulerArtwork(svg, world, frame.pcbRouting, request.signal) :
                rulerArtwork(svg, world, hiddenLayers(), matrix.a < 0);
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
        const layer = frame.pcbRouting ? frame.pcbRouting.active?.id : matrix.a < 0 ? 32 : 1;
        return { x, y, radius: snapRadius / Math.hypot(matrix.a, matrix.b), layer };
    }

    function nearbyCenters(layer, x, y, reach, visit) {
        if (!frame.pcbArtwork || !layer || (!frame.pcbRouting && hiddenLayers()?.has(layer))) return;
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
            if (Math.abs(ay + y) <= reach && (frame.pcbRouting ? frame.pcbRouting.contains(shape, frame.pcbRouting.active) :
                isOnBoardLayer(shape, layer))) visit(ax, -ay);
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
        if (!snap.checked || !pickContour) return { point: [x, y, 0], snapped: false };
        const border = pickContour(x, y, radius, { direction, wantNormal: !start });
        let nearest = border, limit = border ? Math.hypot(border.x - x, border.y - y) : radius;
        if (!border?.corner) nearbyCenters(layer, x, y, limit, (ax, ay) => {
            if (direction && Math.abs(direction[0] * (ay - y) - direction[1] * (ax - x)) > axisEpsilon) return;
            const d = Math.hypot(ax - x, ay - y);
            if (d < limit) { nearest = { x: ax, y: ay }; limit = d; }
        });
        return { point: [nearest?.x ?? x, nearest?.y ?? y, 0], snapped: Boolean(nearest), normal: nearest?.normal };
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

    function showHover(hit) {
        preview = hit && (hit.snapped || ends.length === 1) ? hit : null;
        draw();
    }

    function updateHover() {
        hoverFrame = 0;
        if (!active || !lastPointer) return;
        if (!stage.hidden) {
            if ((!snap.checked && ends.length !== 1) || hoverTimer != null) return;
            const version = hoverVersion;
            // Sample the latest pointer at a bounded rate, even during continuous motion.
            hoverTimer = setTimeout(async () => {
                const pointer = lastPointer;
                try {
                    const hit = await controls()?.ruler.pick(pointer, snap.checked ? snapRadius : 0, nearbyCenters);
                    if (version === hoverVersion) showHover(hit);
                } catch {
                    if (version === hoverVersion) showHover(null);
                } finally {
                    if (version === hoverVersion) {
                        hoverTimer = null;
                        if (pointer !== lastPointer) updateHover();
                    }
                }
            }, 65);
            return;
        }
        const sample = sampleAt(lastPointer);
        if (!sample) return;
        if (snap.checked && !pickContour) prepareContours();
        sample.shift = shiftDown;
        sample.ctrl = ctrlDown;
        showHover(resolve2d(sample));
    }

    function forgetHover() {
        hoverVersion++;
        clearTimeout(hoverTimer);
        hoverTimer = null;
        lastPointer = preview = null;
        cancelAnimationFrame(hoverFrame);
        hoverFrame = 0;
        draw();
    }

    function readout(a, b, flat) {
        panel.classList.toggle('is-flat', flat);
        coordinates.hidden = !a;
        metrics.hidden = !b;
        if (!a) return;
        const delta = b?.map((n, i) => n - a[i]);
        const format = n => (Math.round(n * 1000) / 1000).toFixed(3);
        const rows = coordinates.tBodies[0].rows;
        for (const [r, point] of [a, b, delta].entries()) {
            for (let i = 0; i < (flat ? 2 : 3); i++) {
                const cell = rows[r].cells[i + 1], value = point ? format(point[i]) : '—';
                if (cell.textContent !== value) cell.textContent = value;
            }
        }
        if (!delta) return;
        const [dx, dy, dz] = delta, xy = Math.hypot(dx, dy), length = Math.hypot(xy, dz);
        const degrees = radians => (Math.round(radians * 1800 / Math.PI) / 10).toFixed(1) + '°';
        lengthValue.textContent = format(length) + ' mm';
        angleValue.textContent = xy ? degrees(Math.atan2(dy, dx)) : '—';
        if (!flat) elevationValue.textContent = length ? degrees(Math.atan2(dz, xy)) : '—';
    }

    function draw() {
        if (!active) return;
        const flat = stage.hidden, a = ends[0]?.point;
        const b = ends[1]?.point ?? (a && preview?.point);
        readout(a, b, flat);
        if (!ends.length && !preview) {
            overlay.setAttribute('hidden', '');
            return;
        }
        const surface = flat ? frame : stage;
        const box = surface.getBoundingClientRect(), parent = root.getBoundingClientRect();
        const matrix = flat && svg && transform2d();
        function project(point) {
            if (!flat) return controls()?.ruler.project(point);
            if (!matrix) return null;
            const p = new DOMPoint(point[0], point[1]).matrixTransform(matrix);
            return [p.x, p.y];
        }
        const screen = ends.map(({ point }) => project(point));
        overlay.toggleAttribute('hidden', screen.some(p => !p));
        if (overlay.hasAttribute('hidden')) return;
        overlay.style.left = box.left - parent.left + surface.clientLeft - root.clientLeft + 'px';
        overlay.style.top = box.top - parent.top + surface.clientTop - root.clientTop + 'px';
        overlay.style.width = surface.clientWidth + 'px';
        overlay.style.height = surface.clientHeight + 'px';
        const marker = preview && project(preview.point);
        target.style.display = marker ? '' : 'none';
        if (marker) {
            target.setAttribute('cx', marker[0]);
            target.setAttribute('cy', marker[1]);
            target.classList.toggle('free', !preview.snapped);
        }
        for (const [i, dot] of dots.entries()) {
            dot.style.display = screen[i] ? '' : 'none';
            if (!screen[i]) continue;
            const [x, y] = screen[i];
            dot.classList.toggle('snapped', ends[i].snapped);
            dot.setAttribute('cx', x);
            dot.setAttribute('cy', y);
        }
        const from = screen[0], to = screen[1] ?? marker;
        const measuring = from && to;
        line.style.display = measuring ? '' : 'none';
        projections.style.display = 'none';
        if (measuring) {
            line.setAttribute('x1', from[0]);
            line.setAttribute('y1', from[1]);
            line.setAttribute('x2', to[0]);
            line.setAttribute('y2', to[1]);
            const path = [from, project([b[0], a[1], a[2]])];
            if (!flat && b[2] !== a[2]) path.push(project([b[0], b[1], a[2]]));
            path.push(to);
            if (path.every(Boolean)) {
                projections.setAttribute('points', path.map(p => p.join(',')).join(' '));
                projections.style.display = '';
            }
        }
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
            result.textContent = (hit.snapped ? 'Snapped. ' : '') + 'Pick the second point.';
        } else result.textContent = '';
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
    frame.addEventListener('board-routing-change', () => {
        invalidate();
        if (active && snap.checked) prepareContours();
    });
    root.ownerDocument.addEventListener('keydown', rulerKey);
    root.ownerDocument.addEventListener('keyup', rulerKey);
    function movePointer(event) {
        if (!active || event.buttons || (!snap.checked && ends.length !== 1)) return;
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
