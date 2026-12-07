const ns = 'http://www.w3.org/2000/svg';
const font = '600 100px Arial, sans-serif';
const minPixels = 9;

// Reserve screen space for legible labels. Pads win over vias in pads, and both
// win over the names on the adjoining tracks.
function labelSpace() {
    const cells = new Map();
    return (x, y, halfWidth, halfHeight) => {
        const left = x - halfWidth - 1, right = x + halfWidth + 1;
        const top = y - halfHeight - 1, bottom = y + halfHeight + 1;
        const keys = [];
        for (let col = Math.floor(left / 48); col <= Math.floor(right / 48); col++) {
            for (let row = Math.floor(top / 48); row <= Math.floor(bottom / 48); row++) {
                const key = col + ',' + row;
                if (cells.get(key)?.some(b => left < b.right && right > b.left && top < b.bottom && bottom > b.top))
                    return false;
                keys.push(key);
            }
        }
        const box = { left, right, top, bottom };
        for (const key of keys) {
            if (!cells.has(key)) cells.set(key, []);
            cells.get(key).push(box);
        }
        return true;
    };
}

export function copperLabels(frame, routing, getLayer) {
    const numbers = new Map([...routing.byId.keys()].map((id, i) => [id, i + 1]));
    const layouts = new WeakMap(), widths = new Map();
    const displayed = new Map();
    const context = document.createElement('canvas').getContext('2d');
    context.font = font;
    let group, scheduled;

    function widthEm(line) {
        if (!widths.has(line)) widths.set(line, context.measureText(line).width / 100);
        return widths.get(line);
    }

    function layerLabels(shapes, nets) {
        if (layouts.has(shapes)) return layouts.get(shapes);
        const pads = [], vias = [], tracks = [];
        for (const shape of shapes) {
            const net = nets[shape.net];
            let [x, y, x2, y2] = shape.points;
            let { width, height, angle } = shape;
            let lines, list;
            if (shape.kind === 'track' && net) {
                const dx = x2 - x, dy = y2 - y;
                x += dx / 2;
                y += dy / 2;
                height = width;
                width = Math.hypot(dx, dy);
                angle = Math.atan2(dy, dx) * 180 / Math.PI;
                lines = [net];
                list = tracks;
            } else if (shape.kind === 'pad' || shape.kind === 'via') {
                let first = shape.number;
                if (shape.kind === 'via') {
                    const start = numbers.get(shape.layer), end = numbers.get(shape.endLayer);
                    if (start && end) first = Math.min(start, end) + '–' + Math.max(start, end);
                }
                lines = [first, net].filter(Boolean);
                list = shape.kind === 'via' ? vias : pads;
                if (height > width) {
                    [width, height] = [height, width];
                    angle += 90;
                }
                if (width < height * 1.25) angle = 0;
                if (shape.round) { width *= .82; height *= .82; }
            } else continue;
            if (!lines.length || !(width > 0 && height > 0)) continue;
            const variants = [lines];
            if (lines.length === 2) variants.push(lines.slice(0, 1));
            list.push({ id: shape.id, x, y, angle, variants: variants.map(rows => {
                const em = Math.max(...rows.map(widthEm));
                return { rows, em, size: Math.min(width * .9 / em, height * .86 / rows.length) };
            }) });
        }
        const result = pads.concat(vias, tracks);
        layouts.set(shapes, result);
        return result;
    }

    function draw() {
        scheduled = 0;
        const selection = frame.contentDocument?.querySelector('[data-board-selection]');
        const artwork = frame.pcbArtwork;
        const layer = getLayer();
        if (!layer || !artwork || !selection) {
            group?.remove();
            group = null;
            displayed.clear();
            return;
        }
        const matrix = selection.getScreenCTM();
        const scale = Math.abs(matrix?.a);
        if (!scale) return;
        const svg = selection.ownerSVGElement, doc = svg.ownerDocument;
        if (group?.ownerSVGElement !== svg) {
            displayed.clear();
            group = doc.createElementNS(ns, 'g');
            group.dataset.copperLabels = '';
            group.setAttribute('pointer-events', 'none');
            group.setAttribute('aria-hidden', 'true');
            group.style.cssText = 'font-family:Arial,sans-serif;font-weight:600;text-anchor:middle;dominant-baseline:central;fill:white;stroke:#17212b;stroke-opacity:.7;stroke-linejoin:round;paint-order:stroke fill;user-select:none';
            svg.append(group);
            group.setAttribute('transform', selection.getAttribute('transform'));
        }
        const mirror = Math.sign(matrix.a), screenWidth = frame.clientWidth, screenHeight = frame.clientHeight;
        const reserve = labelSpace(), visible = new Set(), fragment = doc.createDocumentFragment();
        const shapes = routing.shapesOn(artwork.shapes, layer);
        for (const label of layerLabels(shapes, artwork.nets)) {
            const sx = matrix.a * label.x + matrix.e, sy = matrix.d * label.y + matrix.f;
            if (sx < 0 || sy < 0 || sx > screenWidth || sy > screenHeight) continue;
            const fit = label.variants.find(v => v.size * scale >= minPixels);
            if (!fit) continue;
            const px = Math.min(20, fit.size * scale);
            const orientation = mirror * label.angle;
            const angle = orientation - 180 * Math.round(orientation / 180);
            const cos = Math.abs(Math.cos(angle * Math.PI / 180)), sin = Math.abs(Math.sin(angle * Math.PI / 180));
            if (!reserve(sx, sy, (cos * fit.em + sin * fit.rows.length) * px / 2,
                (sin * fit.em + cos * fit.rows.length) * px / 2)) continue;
            visible.add(label.id);
            let text = displayed.get(label.id);
            if (!text) {
                text = doc.createElementNS(ns, 'text');
                text.dataset.object = label.id;
                text.setAttribute('stroke-width', '.12em');
                displayed.set(label.id, text);
                fragment.append(text);
            }
            const transform = `translate(${label.x} ${label.y}) scale(${mirror} 1) rotate(${angle})`;
            if (text.getAttribute('transform') !== transform) text.setAttribute('transform', transform);
            const size = String(px / scale);
            if (text.getAttribute('font-size') !== size) text.setAttribute('font-size', size);
            if (text.childElementCount !== fit.rows.length) {
                text.replaceChildren(...fit.rows.map((line, i) => {
                    const span = doc.createElementNS(ns, 'tspan');
                    span.setAttribute('x', 0);
                    span.setAttribute('y', (i - (fit.rows.length - 1) / 2) + 'em');
                    span.textContent = line;
                    return span;
                }));
            }
        }
        for (const [id, text] of displayed) {
            if (visible.has(id)) continue;
            text.remove();
            displayed.delete(id);
        }
        group.append(fragment);
    }
    function update() {
        if (!scheduled && (group || getLayer())) scheduled = requestAnimationFrame(draw);
    }
    frame.addEventListener('board-artwork-ready', update);
    new ResizeObserver(update).observe(frame);
    return { update };
}
