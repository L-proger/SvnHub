(() => {
    const form = document.getElementById('history-compare');
    for (const sides of document.querySelectorAll('[data-history-sides]')) sides.hidden = false;
    form.hidden = false;
    form.addEventListener('submit', () => {
        for (const side of ['before', 'after']) {
            form.elements[side + 'Path'].value = document.querySelector('input[name="' + side + 'Rev"]:checked').dataset.path;
        }
    });
})();
