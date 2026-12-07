import { routingLayers } from './altium-board-routing.js';
import { copperLabels } from './altium-copper-labels.js';

// Copper is replayed inside the solder-mask apertures through an SVG <use>.
// Hide its referenced group as well as the first paint.
export function surfaceLayerCss(hidden, bottom) {
    const selectors = [];
    if (hidden.has(bottom ? 32 : 1)) selectors.push('#copper', '#exposed-copper', '#copper > g');
    if (hidden.has(bottom ? 38 : 37)) selectors.push('#soldermask');
    if (hidden.has(bottom ? 34 : 33)) selectors.push('#silkscreen');
    return selectors.length ? selectors.join(',') + '{display:none}' : '';
}

// The original SVG already cuts through-bores and paints blind recesses. Replace
// only these two paths when lifting a mask changes the aperture at either end.
function drillArtwork(svg, viewport, scale, bottom) {
    const create = name => svg.ownerDocument.createElementNS(svg.namespaceURI, name);
    let through = svg.querySelector('#drill-apertures path');
    let recess = svg.querySelector('#drills');
    const originalThrough = through?.getAttribute('d') ?? '';
    const originalRecess = recess?.getAttribute('d') ?? '';
    const transform = through?.getAttribute('transform') ?? recess?.getAttribute('transform') ??
        `translate(${viewport.width / 2} ${viewport.height / 2}) scale(${bottom ? -scale : scale} ${scale})`;
    return function setDrills(paths) {
        if (!through && paths?.through) {
            const mask = create('mask'), rect = create('rect'), group = create('g');
            mask.id = 'drill-apertures';
            mask.setAttribute('maskUnits', 'userSpaceOnUse');
            rect.setAttribute('width', viewport.width);
            rect.setAttribute('height', viewport.height);
            rect.setAttribute('fill', 'white');
            through = create('path');
            through.setAttribute('transform', transform);
            through.setAttribute('fill', 'black');
            mask.append(rect, through);
            const artwork = [...svg.children].filter(el => el.matches('g,path,rect') && !el.matches('[data-layer-overlays],[data-board-selection],[data-copper-labels]'));
            group.setAttribute('mask', 'url(#drill-apertures)');
            svg.insertBefore(group, artwork[0] ?? null);
            group.append(...artwork);
            const defs = create('defs');
            defs.append(mask);
            svg.prepend(defs);
        }
        through?.setAttribute('d', paths?.through ?? originalThrough);
        const path = paths ? (bottom ? paths.bottom : paths.top) : originalRecess;
        if (!recess && path) {
            recess = create('path');
            recess.id = 'drills';
            recess.setAttribute('transform', transform);
            recess.setAttribute('fill', 'var(--drill, #1a1a1a)');
            const group = svg.querySelector('g[mask="url(#drill-apertures)"]');
            if (group) group.append(recess);
            else svg.insertBefore(recess, svg.querySelector('[data-layer-overlays]'));
        }
        recess?.setAttribute('d', path);
    };
}

