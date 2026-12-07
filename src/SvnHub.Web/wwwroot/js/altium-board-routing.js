import { isOnBoardLayer, pick } from './altium-probe-geometry.js';

// Layer IDs identify artwork. Their physical order (including internal planes)
// comes from the stackup whenever the document supplies elevations.
export function routingLayers(catalog, tabs, onChange, loadLayer) {
    const layers = catalog.filter(l => l.available && (l.id === 1 || l.id === 32 ||
        l.group === 'Internal copper' || l.group === 'Internal plane artwork')).sort((a, b) => {
        if (a.id === b.id) return 0;
        if (a.id === 1 || b.id === 32) return -1;
        if (b.id === 1 || a.id === 32) return 1;
        return (b.z ?? -Infinity) - (a.z ?? -Infinity) || a.id - b.id;
    });
    const byId = new Map(layers.map(l => [l.id, l]));
    const visible = new Set(byId.keys()), buttons = new Map();
    let active = layers[0], order = [], indexedShapes, byLayer;

    function update() {
        order = layers.filter(l => visible.has(l.id) && l !== active).reverse();
        if (active) order.push(active);
        for (const [layer, button] of buttons) {
            button.classList.toggle('active', layer === active);
            button.setAttribute('aria-pressed', String(layer === active));
            button.toggleAttribute('data-muted', !visible.has(layer.id));
        }
    }
    function activate(id) {
        const layer = byId.get(id);
        if (!layer || layer === active) return;
        visible.add(id);
        active = layer;
        update();
        onChange();
    }
    function contains(shape, layer) {
        if (shape.kind === 'via') {
            const start = byId.get(shape.layer)?.z, end = byId.get(shape.endLayer)?.z;
            if (start != null && end != null && layer.z != null)
                return layer.z >= Math.min(start, end) && layer.z <= Math.max(start, end);
        }
        return isOnBoardLayer(shape, layer.id);
    }
    for (const layer of layers) {
        const button = document.createElement('button'), swatch = document.createElement('span');
        button.type = 'button';
        button.className = 'btn btn-sm btn-outline-secondary';
        button.style.setProperty('--layer-color', layer.color);
        swatch.className = 'pcb-layer-swatch';
        swatch.style.backgroundColor = layer.color;
        button.append(swatch, document.createTextNode(layer.name));
        button.addEventListener('click', () => activate(layer.id));
        buttons.set(layer, button);
        tabs.append(button);
    }
    update();
    return {
        byId, visible, activate, contains,
        get active() { return active; },
        get order() { return order; },
        async loadActive() {
            const layer = active;
            if (layer) await loadLayer(layer);
            return layer;
        },
        setVisible(id, show) {
            if (show) visible.add(id); else visible.delete(id);
            if (!active || !visible.has(active.id)) active = layers.find(l => visible.has(l.id));
            update();
            onChange();
        },
        shapesOn(shapes, layer) {
            if (indexedShapes !== shapes) {
                indexedShapes = shapes;
                byLayer = new Map(layers.map(l => [l, []]));
                for (const shape of shapes) {
                    if (shape.kind === 'component') continue;
                    if (shape.kind === 'via' || shape.layer === 74) {
                        for (const layer of layers) if (contains(shape, layer)) byLayer.get(layer).push(shape);
                    } else byLayer.get(byId.get(shape.layer))?.push(shape);
                }
            }
            return byLayer.get(layer);
        },
        pick(shapes, x, y, tolerance) {
            // Prefer an actual hit on visible copper to a tolerance halo on another layer.
            for (const radius of [0, tolerance]) {
                for (let i = order.length - 1; i >= 0; i--) {
                    const candidate = pick(this.shapesOn(shapes, order[i]), x, y, radius, 0);
                    if (candidate) return candidate;
                }
            }
            return null;
        },
        highlight(entries, primary) {
            const result = [];
            for (const entry of entries) {
                const layer = order.findLast(l => contains(entry.shape, l));
                if (layer && entry.shape.kind !== 'component')
                    result.push({ ...entry, layer, color: entry.color === primary ? primary : layer.color });
            }
            return result.sort((a, b) => order.indexOf(a.layer) - order.indexOf(b.layer));
        }
    };
}
