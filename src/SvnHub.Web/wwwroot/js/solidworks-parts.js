// Paths come from assembly placements. Imported multi-body parts can also
// have slash-separated body names. Equal body names still denote distinct solids.
export function objectTree(objects, vertexCount, fileName) {
    const root = { children: new Map(), members: [], depth: -1 };
    for (const [i, object] of objects.entries()) {
        const label = object.path || object.name || (objects.length === 1 ? fileName : 'Body ' + (i + 1));
        const path = label.split('/').filter(Boolean);
        if (!path.length) path.push(label);
        const member = { start: object.start, end: objects[i + 1]?.start ?? vertexCount, visible: true };
        root.members.push(member);
        let parent = root;
        for (const [j, item] of path.entries()) {
            const key = !object.path && j === path.length - 1 ? i : item;
            if (!parent.children.has(key)) {
                const name = object.path ? item.replace(/(-\d+)@.*$/, '$1') : item;
                parent.children.set(key, {
                    name, parent, depth: parent.depth + 1, members: [], children: new Map(),
                    expanded: objects.length <= 12,
                });
            }
            parent = parent.children.get(key);
            parent.members.push(member);
        }
        member.node = parent;
    }
    if (root.children.size === 1) root.children.values().next().value.expanded = true;

    function ownerOf(vertex) {
        let low = 0, high = root.members.length;
        while (low < high) {
            const mid = (low + high) >>> 1;
            const member = root.members[mid];
            if (vertex < member.start) high = mid;
            else if (vertex >= member.end) low = mid + 1;
            else return member.node;
        }
    }

    function setVisibility(node, show, isolate = false) {
        if (isolate) for (const member of root.members) member.visible = false;
        for (const member of node.members) member.visible = show;
    }

    // Allocate only after interaction. The renderer retains the visibility
    // mask for silhouettes, so selection uses a separate scratch buffer.
    let visible, selected;
    function mask(node = root) {
        const result = node === root
            ? (visible ??= new Uint8Array(vertexCount))
            : (selected ??= new Uint8Array(vertexCount));
        result.fill(0);
        for (const member of node.members) {
            if (member.visible) result.fill(1, member.start, member.end);
        }
        return result;
    }
    return { root, ownerOf, setVisibility, mask };
}

function onPick(canvas, pick) {
    let down;
    canvas.addEventListener('pointerdown', event => {
        down = event.isPrimary && event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey
            ? event : null;
    });
    function isClick(event) {
        return down && event.pointerId === down.pointerId &&
            Math.hypot(event.clientX - down.clientX, event.clientY - down.clientY) <= 4;
    }
    canvas.addEventListener('pointermove', event => {
        if (!isClick(event)) down = null;
    });
    canvas.addEventListener('pointercancel', () => { down = null; });
    canvas.addEventListener('pointerup', event => {
        if (isClick(event)) pick(event.clientX, event.clientY);
        down = null;
    });
}

function shown(node) {
    return node.members.reduce((count, member) => count + Number(member.visible), 0);
}

function fullName(node) {
    const path = [];
    for (; node.parent; node = node.parent) path.push(node.name);
    return path.reverse().join(' / ');
}

