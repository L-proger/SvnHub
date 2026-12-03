for (const section of document.querySelectorAll('#pcb-compare')) {
    section.querySelector('#pcb-precision').addEventListener('change', event => {
        const url = new URL(location.href);
        url.searchParams.set('precision', event.target.value);
        url.hash = 'pcb-compare';
        location.assign(url);
    });
    const scene = section.querySelector('svg > g');
    if (!scene) continue;
    const svg = scene.ownerSVGElement;
    const side = section.querySelector('#pcb-layer');
    const clearSelection = section.querySelector('#pcb-clear-selection');
    const buttons = Array.from(section.querySelectorAll('button[aria-controls]'));
    const groups = Array.from(scene.querySelectorAll('.pcb-map-change'));
    const related = new Map(groups.map(group => [group.id, new Set()]));
    for (const part of scene.querySelectorAll('[data-related-nets]')) {
        for (const net of part.dataset.relatedNets.split(' ').filter(Boolean)) {
            related.get(part.id).add(net);
            related.get(net).add(part.id);
        }
    }
    const commonRoutes = scene.querySelector('[data-common-routes]');
    const contexts = new Map(Array.from(scene.querySelectorAll('[data-context-for]'), g => [g.dataset.contextFor, g]));
    const captions = section.querySelectorAll('[data-caption-for]');
    const modes = section.querySelectorAll('[data-mode]');
    const overlay = scene.querySelector('[data-board-overlay]');
    const partLabels = Array.from(scene.querySelectorAll('.pcb-part-label'));
    // Measure both revisions before applying view, layer and selection filters.
    const board = framedBox(scene, 1.08, 5);
    section.dataset.view = section.querySelector('[data-mode][aria-pressed="true"]').dataset.mode;
    let active = null;
    const originalPosition = document.createComment('selected geometry');
    let pinLabels = [];
    let fitWidth = 0;
    let frame = 0;

    function scheduleLabels() {
        if (!frame) frame = requestAnimationFrame(() => { frame = 0; labelPins(); });
    }

    function labelPins() {
        const scale = svg.getScreenCTM()?.a;
        if (!scale) return;
        svg.style.setProperty('--pcb-pin-radius', (3.5 / scale) + 'px');
        const bounds = svg.getBoundingClientRect();
        const occupied = [];
        for (const label of [...pinLabels, ...partLabels]) {
            label.style.display = 'none';
            if (occupied.length >= 32 || !label.parentElement.getClientRects().length) continue;
            label.style.display = 'inline';
            let placed = false;
            for (const [x, y, anchor] of [[7, -8, 'start'], [-7, -8, 'end'], [7, 17, 'start'], [-7, 17, 'end']]) {
                label.setAttribute('transform', `scale(${1 / scale}) translate(${x} ${y})`);
                label.setAttribute('text-anchor', anchor);
                const rect = label.getBoundingClientRect();
                if (rect.left < bounds.left || rect.right > bounds.right || rect.top < bounds.top || rect.bottom > bounds.bottom) continue;
                if (occupied.some(r => r.left < rect.right + 8 && rect.left < r.right + 8 && r.top < rect.bottom + 3 && rect.top < r.bottom + 3)) continue;
                occupied.push(rect);
                placed = true;
                break;
            }
            if (!placed) label.style.display = 'none';
        }
    }

    function changedBounds(groups) {
        for (const group of groups) {
            const box = group.getBBox();
            if (box.width || box.height) return box;
        }
    }

    function framedBox(target, margin, minimum) {
        svg.classList.add('pcb-fitting');
        // Routing groups are ordered by focus priority: changed copper, then changed pins.
        const edits = target.querySelectorAll(':scope > [data-fit-change]');
        let box = changedBounds(edits);
        if (!box && edits.length) {
            // For an addition viewed in Before (or a removal in After), frame the site of the edit.
            const mode = section.dataset.view;
            section.dataset.view = 'Overlay';
            box = changedBounds(edits) ?? target.getBBox();
            section.dataset.view = mode;
        }
        box ??= target.getBBox();
        svg.classList.remove('pcb-fitting');
        const w = Math.max(box.width * margin, minimum);
        const h = Math.max(box.height * margin, minimum);
        return new DOMRect(box.x + (box.width - w) / 2, box.y + (box.height - h) / 2, w, h);
    }

    function select(id, frameSelection = true) {
        const selected = id ? document.getElementById(id) : null;
        const previousContext = contexts.get(active?.id);
        if (previousContext) {
            previousContext.classList.add('pcb-surrounding');
            commonRoutes.append(previousContext);
        }
        if (originalPosition.parentNode) originalPosition.replaceWith(active);
        active?.classList.remove('selected');
        for (const label of pinLabels) label.classList.remove('pcb-component-pin');
        active = selected;
        clearSelection.disabled = !selected;
        if (selected?.matches('.pcb-surface-change, .pcb-outline-change')) {
            selected.before(originalPosition);
            // Raise the selection within the board artwork. Drill openings and labels
            // must still paint above selected copper.
            if (selected.parentNode !== overlay) scene.insertBefore(selected, overlay);
            if (selected.querySelector('[data-kind^="Keepout"]')) section.querySelector('#pcb-keepouts').checked = true;
            const mode = section.dataset.view;
            if (mode !== 'Overlay' && !selected.querySelector('[data-version="' + mode + '"]'))
                section.querySelector('[data-mode="Overlay"]').click();
        }
        pinLabels = selected?.querySelectorAll('.pcb-pin-label') ?? [];
        if (selected?.classList.contains('pcb-component')) {
            const owners = [selected.dataset.beforeOwner, selected.dataset.afterOwner];
            pinLabels = Array.from(related.get(id)).flatMap(net =>
                Array.from(document.getElementById(net).querySelectorAll('.pcb-pin-label[data-owner]'))
                    .filter(label => owners.includes(label.dataset.owner)));
            for (const label of pinLabels) label.classList.add('pcb-component-pin');
        }
        for (const caption of captions) caption.hidden = caption.dataset.captionFor !== id;
        const context = contexts.get(id);
        if (context) {
            context.classList.remove('pcb-surrounding');
            scene.insertBefore(context, overlay);
            scene.insertBefore(selected, overlay);
        }
        for (const group of groups)
            group.classList.toggle('muted', !!selected && group !== selected && !related.get(id).has(group.id));
        for (const button of buttons) {
            const target = button.getAttribute('aria-controls');
            button.setAttribute('aria-pressed', String(target === id));
            button.classList.toggle('pcb-related', !!selected && related.get(id).has(target));
        }
        if (frameSelection) {
            const box = selected ? framedBox(selected, 1.45, 2.5) : board;
            fitWidth = box.width;
            svg.setAttribute('viewBox', [box.x, box.y, box.width, box.height].join(' '));
        }
        selected?.classList.add('selected');
        labelPins();
    }

    function pointAt(event) {
        return new DOMPoint(event.clientX, event.clientY).matrixTransform(svg.getScreenCTM().inverse());
    }
    svg.addEventListener('wheel', event => {
        event.preventDefault();
        const anchor = pointAt(event);
        const {x, y, width, height} = svg.viewBox.baseVal;
        const viewport = svg.getBoundingClientRect();
        const scale = svg.getScreenCTM().a;
        const boardScale = Math.min(viewport.width / board.width, viewport.height / board.height);
        const ratio = Math.min(2 * scale / boardScale, Math.max(fitWidth / (32 * width), Math.exp(event.deltaY * .0015)));
        const w = width * ratio, h = height * ratio;
        let cx = anchor.x + (x + width / 2 - anchor.x) * ratio;
        let cy = anchor.y + (y + height / 2 - anchor.y) * ratio;
        const nextScale = scale / ratio;
        if (event.deltaY > 0 && nextScale <= boardScale) {
            // When the board fits, keep its edges in view even if the cursor is in a corner.
            const halfW = viewport.width / (2 * nextScale), halfH = viewport.height / (2 * nextScale);
            cx = Math.max(board.right - halfW, Math.min(cx, board.left + halfW));
            cy = Math.max(board.bottom - halfH, Math.min(cy, board.top + halfH));
        }
        svg.setAttribute('viewBox', [cx - w / 2, cy - h / 2, w, h].join(' '));
        scheduleLabels();
    }, {passive: false});
    let drag = null;
    let suppressClick = false;
    svg.addEventListener('pointerdown', event => {
        if (event.button !== 0 || !event.isPrimary) return;
        suppressClick = false;
        drag = {id: event.pointerId, anchor: pointAt(event), x: event.clientX, y: event.clientY};
    });
    svg.addEventListener('pointermove', event => {
        if (!drag || drag.id !== event.pointerId) return;
        if (!event.buttons) { drag = null; return; }
        if (!suppressClick) {
            if (Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < 3) return;
            svg.setPointerCapture(event.pointerId);
            svg.classList.add('is-panning');
            suppressClick = true;
        }
        const p = pointAt(event);
        const {x, y, width, height} = svg.viewBox.baseVal;
        svg.setAttribute('viewBox', [x + drag.anchor.x - p.x, y + drag.anchor.y - p.y, width, height].join(' '));
        scheduleLabels();
    });
    function stopPan(event) {
        if (drag?.id !== event.pointerId) return;
        drag = null;
        svg.classList.remove('is-panning');
    }
    svg.addEventListener('pointerup', stopPan);
    svg.addEventListener('pointercancel', stopPan);
    svg.addEventListener('lostpointercapture', stopPan);

    for (const button of buttons) button.addEventListener('click', () => select(button.getAttribute('aria-controls')));
    function revealRow(id) {
        const button = buttons.find(b => b.getAttribute('aria-controls') === id);
        if (button.hidden) {
            side.value = '';
            side.dispatchEvent(new Event('change'));
        }
        const list = button.closest('details');
        if (list) list.open = true;
        select(id);
        button.scrollIntoView({block: 'nearest'});
    }
    for (const link of section.querySelectorAll('[data-select-net]'))
        link.addEventListener('click', () => revealRow(link.dataset.selectNet));
    scene.addEventListener('click', event => {
        if (suppressClick) return;
        const target = event.target.closest('[data-select-part], .pcb-map-change');
        if (target) revealRow(target.dataset.selectPart || target.id);
    });
    side.addEventListener('change', () => {
        const excluded = element => !!side.value && element.hasAttribute('data-filters') && !element.dataset.filters.split(' ').includes(side.value);
        for (const shape of scene.querySelectorAll('[data-filters]'))
            shape.classList.toggle('side-hidden', excluded(shape));
        for (const button of buttons) button.hidden = excluded(button);
        for (const list of section.querySelectorAll('.pcb-change-list details'))
            list.querySelector('p').hidden = !!list.querySelector('button:not([hidden])');
        const selected = buttons.find(button => !button.hidden && button.getAttribute('aria-pressed') === 'true');
        const id = selected?.getAttribute('aria-controls');
        select(id, id !== active?.id);
    });
    for (const button of modes) button.addEventListener('click', () => {
        section.dataset.view = button.dataset.mode;
        for (const other of modes) {
            other.setAttribute('aria-pressed', String(other === button));
            other.classList.toggle('active', other === button);
        }
        labelPins();
    });
    clearSelection.addEventListener('click', () => select(null, false));
    section.querySelector('#pcb-fit').addEventListener('click', () => select(null));
    select(null);
    new ResizeObserver(scheduleLabels).observe(svg);
}
