(() => {
    const form = document.getElementById('jenkins-links');
    const preview = document.getElementById('jenkins-preview');
    for (const current of [preview, form]) {
        current?.addEventListener('submit', () => {
            current.querySelector('.spinner-border').hidden = false;
            preview.querySelector('button').disabled = true;
            const link = form?.querySelector('button');
            if (link) link.disabled = true;
        });
    }
    if (!form) return;

    const search = document.getElementById('link-search');
    const filter = document.getElementById('link-filter');
    const all = document.getElementById('link-all');
    const rows = Array.from(form.querySelectorAll('tbody tr'), row => ({
        row,
        checkbox: row.querySelector('[name="selected"]'),
        text: row.textContent.toLowerCase()
    }));

    function update() {
        const query = search.value.trim().toLowerCase();
        let visible = 0, selectable = 0, checked = 0, hidden = 0;
        for (const { row, checkbox, text } of rows) {
            row.hidden = (filter.value && row.dataset.status !== filter.value) || !text.includes(query);
            if (row.hidden) {
                if (checkbox?.checked) hidden++;
                continue;
            }
            visible++;
            if (checkbox) selectable++;
            if (checkbox?.checked) checked++;
        }
        document.getElementById('link-empty').hidden = visible > 0;
        if (!all) return;
        all.disabled = !selectable;
        all.checked = selectable > 0 && checked === selectable;
        all.indeterminate = checked > 0 && checked < selectable;
        document.getElementById('link-count').textContent =
            `${checked + hidden} selected` + (hidden ? ` (${hidden} hidden)` : '');
        form.querySelector('button').disabled = checked + hidden === 0;
    }

    all?.addEventListener('change', () => {
        for (const { row, checkbox } of rows) {
            if (!row.hidden && checkbox) checkbox.checked = all.checked;
        }
    });
    search.addEventListener('input', update);
    search.addEventListener('keydown', event => {
        if (event.key === 'Enter') event.preventDefault();
    });
    form.addEventListener('change', update);
    update();
})();
