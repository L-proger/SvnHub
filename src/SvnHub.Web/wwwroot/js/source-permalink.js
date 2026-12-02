function enableLineLinks(source) {
    const gutter = source.querySelector('.code-ln');
    const actions = document.querySelector('[data-line-actions]');
    const copy = actions.querySelector('button');
    const url = new URL(location.href);
    url.searchParams.set('rev', source.dataset.sourceRevision);
    url.hash = '';
    const base = url.href;
    const numbers = gutter.textContent.trim().split('\n');
    const fragment = document.createDocumentFragment();
    for (let line = 1; line <= numbers.length; line++) {
        const link = document.createElement('a');
        link.textContent = String(line);
        link.href = base + '#L' + line;
        link.tabIndex = line === 1 ? 0 : -1;
        link.setAttribute('aria-label', 'Line ' + line);
        fragment.append(link);
    }
    gutter.replaceChildren(fragment);
    gutter.removeAttribute('aria-hidden');
    gutter.title = 'Select a line. Shift-click to select a range.';
    let anchor = 1;
    let focusLine = 1;

    function show(first, last, focus) {
        actions.hidden = false;
        source.classList.add('has-line-selection');
        source.style.setProperty('--line-start', (first - 1) + 'lh');
        source.style.setProperty('--line-end', last + 'lh');
        const hash = '#L' + first + (first === last ? '' : '-L' + last);
        copy.dataset.copyText = base + hash;
        gutter.children[focusLine - 1].tabIndex = -1;
        focusLine = focus;
        gutter.children[focusLine - 1].tabIndex = 0;
        return hash;
    }

    function restore() {
        const match = /^#L([1-9]\d*)(?:-L([1-9]\d*))?$/.exec(location.hash);
        const first = Number(match?.[1]);
        const last = Number(match?.[2] ?? first);
        if (!match || first > last || last > numbers.length) {
            actions.hidden = true;
            source.classList.remove('has-line-selection');
            return;
        }
        anchor = first;
        show(first, last, first);
        gutter.children[first - 1].scrollIntoView({ block: 'center', inline: 'nearest' });
    }

    function select(line, extend) {
        if (!extend) anchor = line;
        const hash = show(Math.min(anchor, line), Math.max(anchor, line), line);
        history.replaceState(history.state, '', hash);
    }

    gutter.addEventListener('click', event => {
        if (event.target.tagName !== 'A' || event.ctrlKey || event.metaKey || event.altKey) return;
        event.preventDefault();
        select(Number(event.target.textContent), event.shiftKey);
    });
    gutter.addEventListener('keydown', event => {
        const next = { ArrowDown: focusLine + 1, ArrowUp: focusLine - 1, Home: 1, End: numbers.length }[event.key];
        if (!next && next !== 0) return;
        event.preventDefault();
        const line = Math.max(1, Math.min(numbers.length, next));
        select(line, event.shiftKey);
        gutter.children[line - 1].focus();
    });
    window.addEventListener('hashchange', restore);
    restore();
}

document.querySelectorAll('[data-source-revision]').forEach(enableLineLinks);
