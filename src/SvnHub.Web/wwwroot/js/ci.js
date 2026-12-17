const filter = document.getElementById('ci-filter');
if (filter) {
    const items = document.querySelectorAll('#ci-items [data-name]');
    filter.hidden = items.length === 0;
    filter.addEventListener('input', () => {
        const query = filter.value.trim().toLowerCase();
        let count = 0;
        for (const item of items) {
            const matches = item.dataset.name.toLowerCase().includes(query);
            item.classList.toggle('d-none', !matches);
            item.classList.toggle('d-flex', matches);
            if (matches) count++;
        }
        document.getElementById('ci-empty').hidden = count !== 0;
    });
}

const anonymous = document.getElementById('Anonymous');
if (anonymous) {
    const update = () => document.getElementById('CredentialsId').disabled = anonymous.checked;
    anonymous.addEventListener('change', update);
    update();
}
