import { geometry, onPick, pick } from './altium-probe-geometry.js';

const ns = 'http://www.w3.org/2000/svg';
const primary = '#ff8c14', related = '#00a3c4';

function drawSymbolSections(group, sections) {
    const doc = group.ownerDocument;
    const body = doc.createElementNS(ns, 'path');
    body.setAttribute('d', sections.map(({ shape }) => geometry(shape)).join(' '));
    body.setAttribute('fill', primary);
    body.setAttribute('fill-opacity', '.15');
    group.append(body);

    // Stroke all section edges, then mask away those inside any section.
    // The compound fill covers overlaps once and keeps separate sections separate.
    const outline = doc.createElementNS(ns, 'path');
    outline.setAttribute('d', body.getAttribute('d'));
    outline.setAttribute('stroke-width', '2.5');
    outline.setAttribute('stroke', primary);
    outline.setAttribute('fill', 'none');
    if (sections.length > 1) {
        const mask = doc.createElementNS(ns, 'mask');
        mask.id = 'altium-selection-perimeter';
        const perimeter = outline.cloneNode();
        perimeter.setAttribute('stroke', 'white');
        perimeter.setAttribute('fill', 'black');
        perimeter.setAttribute('paint-order', 'stroke fill');
        mask.append(perimeter);
        group.append(mask);
        outline.setAttribute('mask', 'url(#' + mask.id + ')');
    }
    group.append(outline);
}

