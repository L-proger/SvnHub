for (const toggle of document.querySelectorAll('[data-revision-side]')) {
    const form = toggle.form;
    const side = toggle.dataset.revisionSide;
    const path = form.elements[side + 'Path'];
    const revision = form.elements[side + 'Rev'];
    const menu = document.getElementById(toggle.getAttribute('aria-controls'));
    const list = menu.querySelector('.compare-revision-list');
    let pending;

    function status(message) {
        const note = document.createElement('div');
        note.className = 'px-3 py-1 small text-body-secondary';
        note.setAttribute('role', 'status');
        note.textContent = message;
        list.replaceChildren(note);
    }

    toggle.hidden = false;
    revision.addEventListener('click', event => {
        event.stopPropagation();
        if (!toggle.classList.contains('show')) toggle.click();
        revision.focus();
    });
    revision.addEventListener('keydown', event => {
        if (event.key === 'Escape') bootstrap.Dropdown.getInstance(toggle)?.hide();
        if (event.altKey && event.key === 'ArrowDown') {
            event.preventDefault();
            if (!toggle.classList.contains('show')) toggle.click();
            menu.querySelector('button').focus();
        }
    });
    toggle.addEventListener('show.bs.dropdown', async () => {
        const request = new AbortController();
        pending = request;
        const url = new URL(form.dataset.revisionsUrl, window.location.href);
        url.searchParams.set('path', path.value);
        url.searchParams.set('revision', revision.validity.valid ? revision.value : revision.max);
        status('Loading…');
        try {
            const response = await fetch(url, { signal: request.signal });
            if (!response.ok) throw new Error();
            const changes = await response.json();
            if (request.signal.aborted) return;
            if (!changes.length) {
                status('No changes found.');
                return;
            }
            const items = document.createDocumentFragment();
            for (const change of changes) {
                const item = document.createElement('button');
                item.type = 'button';
                item.className = 'dropdown-item';
                item.dataset.revision = change.revision;
                item.dataset.path = change.path;
                item.textContent = 'r' + change.revision;
                const description = document.createElement('small');
                description.className = 'd-block text-truncate text-body-secondary';
                description.textContent = change.label;
                item.title = change.path + ' · ' + change.label;
                item.append(description);
                items.append(item);
            }
            list.replaceChildren(items);
        } catch {
            if (!request.signal.aborted) status('Could not load history.');
        } finally {
            if (!request.signal.aborted) bootstrap.Dropdown.getInstance(toggle)?.update();
        }
    });
    toggle.addEventListener('hide.bs.dropdown', () => pending?.abort());
    menu.addEventListener('click', event => {
        const item = event.target.closest('[data-revision]');
        if (!item) return;
        revision.value = item.dataset.revision;
        if (item.dataset.path) path.value = item.dataset.path;
        toggle.focus();
    });
}
