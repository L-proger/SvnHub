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
            const artwork = [...svg.children].filter(el => el.matches('g,path,rect') && !el.hasAttribute('data-layer-overlays'));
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
    let svg, bottom, viewport, setDrills, appliedMasks;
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
        let style = svg.querySelector('[data-layer-style]');
        if (!style) {
            style = svg.ownerDocument.createElementNS(ns, 'style');
            style.setAttribute('data-layer-style', '');
            svg.append(style);
        }
        style.textContent = surfaceLayerCss(hidden, bottom);
        let group = svg.querySelector('[data-layer-overlays]');
        if (!group) {
            group = svg.ownerDocument.createElementNS(ns, 'g');
            group.setAttribute('data-layer-overlays', '');
            group.setAttribute('pointer-events', 'none');
            svg.append(group);
        }
        const scale = Math.min(viewport.width / catalog.width, viewport.height / catalog.height);
        group.setAttribute('transform', `translate(${viewport.width / 2} ${viewport.height / 2}) scale(${bottom ? -scale : scale} ${scale})`);
        void updateDrills();
        const elements = state().overlays.map(l => {
            const image = svg.ownerDocument.createElementNS(ns, 'image');
            for (const [key,value] of Object.entries({ href:l.url, x:l.x - l.width / 2, y:-l.y - l.height / 2,
                width:l.width, height:l.height, opacity:l.group === 'Dielectrics' ? 0.45 : 1, preserveAspectRatio:'none' })) image.setAttribute(key, value);
            return image;
        });
        group.replaceChildren(...elements);
    }
    function update() {
        drawSvg();
        updateScene(state());
    }
    async function toggle(layer, box) {
        if (layer.group === 'Surface') {
            if (box.checked) hidden.delete(layer.id); else hidden.add(layer.id);
        } else if (!box.checked) {
            enabled.delete(layer.id);
        } else {
            enabled.add(layer.id);
            if (!layer.url) {
                if (!sources.has(layer.id)) {
                    const request = new URL(url);
                    request.searchParams.set('layer', layer.id);
                    sources.set(layer.id, fetch(request).then(async r => {
                        if (!r.ok) throw Error('HTTP ' + r.status);
                        return URL.createObjectURL(await r.blob());
                    }));
                }
                try { layer.url = await sources.get(layer.id); }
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
        box.addEventListener('change', () => void toggle(layer, box));
        swatch.className = 'pcb-layer-swatch';
        swatch.style.backgroundColor = layer.color;
        label.append(box, swatch, document.createTextNode(layer.name));
        groups.get(key).append(label);
    }
    for (const key of ['Surface','Internal copper','Internal plane artwork','Dielectrics','Fabrication','Mechanical','Other','No drawable artwork'])
        if (groups.has(key)) list.append(groups.get(key));
    status.textContent = '';
    return { state, showSvg(element, side, box) {
        svg = element;
        bottom = side === 'bottom';
        viewport = box;
        appliedMasks = undefined;
        setDrills = svg && drillArtwork(svg, box, Math.min(box.width / catalog.width, box.height / catalog.height), bottom);
        drawSvg();
    } };
}