async function openInspector(root) {
    const find = selector => root.querySelector(selector);
    const [schFrame, pcbFrame] = root.querySelectorAll('iframe');
    const stage = find('[data-altium-stage]');
    const select = find('[data-linked-sheet]');
    const clear = find('[data-linked-clear]');
    const locate = find('[data-linked-locate]');
    const title = find('[data-linked-title]');
    const info = find('[data-linked-info]');
    const contacts = find('[data-linked-contacts]');
    const urls = new Map(Array.from(select.options, o => [o.dataset.path, new URL(o.value, document.baseURI).href]));
    if (select.value) schFrame.src = urls.get(select.selectedOptions[0].dataset.path);
    find('[data-board-url]').addEventListener('change', e => location.assign(e.target.value));
    const expand = find('[data-linked-expand]');
    expand.hidden = !document.fullscreenEnabled;
    expand.onclick = () => (document.fullscreenElement ? document.exitFullscreen() : root.requestFullscreen()).catch(() => expand.focus());
    document.addEventListener('fullscreenchange', () => {
        expand.textContent = document.fullscreenElement === root ? 'Exit full screen' : 'Expand view';
    });

    const response = await fetch(root.dataset.indexUrl);
    if (!response.ok) throw new Error('HTTP ' + response.status);
    const data = await response.json();
    const sheets = data.sheets.filter(s => urls.has(s.path));
    if (!sheets.length) throw new Error('No matching schematic sheets');
    select.replaceChildren(...sheets.map((s,i) => new Option(s.label, i)));
    let sheet = sheets[0], selected = null;
    let focusSheetAfterDraw = false;
    const schToPcb = new Map(data.links), pcbToSch = new Map(data.links.map(([s,p]) => [p,s]));
    const boardIndices = new Map(data.pcb.map((s,i) => [s,i]));
    const components = new Map(data.pcb.filter(s => s.kind === 'component').map(s => [s.component,s]));
    const overlays = new Map();
    const name = id => data.parts[id]?.name ?? '';
    function label(s) {
        if (s.kind === 'component') return name(s.component);
        if (s.kind === 'pad' || s.kind === 'pin') return (name(s.component) || 'Pad') + '.' + (s.number || '?');
        return s.kind[0].toUpperCase() + s.kind.slice(1);
    }

    function choose(shape, board) {
        selected = null;
        focusSheetAfterDraw = false;
        if (shape) {
            const component = shape.component;
            const padIds = new Set(board && shape.kind === 'pad' ? [boardIndices.get(shape)] : shape.pads ?? []);
            selected = { shape, board, component, padIds,
                pcbNet: board ? shape.net : schToPcb.get(shape.net) ?? -1,
                schNet: board ? pcbToSch.get(shape.net) ?? -1 : shape.net };
            if (board) {
                const candidates = [sheet, ...sheets.filter(s => s !== sheet)];
                const exact = candidates.find(s => s.shapes.some(v => colorFor(v, false) === primary));
                const next = exact ?? candidates.find(s => s.shapes.some(v => colorFor(v, false)));
                if (next) {
                    setSheet(next);
                    focusSheetAfterDraw = true;
                }
            }
        }
        refresh();
    }

    function colorFor(s, board) {
        if (!selected || !s.points.length) return null;
        if (s === selected.shape) return primary;
        if (selected.shape.kind === 'component')
            return s.component === selected.component && (s.kind === 'component' || (board && s.kind === 'pad')) ? primary : null;
        if (s.kind === 'pin' && s.pads?.some(id => selected.padIds.has(id))) return primary;
        if (board && s.kind === 'pad' && selected.padIds.has(boardIndices.get(s))) return primary;
        if (s.net >= 0 && s.net === (board ? selected.pcbNet : selected.schNet)) return related;
        return null;
    }

    function setSheet(next) {
        sheet = next;
        select.value = String(sheets.indexOf(next));
        if (schFrame.getAttribute('src') !== urls.get(next.path)) {
            overlays.delete(schFrame);
            schFrame.src = urls.get(next.path);
        }
    }

    function entries(shapes, board) {
        if (!selected) return [];
        const results = [];
        for (const shape of shapes) {
            const color = colorFor(shape, board);
            if (color) results.push({ shape, color });
        }
        return results.sort((a,b) => Number(a.color === primary) - Number(b.color === primary));
    }

    function draw(frame, items) {
        const group = overlays.get(frame);
        if (!group) return;
        const board = frame === pcbFrame;
        const frag = group.ownerDocument.createDocumentFragment();
        const primaryGroup = group.ownerDocument.createElementNS(ns, 'g');
        if (!board && selected?.shape.kind === 'component' && items.length) {
            drawSymbolSections(primaryGroup, items);
        } else {
            for (const { shape, color } of items) {
                const path = group.ownerDocument.createElementNS(ns, 'path');
                path.setAttribute('d', geometry(shape));
                const area = ['pad','via','component'].includes(shape.kind);
                path.setAttribute('fill', area ? color : 'none');
                path.setAttribute('fill-opacity', shape.kind === 'component' ? '.15' : '.7');
                path.setAttribute('stroke', color);
                path.setAttribute('stroke-width', board ? Math.max(.09, area ? .09 : shape.width) : 2.5);
                (color === primary ? primaryGroup : frag).append(path);
            }
        }
        if (primaryGroup.childElementCount) {
            primaryGroup.dataset.primary = '';
            frag.append(primaryGroup);
        }
        group.replaceChildren(frag);
        if (!board && focusSheetAfterDraw) {
            focusSheetAfterDraw = false;
            locateOnSheet();
        }
    }

    function attach(frame, board) {
        const svg = frame.contentDocument?.querySelector('svg');
        if (!svg || overlays.get(frame)?.ownerSVGElement === svg) return;
        if (!board && frame.contentDocument.URL !== urls.get(sheet.path)) return;
        const group = svg.ownerDocument.createElementNS(ns,'g');
        group.setAttribute('pointer-events','none');
        group.setAttribute('stroke-linecap','round');
        group.setAttribute('stroke-linejoin','round');
        const layer = board && new URL(frame.contentDocument.URL).searchParams.get('side') === 'bottom' ? 32 : 1;
        if (board) group.setAttribute('transform','translate(' + data.width/2 + ' ' + data.height/2 + ') scale(' +
            (layer === 32 ? -data.scale : data.scale) + ' ' + data.scale + ')');
        svg.append(group);
        overlays.set(frame,group);
        onPick(svg, e => {
            const matrix = group.getScreenCTM();
            if (!matrix) return;
            const p = new DOMPoint(e.clientX,e.clientY).matrixTransform(matrix.inverse());
            const shape = pick(board ? data.pcb : sheet.shapes, p.x,p.y, 3 / Math.hypot(matrix.a,matrix.b),board ? layer : 0);
            choose(shape, board);
        });
        draw(frame, entries(board ? data.pcb : sheet.shapes, board));
    }

    function boardHighlight(items) {
        stage.dispatchEvent(new CustomEvent('board-highlight', { detail: { entries: items,
            component: selected?.shape.kind === 'component' ? selected.component : -1 } }));
    }
    function refresh() {
        const pcb = entries(data.pcb,true), sch = entries(sheet.shapes,false);
        draw(pcbFrame,pcb);
        draw(schFrame,sch);
        boardHighlight(pcb);
        locate.hidden = !sch.length;
        clear.hidden = !selected;
        contacts.replaceChildren();
        info.textContent = '';
        if (!selected) {
            title.textContent = 'Select a component, pad or connection in either view';
            return;
        }
        const { shape, component, pcbNet, schNet, board } = selected;
        const netName = data.pcbNets[pcbNet] ?? data.schNets[schNet];
        const part = data.parts[component];
        const caption = label(shape);
        title.textContent = [caption,netName].filter(Boolean).join(' · ');
        const details = [part?.value, part?.footprint];
        if (board && shape.layer) details.push(shape.layer === 74 ? 'Multilayer' :
            shape.layer === 1 ? 'Top layer' : shape.layer === 32 ? 'Bottom layer' : 'Layer ' + shape.layer);
        if (board && ['track','arc'].includes(shape.kind)) details.push('Width ' + Number(shape.width.toFixed(3)) + ' mm');
        const onSheets = sheets.filter(s => s.shapes.some(v => colorFor(v,false)));
        details.push(onSheets.length ? onSheets.map(s => s.label).join(', ') : 'No confirmed schematic match');
        if (!board && !pcb.length) details.push('No confirmed board match');
        info.textContent = details.filter(Boolean).join(' · ');

        const addContact = (text, action) => {
            const button = document.createElement('button');
            button.type = 'button';
            button.className = 'btn btn-sm btn-outline-secondary';
            button.textContent = text;
            button.onclick = action;
            contacts.append(button);
        };
        if (shape.kind !== 'component' && components.has(component))
            addContact('Component ' + name(component), () => choose(components.get(component),true));
        for (const pad of data.pcb) {
            if (pad.kind !== 'pad') continue;
            const belongs = shape.kind === 'component' ? pad.component === component : pcbNet >= 0 && pad.net === pcbNet;
            if (belongs) addContact(label(pad), () => choose(pad,true));
        }
    }

    clear.onclick = () => choose(null);
    function locateOnSheet() {
        const group = overlays.get(schFrame);
        if (!group?.childElementCount) return;
        const target = group.querySelector('[data-primary]') ?? group;
        schFrame.closest('[data-altium-preview]').dispatchEvent(new CustomEvent('altium-locate', {detail: target.getBBox()}));
    }
    locate.onclick = locateOnSheet;
    select.onchange = () => {
        focusSheetAfterDraw = false;
        setSheet(sheets[Number(select.value)]);
        refresh();
    };
    stage.addEventListener('board-pick', e => {
        const {component,x,y,layer} = e.detail;
        const shape = component >= 0 ? components.get(component) : Number.isFinite(x) ? pick(data.pcb,x,y,.035,layer) : null;
        choose(shape,true);
    });
    stage.addEventListener('board-probe-ready', () => boardHighlight(entries(data.pcb,true)));
    for (const frame of [schFrame,pcbFrame]) {
        frame.addEventListener('load', () => attach(frame,frame === pcbFrame));
    }
    setSheet(sheet);
    attach(schFrame,false);
    attach(pcbFrame,true);
    refresh();
}

for (const root of document.querySelectorAll('[data-altium-linked]')) {
    openInspector(root).catch(error => {
        root.querySelector('[data-linked-title]').textContent = 'Connections unavailable. ' + error.message;
    });
}
