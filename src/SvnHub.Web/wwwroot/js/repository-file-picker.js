(() => {
    const picker = document.getElementById('goToFile');
    if (!picker) return;

    const input = picker.querySelector('input');
    const popup = picker.querySelector('.repo-file-picker-popup');
    const list = picker.querySelector('[role="listbox"]');
    const status = picker.querySelector('[role="status"]');
    const limit = 50;
    let paths;
    let loading = false;
    let activeIndex = -1;

    // Score consecutive matches higher. Collect original string offsets only for visible results.
    function fuzzyMatch(path, query, start, ranges) {
        let next = 0;
        let run = 0;
        let score = 0;
        for (const char of path.slice(start)) {
            const end = start + char.length;
            if (char.toLowerCase() === query[next]) {
                if (ranges) {
                    if (run === 0) ranges.push({ start, end });
                    else ranges[ranges.length - 1].end = end;
                }
                run++;
                score += 2 * run - 1;
                if (++next === query.length) return score;
            } else {
                run = 0;
            }
            start = end;
        }
        return 0;
    }

    function highlightedPart(path, from, to, ranges) {
        const part = document.createDocumentFragment();
        let offset = from;
        for (const range of ranges) {
            const start = Math.max(from, range.start);
            const end = Math.min(to, range.end);
            if (start >= end) continue;
            const mark = document.createElement('mark');
            mark.textContent = path.slice(start, end);
            part.append(path.slice(offset, start), mark);
            offset = end;
        }
        part.append(path.slice(offset, to));
        return part;
    }

    function option({ path, fuzzyStart }, query, literal, index) {
        const link = document.createElement('a');
        link.id = 'goToFileOption' + index;
        link.setAttribute('role', 'option');
        link.setAttribute('aria-selected', 'false');
        link.tabIndex = -1;
        link.title = path;
        link.setAttribute('aria-label', path);
        const encoded = path.split('/').map(encodeURIComponent).join('/');
        link.href = picker.dataset.fileRoot + '/' + encoded + '?rev=' + picker.dataset.revision;

        const ranges = [];
        if (fuzzyStart !== undefined) {
            fuzzyMatch(path, query, fuzzyStart, ranges);
        } else if (literal) {
            for (const hit of path.matchAll(literal)) {
                ranges.push({ start: hit.index, end: hit.index + hit[0].length });
            }
        }
        const nameStart = path.lastIndexOf('/') + 1;
        const label = document.createElement('span');
        label.className = 'repo-file-picker-label';
        const name = document.createElement('bdi');
        name.className = 'repo-file-picker-name';
        name.append(highlightedPart(path, nameStart, path.length, ranges));
        label.append(name);
        if (nameStart > 0) {
            const folder = document.createElement('span');
            folder.className = 'repo-file-picker-folder';
            const folderText = document.createElement('bdi');
            folderText.append(highlightedPart(path, 0, nameStart, ranges));
            folder.append(folderText);
            label.append(folder);
        }
        link.append(label);
        return link;
    }

    function render() {
        const text = input.value.trim();
        const query = Array.from(text, char => char.toLowerCase());
        const literal = text ? new RegExp(text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), 'giu') : null;
        let visible;
        let count = paths.length;
        if (literal) {
            const matches = [];
            for (const path of paths) {
                const nameStart = path.lastIndexOf('/') + 1;
                if (path.search(literal) >= 0) {
                    const priority = path.slice(nameStart).search(literal) >= 0 ? 3 : 2;
                    matches.push({ path, priority, score: 0 });
                    continue;
                }
                const nameScore = fuzzyMatch(path, query, nameStart);
                if (nameScore) {
                    matches.push({ path, priority: 1, score: nameScore, fuzzyStart: nameStart });
                } else if (nameStart > 0) {
                    const score = fuzzyMatch(path, query, 0);
                    if (score) matches.push({ path, priority: 0, score, fuzzyStart: 0 });
                }
            }
            matches.sort((a, b) => b.priority - a.priority || b.score - a.score);
            visible = matches.slice(0, limit);
            count = matches.length;
        } else {
            visible = paths.slice(0, limit).map(path => ({ path }));
        }
        activeIndex = -1;
        input.removeAttribute('aria-activedescendant');
        list.replaceChildren(...visible.map((result, index) => option(result, query, literal, index)));
        popup.scrollTop = 0;
        status.classList.toggle('visually-hidden', count > 0);
        status.textContent = count ? `Showing ${visible.length} of ${count} files` : 'No files found.';
    }

    async function open() {
        popup.hidden = false;
        input.setAttribute('aria-expanded', 'true');
        if (paths) {
            render();
            return;
        }
        if (loading) return;
        loading = true;
        status.textContent = 'Loading files…';
        try {
            const response = await fetch(picker.dataset.pathsUrl);
            if (!response.ok) throw new Error();
            paths = await response.json();
            if (!popup.hidden) render();
        } catch {
            status.textContent = 'Could not load files. Focus the field again to retry.';
        } finally {
            loading = false;
        }
    }

    function close() {
        popup.hidden = true;
        input.setAttribute('aria-expanded', 'false');
        input.removeAttribute('aria-activedescendant');
    }

    input.addEventListener('focus', open);
    input.addEventListener('click', () => { if (popup.hidden) open(); });
    input.addEventListener('input', () => {
        if (popup.hidden) open();
        else if (paths) render();
    });
    picker.addEventListener('focusout', event => {
        if (!picker.contains(event.relatedTarget)) close();
    });
    document.addEventListener('pointerdown', event => {
        if (!picker.contains(event.target)) close();
    });
    input.addEventListener('keydown', event => {
        if (event.isComposing) return;
        if (event.key === 'Tab') {
            close();
        } else if (event.key === 'Escape' && !popup.hidden) {
            event.preventDefault();
            close();
        } else if (event.key === 'Enter' && !popup.hidden) {
            event.preventDefault();
            list.children[Math.max(activeIndex, 0)]?.click();
        } else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault();
            if (popup.hidden) open();
            if (!list.children.length) return;
            list.children[activeIndex]?.setAttribute('aria-selected', 'false');
            const step = event.key === 'ArrowDown' ? 1 : -1;
            activeIndex = Math.max(0, Math.min(list.children.length - 1, activeIndex + step));
            const selected = list.children[activeIndex];
            selected.setAttribute('aria-selected', 'true');
            input.setAttribute('aria-activedescendant', selected.id);
            selected.scrollIntoView({ block: 'nearest' });
        }
    });
})();
