(() => {
    const refs = JSON.parse(document.getElementById('branchData').textContent);
    const picker = document.getElementById('branchPicker');
    if (picker) {
        const search = picker.querySelector('input[type=search]');
        const options = picker.querySelector('.ref-options');
        const render = () => {
            const query = search.value.trim().toLowerCase();
            const fragment = document.createDocumentFragment();
            for (const tag of [false, true]) {
                const matches = refs.filter(ref => ref.path.startsWith('/tags/') === tag &&
                    ref.path.split('/').pop().toLowerCase().includes(query));
                if (!matches.length) continue;
                const heading = document.createElement('div');
                heading.className = 'dropdown-header';
                heading.textContent = tag ? 'Tags' : 'Branches';
                fragment.append(heading);
                for (const ref of matches) {
                    const link = document.createElement('a');
                    const url = new URL(picker.dataset.url, location.href);
                    url.searchParams.set('target', ref.path);
                    link.href = url.href;
                    link.title = ref.path;
                    link.className = 'dropdown-item d-flex gap-2 align-items-center';
                    const name = document.createElement('span');
                    name.className = 'text-truncate';
                    name.textContent = ref.path.split('/').pop();
                    const icon = document.createElement('span');
                    icon.className = tag ? 'repo-ref-icon is-tag' : 'repo-ref-icon';
                    link.append(icon, name);
                    if (ref.path === picker.dataset.current) {
                        link.setAttribute('aria-current', 'true');
                        const check = document.createElement('span');
                        check.className = 'ms-auto';
                        check.textContent = '✓';
                        link.append(check);
                    }
                    fragment.append(link);
                }
            }
            if (!fragment.childElementCount) {
                const empty = document.createElement('div');
                empty.className = 'text-muted text-center small p-3';
                empty.textContent = 'No matching branches or tags';
                fragment.append(empty);
            }
            options.replaceChildren(fragment);
            options.scrollTop = 0;
        };
        picker.addEventListener('shown.bs.dropdown', () => {
            search.value = '';
            render();
            search.focus();
        });
        search.addEventListener('input', render);
        search.addEventListener('keydown', event => {
            if (event.key === 'Enter') options.querySelector('a')?.click();
            if (event.key === 'ArrowDown') {
                event.preventDefault();
                event.stopPropagation();
                options.querySelector('a')?.focus();
            }
        });
    }

    const modal = document.getElementById('branchModal');
    if (!modal) return;
    const form = modal.querySelector('form');
    const fields = form.elements;
    const name = fields.namedItem('name');
    const error = modal.querySelector('[role=alert]');
    const submit = form.querySelector('[type=submit]');
    let customMessage = false;
    let saving = false;
    let sourcesRequest;
    const initialSources = refs.filter(ref => ref.canCopy).map(ref => ref.path);

    function showSources(paths, preferred) {
        const options = document.createDocumentFragment();
        if (preferred && !paths.includes(preferred)) {
            options.append(new Option('Select a source at this revision', ''));
        }
        for (const path of paths) options.append(new Option(path, path));
        fields.source.replaceChildren(options);
        if (preferred && paths.includes(preferred)) fields.source.value = preferred;
        fields.source.disabled = false;
        submit.disabled = !paths.length;
        if (!paths.length) {
            error.textContent = 'No readable source folders at this revision.';
            error.hidden = false;
        }
        update();
    }

    async function refreshSources() {
        sourcesRequest?.abort();
        const revision = fields.mode.value === 'head' ? '' : fields.revision.value;
        const preferred = fields.source.value;
        error.hidden = true;
        if (revision === fields.source.dataset.revision) {
            showSources(initialSources, preferred);
            return;
        }
        if (!fields.revision.validity.valid) return;
        fields.source.disabled = true;
        submit.disabled = true;
        const url = new URL(fields.source.dataset.url, location.href);
        if (revision) url.searchParams.set('rev', revision);
        sourcesRequest = new AbortController();
        const { signal } = sourcesRequest;
        try {
            const response = await fetch(url, { signal, redirect: 'error' });
            if (!response.ok) throw new Error();
            const paths = await response.json();
            if (!signal.aborted) showSources(paths, preferred);
        } catch {
            if (signal.aborted) return;
            error.textContent = 'Could not load branches and tags. Check that this revision has the standard SVN layout.';
            error.hidden = false;
        }
    }

    function update() {
        const kind = fields.kind.value;
        fields.revision.disabled = fields.mode.value === 'head';
        const revision = fields.revision.disabled ? 'HEAD' : fields.revision.value;
        const parent = kind === 'tag' ? '/tags/' : '/branches/';
        modal.querySelector('[data-destination]').textContent = parent + (name.value || '…');
        if (!customMessage) {
            fields.message.value = 'Create ' + kind + ' ' + (name.value || '…') + ' from ' + fields.source.value + '@' + revision;
        }
    }

    document.querySelectorAll('[data-create]').forEach(button => {
        button.addEventListener('click', () => {
            form.reset();
            error.hidden = true;
            customMessage = false;
            const kind = button.dataset.create;
            const tag = kind === 'tag';
            fields.kind.value = kind;
            modal.querySelector('[data-tag-options]').hidden = !tag;
            fields.pinExternals.disabled = !tag;
            showSources(initialSources, button.dataset.source);
            modal.querySelector('.repo-ref-icon').classList.toggle('is-tag', tag);
            modal.querySelectorAll('[data-action-title]').forEach(el => el.textContent = 'Create ' + kind);
            modal.querySelector('[data-name-title]').textContent = tag ? 'Tag name' : 'Branch name';
            modal.querySelector('[data-switch-title]').textContent = 'Open the new ' + kind + ' after creation';
            name.placeholder = tag ? 'v1.0.0' : 'feature-usb';
            bootstrap.Modal.getOrCreateInstance(modal).show(button);
        });
    });
    modal.addEventListener('shown.bs.modal', () => name.focus());
    modal.addEventListener('hide.bs.modal', event => {
        if (saving) event.preventDefault();
        else sourcesRequest?.abort();
    });
    form.addEventListener('change', event => {
        if (event.target.name === 'mode' || event.target.name === 'revision') refreshSources();
    });
    form.addEventListener('input', event => {
        if (event.target === fields.message) customMessage = true;
        update();
    });
    form.addEventListener('submit', async event => {
        event.preventDefault();
        if (saving || submit.disabled) return;
        saving = true;
        submit.disabled = true;
        error.hidden = true;
        try {
            const response = await fetch(form.action, { method: 'POST', body: new FormData(form), redirect: 'error' });
            if (!response.ok) {
                error.textContent = [400, 403, 409].includes(response.status)
                    ? (await response.text()) || 'Unable to create the copy. Refresh and try again.'
                    : 'Could not confirm the commit. Check repository history before retrying.';
            } else {
                const result = await response.json();
                window.location.assign(result.url);
                return;
            }
        } catch {
            error.textContent = 'Could not confirm the commit. Check repository history before retrying.';
        }
        error.hidden = false;
        saving = false;
        submit.disabled = false;
    });
})();