export async function boardLayers(root, sceneUrl, updateScene) {
    const url = new URL(sceneUrl, location.href);
    url.searchParams.set('mode', 'layers');
    const response = await fetch(url);
    if (!response.ok) throw Error('HTTP ' + response.status);
    const catalog = await response.json();
    url.searchParams.set('rev', catalog.revision);
    const hidden = new Set(), enabled = new Set(), sources = new Map();
    const list = root.querySelector('[data-pcb-layer-list]');
    const status = root.querySelector('[data-pcb-layer-status]');
    const drillRequests = new Map();
    const frame = root.querySelector('[data-altium-frame="board"]');
    const tabs = root.querySelector('[data-routing-layers]');
    const boxes = new Map();
    let svg, bottom, viewport, setDrills, appliedMasks, routingMode = false, generation = 0;
    const routing = routingLayers(catalog.layers, tabs, updateRouting, loadLayer);
    const labelToggle = root.querySelector('[data-copper-label-toggle]');
    const labelSettings = { board: false, routing: true };
    const labels = copperLabels(frame, routing, () => {
        if (!labelToggle.checked || frame.hidden) return;
        if (routingMode) return routing.active;
        const side = bottom ? 32 : 1;
        if (!hidden.has(side)) return routing.byId.get(side);
    });
    labelToggle.parentElement.hidden = frame.hidden;
    labelToggle.addEventListener('change', () => {
        labelSettings[routingMode ? 'routing' : 'board'] = labelToggle.checked;
        labels.update();
    });
    const routingExtras = new Set();
    let firstRoutingView = true;

    function routingArtwork() {
        const extras = catalog.layers.filter(l => routingExtras.has(l.id));
        return [...extras.filter(l => l.group === 'Dielectrics'), ...routing.order.filter(l => l !== routing.active),
            ...extras.filter(l => l.group !== 'Dielectrics'), ...(routing.active ? [routing.active] : [])];
    }

    function loadLayer(layer) {
        if (!sources.has(layer.id)) {
            const request = new URL(url);
            request.searchParams.set('layer', layer.id);
            sources.set(layer.id, fetch(request).then(async response => {
                if (!response.ok) throw Error(layer.name + ': HTTP ' + response.status);
                layer.url = URL.createObjectURL(await response.blob());
            }).catch(error => { sources.delete(layer.id); throw error; }));
        }
        return sources.get(layer.id);
    }
    function updateRouting() {
        const version = ++generation;
        frame.pcbRouting = routingMode ? routing : null;
        for (const [layer, box] of boxes) {
            box.checked = routingMode ? routing.visible.has(layer.id) || routingExtras.has(layer.id) :
                layer.group === 'Surface' ? !hidden.has(layer.id) : enabled.has(layer.id);
        }
        drawSvg();
        frame.dispatchEvent(new Event('board-routing-change'));
        if (!routingMode) return;
        const missing = routingArtwork().filter(l => !l.url);
        tabs.setAttribute('aria-busy', String(missing.length > 0));
        const message = root.querySelector('[data-altium-status]');
        message.textContent = missing.length ? 'Loading routing layers…' : '';
        message.hidden = !missing.length;
        if (!missing.length) return;
        Promise.allSettled(missing.map(loadLayer)).then(results => {
            if (version !== generation) return;
            drawSvg();
            tabs.setAttribute('aria-busy', 'false');
            const errors = results.filter(r => r.status === 'rejected');
            message.textContent = errors.map(r => r.reason.message).join(', ');
            message.hidden = !errors.length;
        });
    }
    function maskBits() {
        return Number(hidden.has(37)) + 2 * Number(hidden.has(38));
    }
    async function updateDrills() {
        const masks = maskBits();
        if (!svg || masks === appliedMasks) return;
        appliedMasks = masks;
        if (!masks) { setDrills?.(null); return; }
        const target = svg;
        if (!drillRequests.has(masks)) {
            const request = new URL(url);
            request.searchParams.set('hiddenMasks', masks);
            drillRequests.set(masks, fetch(request).then(r => {
                if (!r.ok) throw Error('HTTP ' + r.status);
                return r.json();
            }));
        }
        try {
            const data = await drillRequests.get(masks);
            if (svg === target && maskBits() === masks) setDrills(data);
        } catch (error) {
            drillRequests.delete(masks);
            if (svg === target && maskBits() === masks) {
                appliedMasks = undefined;
                status.textContent = 'Could not update drill openings. ' + error.message;
            }
        }
    }
    const ns = 'http://www.w3.org/2000/svg';
    function state() {
        const overlays = catalog.layers.filter(l => enabled.has(l.id) && l.url);
        overlays.sort((a, b) => Number(b.group === 'Dielectrics') - Number(a.group === 'Dielectrics') ||
            (a.z ?? Infinity) - (b.z ?? Infinity));
        return { hidden: new Set(hidden), overlays };
    }
    function drawSvg() {
        if (!svg) return;
        labels.update();
        let style = svg.querySelector('[data-layer-style]');
        if (!style) {
            style = svg.ownerDocument.createElementNS(ns, 'style');
            style.setAttribute('data-layer-style', '');
            svg.append(style);
        }
        style.textContent = routingMode
            ? '#board-artwork > :not(#substrate), #drills {display:none} #substrate {filter:grayscale(1) brightness(.32)} svg {background:#30343a} svg > rect:first-of-type, svg > g[mask] > rect:first-of-type {fill:#30343a}'
            : surfaceLayerCss(hidden, bottom);
        let group = svg.querySelector('[data-layer-overlays]');
        if (!group) {
            group = svg.ownerDocument.createElementNS(ns, 'g');
            group.setAttribute('data-layer-overlays', '');
            group.setAttribute('pointer-events', 'none');
            svg.insertBefore(group, svg.querySelector('[data-board-selection]'));
        }
        const scale = Math.min(viewport.width / catalog.width, viewport.height / catalog.height);
        group.setAttribute('transform', `translate(${viewport.width / 2} ${viewport.height / 2}) scale(${bottom ? -scale : scale} ${scale})`);
        if (!routingMode) void updateDrills();
        const visible = routingMode ? routingArtwork().filter(l => l.url) : state().overlays;
        const elements = visible.map(l => {
            const image = svg.ownerDocument.createElementNS(ns, 'image');
            for (const [key,value] of Object.entries({ href:l.url, x:l.x - l.width / 2, y:-l.y - l.height / 2,
                width:l.width, height:l.height, opacity:routingMode ? (l === routing.active ? .9 : .56) :
                    l.group === 'Dielectrics' ? 0.45 : 1, preserveAspectRatio:'none' })) image.setAttribute(key, value);
            return image;
        });
        group.replaceChildren(...elements);
    }
    function update() {
        drawSvg();
        updateScene(state());
    }
    async function toggle(layer, box) {
        if (routingMode) {
            if (routing.byId.has(layer.id)) routing.setVisible(layer.id, box.checked);
            else {
                if (box.checked) routingExtras.add(layer.id); else routingExtras.delete(layer.id);
                updateRouting();
            }
            return;
        }
        if (layer.group === 'Surface') {
            if (box.checked) hidden.delete(layer.id); else hidden.add(layer.id);
        } else if (!box.checked) {
            enabled.delete(layer.id);
        } else {
            enabled.add(layer.id);
            if (!layer.url) {
                try { await loadLayer(layer); }
                catch (error) {
                    sources.delete(layer.id);
                    enabled.delete(layer.id);
                    box.checked = false;
                    status.textContent = 'Could not load ' + layer.name + '. ' + error.message;
                }
            }
        }
        update();
    }
    const groups = new Map();
    for (const layer of catalog.layers) {
        const key = layer.available ? layer.group : 'No drawable artwork';
        if (!groups.has(key)) {
            const group = document.createElement('details');
            group.open = key === 'Surface' || key === 'Internal copper';
            const summary = document.createElement('summary');
            summary.textContent = key;
            group.append(summary);
            groups.set(key, group);
        }
        const label = document.createElement('label'), box = document.createElement('input'), swatch = document.createElement('span');
        box.type = 'checkbox';
        box.className = 'form-check-input';
        box.checked = layer.group === 'Surface';
        box.disabled = !layer.available;
        boxes.set(layer, box);
        box.addEventListener('change', () => void toggle(layer, box));
        swatch.className = 'pcb-layer-swatch';
        swatch.style.backgroundColor = layer.color;
        label.append(box, swatch, document.createTextNode(layer.name));
        groups.get(key).append(label);
    }
    for (const key of ['Surface','Internal copper','Internal plane artwork','Dielectrics','Fabrication','Mechanical','Other','No drawable artwork'])
        if (groups.has(key)) list.append(groups.get(key));
    status.textContent = '';
    return { state, updateLabels: labels.update, setRouting(value, layerId) {
        const changed = routingMode !== value;
        routingMode = value;
        labelToggle.parentElement.hidden = frame.hidden;
        labelToggle.checked = labelSettings[value ? 'routing' : 'board'];
        labels.update();
        if (!changed && !layerId && !(value && routingArtwork().some(l => !l.url))) return;
        tabs.hidden = !value;
        if (value && firstRoutingView) {
            layerId ||= frame.dataset.boardSide === 'bottom' ? 32 : 1;
            firstRoutingView = false;
        }
        if (value && routing.byId.has(layerId) && routing.active?.id !== layerId) routing.activate(layerId);
        else updateRouting();
    }, showSvg(element, side, box) {
        svg = element;
        bottom = side === 'bottom';
        viewport = box;
        appliedMasks = undefined;
        setDrills = svg && drillArtwork(svg, box, Math.min(box.width / catalog.width, box.height / catalog.height), bottom);
        drawSvg();
    } };
}