export function bindParts(viewer, canvas, tree, parts, pick, render) {
    const panel = viewer.querySelector('[data-model-parts]');
    if (!panel) return;
    const { root, ownerOf, mask } = tree;
    const toggle = panel.querySelector('[data-parts-toggle]');
    const count = panel.querySelector('[data-parts-count]');
    const list = panel.querySelector('#model-parts-list');
    const filter = panel.querySelector('[data-parts-filter]');
    const rows = panel.querySelector('[data-parts-rows]');
    const actions = viewer.querySelector('[data-part-actions]');
    const label = actions.querySelector('[data-part-name]');
    const hide = actions.querySelector('[data-part-hide]');
    const isolate = actions.querySelector('[data-part-isolate]');
    const restore = actions.querySelector('[data-part-restore]');
    const clear = actions.querySelector('[data-part-clear]');
    const total = root.members.length;
    let selection = null;
    const entries = new Map();

    function refresh() {
        const visible = shown(root);
        count.textContent = visible + ' / ' + total;
        restore.hidden = visible === total;
        actions.hidden = !selection && restore.hidden;
        label.hidden = hide.hidden = clear.hidden = !selection;
        isolate.hidden = !selection || selection.members.length === total;
        isolate.disabled = !!selection && shown(selection) === visible && selection.members.length === visible;
        label.textContent = selection?.name ?? '';
        label.title = selection ? fullName(selection) : '';
        for (const [node, { row, name, check }] of entries) {
            const n = shown(node);
            check.checked = n === node.members.length;
            check.indeterminate = n > 0 && !check.checked;
            row.classList.toggle('is-hidden', !n);
            row.classList.toggle('is-selected', selection === node);
            name.setAttribute('aria-pressed', String(selection === node));
        }
    }

    function rowFor(node, searching) {
        const row = document.createElement('div');
        row.className = 'model-part-row';
        row.style.setProperty('--depth', Math.min(node.depth, 8));
        if (node.children.size) {
            const expand = document.createElement('button');
            expand.type = 'button';
            expand.className = 'model-part-expand';
            expand.setAttribute('aria-label', 'Expand or collapse ' + node.name);
            expand.setAttribute('aria-expanded', String(searching || node.expanded));
            expand.disabled = searching;
            expand.onclick = () => {
                node.expanded = !node.expanded;
                rebuild();
                entries.get(node).row.firstElementChild.focus({ preventScroll: true });
            };
            row.append(expand);
        }
        const name = document.createElement('button');
        name.type = 'button';
        name.className = 'model-part-label text-truncate';
        name.textContent = node.name;
        name.title = fullName(node);
        name.onclick = () => select(node === selection ? null : node);
        const check = document.createElement('input');
        check.type = 'checkbox';
        check.className = 'form-check-input mt-0';
        check.title = 'Show or hide ' + node.name;
        check.setAttribute('aria-label', check.title);
        check.onchange = () => changeVisibility(node, check.checked);
        row.append(name, check);
        entries.set(node, { row, name, check });
        return row;
    }

    function rebuild() {
        entries.clear();
        const query = filter.value.trim().toLowerCase();
        const fragment = document.createDocumentFragment();
        const matches = new Set();
        if (query) {
            for (const { node } of root.members) {
                if (!fullName(node).toLowerCase().includes(query)) continue;
                for (let parent = node; parent !== root; parent = parent.parent) matches.add(parent);
            }
        }
        function append(node) {
            if (query && !matches.has(node)) return;
            fragment.append(rowFor(node, !!query));
            if (node.expanded || query) node.children.forEach(append);
        }
        root.children.forEach(append);
        if (!entries.size) fragment.append('No matching objects');
        rows.replaceChildren(fragment);
        refresh();
    }

    function reveal() {
        if (list.hidden || !selection) return;
        if (!entries.has(selection)) {
            filter.value = '';
            for (let node = selection.parent; node !== root; node = node.parent) node.expanded = true;
            rebuild();
        }
        const { row } = entries.get(selection);
        if (row.offsetTop < rows.scrollTop || row.offsetTop + row.offsetHeight > rows.scrollTop + rows.clientHeight)
            rows.scrollTop = row.offsetTop - (rows.clientHeight - row.offsetHeight) / 2;
    }

    function select(node) {
        selection = node;
        if (node && !shown(node)) changeVisibility(node, true);
        else update(false);
        reveal();
    }

    function changeVisibility(node, show, only = false) {
        tree.setVisibility(node, show, only);
        if (selection && !shown(selection)) selection = null;
        update(true);
    }

    function update(visibilityChanged) {
        if (visibilityChanged) parts.setVisibility(mask());
        parts.setSelection(selection ? mask(selection) : null);
        refresh();
        render(visibilityChanged);
    }

    function expand(open) {
        list.hidden = !open;
        toggle.setAttribute('aria-expanded', String(open));
        if (open && !entries.size) rebuild();
        reveal();
    }

    panel.hidden = false;
    filter.hidden = total <= 12;
    filter.addEventListener('input', rebuild);
    toggle.onclick = () => expand(list.hidden);
    hide.onclick = () => changeVisibility(selection, false);
    isolate.onclick = () => changeVisibility(selection, true, true);
    restore.onclick = () => changeVisibility(root, true);
    clear.onclick = () => select(null);
    viewer.addEventListener('keydown', event => {
        if (event.key === 'Escape' && event.target !== filter) select(null);
    });
    canvas.tabIndex = 0;
    onPick(canvas, (x, y) => {
        canvas.focus({ preventScroll: true });
        const hit = pick(x, y, ownerOf);
        select(hit ? ownerOf(hit.face.a) : null);
    });
    refresh();
    expand(total > 1 && canvas.parentElement.clientWidth >= 900);
}
