(() => {
    const dialog = document.getElementById('compare-browser');
    const revision = document.getElementById('browse-revision');
    const location = document.getElementById('browse-location');
    const up = document.getElementById('browse-up');
    const folder = document.getElementById('browse-folder');
    const entries = document.getElementById('browse-entries');
    const status = document.getElementById('browse-status');
    const chooseFolder = document.getElementById('browse-choose-folder');
    let pathInput, revisionInput, parent, pending;

    function choose(path) {
        pathInput.value = path;
        revisionInput.value = revision.value;
        dialog.close();
    }

    function showLocations(choices) {
        location.replaceChildren(new Option('Choose location…', ''));
        let group;
        for (const choice of choices) {
            if (group?.label !== choice.group) {
                group = document.createElement('optgroup');
                group.label = choice.group;
                location.append(group);
            }
            group.append(new Option(choice.name, choice.path));
        }
        location.parentElement.hidden = choices.length === 0;
    }

    async function browse(directory = null) {
        pending?.abort();
        const request = new AbortController();
        pending = request;
        const url = new URL(dialog.dataset.url, window.location.href);
        url.searchParams.set('revision', revision.value);
        url.searchParams.set('sourcePath', pathInput.value);
        if (chooseFolder) {
            url.searchParams.set('foldersOnly', 'true');
            chooseFolder.disabled = true;
        }
        if (directory === null) {
            url.searchParams.set('locations', 'true');
            showLocations([]);
        } else {
            url.searchParams.set('folder', directory);
        }
        parent = null;
        up.disabled = true;
        folder.textContent = directory ?? '';
        entries.replaceChildren();
        status.textContent = 'Loading…';
        try {
            const response = await fetch(url, { signal: request.signal });
            if (!response.ok) throw new Error();
            const data = await response.json();
            if (request.signal.aborted) return;
            parent = data.parent;
            up.disabled = parent === null;
            folder.textContent = data.folder;
            if (chooseFolder) chooseFolder.disabled = false;
            if (data.locations) showLocations(data.locations);
            const list = document.createDocumentFragment();
            for (const entry of data.entries) {
                const button = document.createElement('button');
                button.type = 'button';
                button.className = 'list-group-item list-group-item-action text-break py-1';
                button.textContent = entry.isDirectory ? entry.name + '/' : entry.name;
                button.addEventListener('click', () => entry.isDirectory ? browse(entry.path) : choose(entry.path));
                list.append(button);
            }
            entries.replaceChildren(list);
            entries.scrollTop = 0;
            status.textContent = data.entries.length ? '' : (chooseFolder ? 'No subfolders.' : 'No visible files or folders.');
        } catch {
            if (!request.signal.aborted) status.textContent = 'This folder could not be opened at the selected revision.';
        }
    }

    for (const button of document.querySelectorAll('[data-browse-side]')) {
        button.hidden = false;
        button.addEventListener('click', () => {
            const side = button.dataset.browseSide;
            pathInput = button.form.elements[side + 'Path'];
            revisionInput = button.form.elements[side + 'Rev'];
            document.getElementById('compare-browser-title').textContent = 'Choose ' + dialog.dataset.kind + (side === 'before' ? ' · Before' : ' · After');
            const head = dialog.dataset.head;
            revision.replaceChildren(new Option('Latest · r' + head, head));
            if (revisionInput.validity.valid && revisionInput.value !== head)
                revision.add(new Option('Selected · r' + revisionInput.value, revisionInput.value, false, true));
            dialog.showModal();
            browse();
        });
    }
    revision.addEventListener('change', () => browse());
    location.addEventListener('change', () => { if (location.value) choose(location.value); });
    up.addEventListener('click', () => { if (parent !== null) browse(parent); });
    chooseFolder?.addEventListener('click', () => choose(folder.textContent));
    dialog.addEventListener('close', () => pending?.abort());
})();
