import { boardSelectionBrightness, geometry, hit, isOnBoardLayer, onPick, pick, selectionColors } from './altium-probe-geometry.js';

const ns = 'http://www.w3.org/2000/svg';
const { primary, boardNet, schematicNet } = selectionColors;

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
    const schFrame = find('[data-altium-frame="schematic"]');
    const pcbFrame = find('[data-altium-frame="board"]');
    const stage = find('[data-altium-stage]');
    const select = find('[data-linked-sheet]');
    const clear = find('[data-linked-clear]');
    const copy = find('[data-linked-copy]');
    const boardSelect = find('[data-board-url]');
    const locate = find('[data-linked-locate]');
    const title = find('[data-linked-title]');
    const info = find('[data-linked-info]');
    const contacts = find('[data-linked-contacts]');
    const urls = new Map(Array.from(select?.options ?? [], o => [o.dataset.path, new URL(o.value, document.baseURI).href]));
    if (select?.value) schFrame.src = urls.get(select.selectedOptions[0].dataset.path);
    boardSelect?.addEventListener('change', e => location.assign(e.target.value));
    const expand = find('[data-linked-expand]');
    if (expand) {
        expand.hidden = !document.fullscreenEnabled;
        expand.onclick = () => (document.fullscreenElement ? document.exitFullscreen() : root.requestFullscreen()).catch(() => expand.focus());
        document.addEventListener('fullscreenchange', () => {
            expand.textContent = document.fullscreenElement === root ? 'Exit full screen' : 'Expand view';
        });
    }

    const response = await fetch(root.dataset.indexUrl);
    if (!response.ok) throw new Error('HTTP ' + response.status);
    const data = await response.json();
    if (pcbFrame) {
        pcbFrame.pcbArtwork = { shapes: data.pcb, scale: data.scale, nets: data.pcbNets };
        pcbFrame.dispatchEvent(new Event('board-artwork-ready'));
    }
    const sheets = select ? data.sheets.filter(s => urls.has(s.path)) : data.sheets;
    if (schFrame && !sheets.length) throw new Error('No matching schematic sheets');
    if (schFrame && !select) urls.set(sheets[0].path, schFrame.src);
    select?.replaceChildren(...sheets.map((s,i) => new Option(s.label, i)));
    let sheet = sheets[0], selected = null;
    let focusSheetAfterDraw = false;
    const schToPcb = new Map(data.links), pcbToSch = new Map(data.links.map(([s,p]) => [p,s]));
    const boardIndices = new Map(data.pcb.map((s,i) => [s,i]));
    const components = new Map(data.pcb.filter(s => s.kind === 'component').map(s => [s.component,s]));
    const overlays = new Map();
    let boardLayer = 1;
    let boardSelection = { entries: [], component: -1 };
    let drawn2d, drawn3d;
    const name = id => data.parts[id]?.name ?? '';
    function label(s) {
        if (s.kind === 'component') return name(s.component);
        if (s.kind === 'pad' || s.kind === 'pin') return (name(s.component) || 'Pad') + '.' + (s.number || '?');
        return s.kind[0].toUpperCase() + s.kind.slice(1);
    }

    function choose(shape, board, origin = sheet, restoring = false) {
        selected = null;
        focusSheetAfterDraw = false;
        if (shape) {
            const component = shape.component;
            const padIds = new Set(board && shape.kind === 'pad' ? [boardIndices.get(shape)] : shape.pads ?? []);
            selected = { shape, board, component, padIds, origin,
                pcbNet: board ? shape.net : schToPcb.get(shape.net) ?? -1,
                schNet: board ? pcbToSch.get(shape.net) ?? -1 : shape.net };
            if (restoring) {
                focusSheetAfterDraw = true;
            } else if (board && sheet) {
                const candidates = [sheet, ...sheets.filter(s => s !== sheet)];
                const exact = candidates.find(s => s.shapes.some(v => colorFor(v, false) === primary));
                const next = exact ?? candidates.find(s => s.shapes.some(v => colorFor(v, false)));
                if (next) {
                    setSheet(next);
                    focusSheetAfterDraw = true;
                }
            }
        }
        boardSelection = { entries: entries(data.pcb, true),
            component: selected?.shape.kind === 'component' ? selected.component : -1 };
        refresh();
    }

    function colorFor(s, board) {
        if (!selected || !s.points.length) return null;
        if (s === selected.shape) return primary;
        if (selected.shape.kind === 'component')
            return s.component === selected.component && (s.kind === 'component' || (board && s.kind === 'pad')) ? primary : null;
        if (s.kind === 'pin' && s.pads?.some(id => selected.padIds.has(id))) return primary;
        if (board && s.kind === 'pad' && selected.padIds.has(boardIndices.get(s))) return primary;
        if (s.net >= 0 && s.net === (board ? selected.pcbNet : selected.schNet)) return board ? boardNet : schematicNet;
        return null;
    }

    function setSheet(next) {
        sheet = next;
        if (select) select.value = String(sheets.indexOf(next));
        if (schFrame.src !== urls.get(next.path)) {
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
        if (board) {
            const artwork = group.ownerDocument.getElementById('board-artwork');
            if (artwork) artwork.style.filter = boardSelection.entries.length ? `brightness(${boardSelectionBrightness})` : '';
            const layers = group.ownerDocument.querySelector('[data-layer-overlays]');
            if (layers) layers.style.filter = frame.pcbRouting && items.length ? `brightness(${boardSelectionBrightness})` : '';
        }
        const frag = group.ownerDocument.createDocumentFragment();
        const primaryGroup = group.ownerDocument.createElementNS(ns, 'g');
        if (!board && selected?.shape.kind === 'component' && items.length) {
            drawSymbolSections(primaryGroup, items);
        } else {
            for (const { shape, color, layer } of items) {
                const path = group.ownerDocument.createElementNS(ns, 'path');
                if (layer) path.dataset.layer = layer.id;
                path.setAttribute('d', geometry(shape));
                const area = ['pad','via','component'].includes(shape.kind);
                path.setAttribute('fill', area && !(layer && shape.kind === 'via') ? color : 'none');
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
        const svg = frame?.contentDocument?.querySelector('svg');
        if (!svg || overlays.get(frame)?.ownerSVGElement === svg) return;
        if (!board && frame.contentDocument.URL !== urls.get(sheet.path)) return;
        const group = svg.ownerDocument.createElementNS(ns,'g');
        group.setAttribute('pointer-events','none');
        group.setAttribute('stroke-linecap','round');
        group.setAttribute('stroke-linejoin','round');
        const layer = board && new URL(frame.contentDocument.URL).searchParams.get('side') === 'bottom' ? 32 : 1;
        if (board) {
            group.dataset.boardSelection = '';
            group.setAttribute('transform','translate(' + data.width/2 + ' ' + data.height/2 + ') scale(' +
                (layer === 32 ? -data.scale : data.scale) + ' ' + data.scale + ')');
        }
        svg.append(group);
        overlays.set(frame,group);
        onPick(svg, e => {
            if (board && frame.closest('.is-measuring')) return;
            const matrix = group.getScreenCTM();
            if (!matrix) return;
            const p = new DOMPoint(e.clientX,e.clientY).matrixTransform(matrix.inverse());
            const tolerance = 3 / Math.hypot(matrix.a, matrix.b);
            const shape = board && frame.pcbRouting ? frame.pcbRouting.pick(data.pcb, p.x, p.y, tolerance)
                : pick(board ? data.pcb : sheet.shapes, p.x, p.y, tolerance, board ? layer : 0);
            choose(shape, board);
        });
        if (board) {
            boardLayer = layer;
            drawn2d = undefined;
            updateBoardHighlight();
        } else {
            draw(frame, entries(sheet.shapes, false));
        }
    }

    function updateBoardHighlight() {
        if (pcbFrame && !pcbFrame.hidden && drawn2d !== boardSelection && overlays.has(pcbFrame)) {
            const routing = pcbFrame.pcbRouting;
            draw(pcbFrame, routing ? routing.highlight(boardSelection.entries, primary) :
                boardSelection.entries.filter(({ shape }) => isOnBoardLayer(shape, boardLayer)));
            drawn2d = boardSelection;
        }
        if (stage && !stage.hidden && drawn3d !== boardSelection) {
            stage.dispatchEvent(new CustomEvent('board-highlight', { detail: boardSelection }));
            drawn3d = boardSelection;
        }
    }
    function refresh() {
        const pcb = boardSelection.entries, sch = entries(sheet?.shapes ?? [],false);
        updateBoardHighlight();
        draw(schFrame,sch);
        locate.hidden = !sch.length;
        clear.hidden = !selected;
        copy.hidden = !selected;
        contacts.replaceChildren();
        info.textContent = '';
        if (!selected) {
            title.textContent = select ? 'Select a component, pad or connection in either view' : pcbFrame
                ? 'Select a component, pad or connection on the board' : 'Select a component, pin or wire on the schematic';
            return;
        }
        const { shape, component, pcbNet, schNet, board } = selected;
        const netName = data.pcbNets[pcbNet] ?? data.schNets[schNet];
        const part = data.parts[component];
        const caption = label(shape);
        const isComponent = shape.kind === 'component';
        const value = part?.value;
        title.textContent = [caption, isComponent && value !== caption && value, netName].filter(Boolean).join(' · ');
        const details = [!isComponent && value, part?.footprint !== value && part?.footprint];
        const layerName = id => pcbFrame?.pcbRouting?.byId.get(id)?.name ??
            (id === 74 ? 'Multilayer' : id === 1 ? 'Top layer' : id === 32 ? 'Bottom layer' : 'Layer ' + id);
        if (board && shape.layer) details.push(shape.kind === 'via' && shape.endLayer ?
            layerName(shape.layer) + ' → ' + layerName(shape.endLayer) : layerName(shape.layer));
        if (board && ['track','arc'].includes(shape.kind)) details.push('Width ' + Number(shape.width.toFixed(3)) + ' mm');
        if (select) {
            const onSheets = sheets.filter(s => s.shapes.some(v => colorFor(v,false)));
            details.push(onSheets.length ? onSheets.map(s => s.label).join(', ') : 'No confirmed schematic match');
            if (!board && !pcb.length) details.push('No confirmed board match');
        }
        info.textContent = details.filter(Boolean).join(' · ');

        const addContact = (text, action) => {
            const button = document.createElement('button');
            button.type = 'button';
            button.className = 'btn btn-sm btn-outline-secondary';
            button.textContent = text;
            button.onclick = action;
            contacts.append(button);
        };
        const contactShapes = pcbFrame ? data.pcb : sheet.shapes;
        const routing = pcbFrame?.pcbRouting;
        if (routing && shape.kind === 'via' && pcbNet >= 0) {
            const [x, y] = shape.points;
            const touching = new Set(pcb.filter(({ shape: s }) => ['track', 'arc', 'pad'].includes(s.kind) &&
                hit(s, x, y, 0)).map(({ shape: s }) => s.layer));
            for (const layer of routing.byId.values())
                if (touching.has(layer.id) && routing.contains(shape, layer))
                    addContact('Follow on ' + layer.name, () => routing.activate(layer.id));
        }
        const owner = pcbFrame ? components.get(component) : contactShapes.find(s => s.component === component && s.kind === 'component');
        if (shape.kind !== 'component' && owner)
            addContact('Component ' + name(component), () => choose(owner, !!pcbFrame));
        const net = pcbFrame ? pcbNet : schNet;
        for (const contact of contactShapes) {
            if (contact.kind !== (pcbFrame ? 'pad' : 'pin')) continue;
            const belongs = shape.kind === 'component' ? contact.component === component : net >= 0 && contact.net === net;
            if (belongs && contact.points.length) addContact(label(contact), () => choose(contact, !!pcbFrame));
        }
    }

    clear.onclick = () => choose(null);
    copy.onclick = () => {
        const url = new URL(boardSelect?.value ?? root.dataset.selectionUrl, document.baseURI);
        const state = new URLSearchParams({ source: selected.board ? 'board' : 'schematic', object: selected.shape.id });
        if (pcbFrame) {
            state.set('mode', find('[data-altium-mode].active').dataset.altiumMode);
            state.set('side', find('[data-altium-side].active').dataset.altiumSide);
            if (pcbFrame.pcbRouting?.active) state.set('layer', pcbFrame.pcbRouting.active.id);
        }
        if (select) {
            state.set('sheet', sheet.path);
            if (sheet.instance) state.set('instance', sheet.instance);
        }
        if (!selected.board && selected.origin !== sheet) {
            state.set('origin', selected.origin.path);
            if (selected.origin.instance) state.set('originInstance', selected.origin.instance);
        }
        url.hash = state.toString();
        copy.dataset.copyText = url.href;
    };
    function locateOnSheet() {
        const group = overlays.get(schFrame);
        if (!group?.childElementCount) return;
        const target = group.querySelector('[data-primary]') ?? group;
        schFrame.closest('[data-altium-preview]').dispatchEvent(new CustomEvent('altium-locate', {detail: target.getBBox()}));
    }
    locate.onclick = locateOnSheet;
    select?.addEventListener('change', () => {
        focusSheetAfterDraw = false;
        setSheet(sheets[Number(select.value)]);
        refresh();
    });
    stage?.addEventListener('board-pick', e => {
        const {component,x,y,layer} = e.detail;
        const shape = component >= 0 ? components.get(component) : Number.isFinite(x) ? pick(data.pcb,x,y,.035,layer,e.detail.componentsVisible) : null;
        choose(shape,true);
    });
    stage?.addEventListener('board-mode-change', updateBoardHighlight);
    pcbFrame?.addEventListener('board-routing-change', () => {
        drawn2d = undefined;
        refresh();
    });
    stage?.addEventListener('board-probe-ready', () => {
        drawn3d = undefined;
        updateBoardHighlight();
    });
    for (const frame of [schFrame,pcbFrame].filter(Boolean)) {
        frame.addEventListener('load', () => attach(frame,frame === pcbFrame));
    }
    const restore = () => {
        const state = new URLSearchParams(location.hash.slice(1));
        if (!state.has('object')) return choose(null);
        const lookup = (path, instance) => sheets.find(s => s.path === path && (s.instance ?? null) === instance);
        const visible = select ? lookup(state.get('sheet'), state.get('instance')) : sheet;
        const origin = state.has('origin') ? lookup(state.get('origin'), state.get('originInstance')) : visible;
        const board = state.get('source') === 'board';
        const shapes = board ? data.pcb : state.get('source') === 'schematic' ? origin?.shapes : null;
        const wrongBoard = boardSelect && new URL(boardSelect.value, document.baseURI).searchParams.get('document')
            !== new URL(location.href).searchParams.get('document');
        const shape = shapes?.find(s => s.id === state.get('object'));
        if ((select && !visible) || !shape || wrongBoard) {
            choose(null);
            title.textContent = 'The linked selection is unavailable in this revision.';
            return;
        }
        if (visible) setSheet(visible);
        choose(shape, board, origin, true);
    };
    if (sheet) setSheet(sheet);
    attach(schFrame,false);
    attach(pcbFrame,true);
    restore();
    window.addEventListener('hashchange', restore);
}

for (const root of document.querySelectorAll('[data-altium-linked], [data-altium-preview]')) {
    if (!root.dataset.indexUrl) continue;
    openInspector(root).catch(error => {
        root.querySelector('[data-linked-title]').textContent = 'Connections unavailable. ' + error.message;
    });
}
