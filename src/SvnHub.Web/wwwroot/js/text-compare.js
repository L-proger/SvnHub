(() => {
    const output = document.getElementById('compare-output');
    const layout = document.getElementById('compare-layout');
    const patch = output.querySelector('code').textContent;
    const files = Diff2Html.parse(patch);
    const dark = () => document.documentElement.dataset.bsTheme === 'dark';
    function draw(format) {
        output.innerHTML = Diff2Html.html(files, {
            drawFileList: false,
            outputFormat: format,
            matching: 'words',
            diffStyle: 'word',
            colorScheme: dark() ? 'dark' : 'light'
        });
        for (const button of layout.querySelectorAll('button')) {
            const selected = button.dataset.format === format;
            button.classList.toggle('active', selected);
            button.setAttribute('aria-pressed', String(selected));
        }
    }
    if (!files.length) return;
    draw(matchMedia('(max-width: 767px)').matches ? 'line-by-line' : 'side-by-side');
    layout.hidden = false;
    layout.addEventListener('click', event => {
        const button = event.target.closest('[data-format]');
        if (button) draw(button.dataset.format);
    });
    new MutationObserver(() => {
        const wrapper = output.querySelector('.d2h-wrapper');
        wrapper.classList.toggle('d2h-dark-color-scheme', dark());
        wrapper.classList.toggle('d2h-light-color-scheme', !dark());
    }).observe(document.documentElement, { attributes: true, attributeFilter: ['data-bs-theme'] });
})();
