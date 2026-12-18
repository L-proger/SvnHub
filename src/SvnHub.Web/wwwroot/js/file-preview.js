document.querySelectorAll('[data-html-preview]').forEach(frame => {
    // Resolve old line permalinks before loading or running the document.
    if (/^#L[1-9]\d*(?:-L[1-9]\d*)?$/.test(location.hash)) {
        location.replace(document.querySelector('[data-source-link]').href + location.hash);
        return;
    }
    frame.src = frame.dataset.htmlPreview;
    frame.hidden = false;
});

document.querySelectorAll('[data-expand-view]').forEach(button => {
    const root = button.closest('[data-expandable], .file-viewer');
    if (!root || !document.fullscreenEnabled) return;

    button.hidden = false;
    button.addEventListener('click', async () => {
        try {
            if (document.fullscreenElement === root) await document.exitFullscreen();
            else await root.requestFullscreen();
        } catch {
            // The browser may revoke fullscreen access or cancel a pending transition.
            button.focus();
        }
    });
    document.addEventListener('fullscreenchange', () => {
        button.textContent = document.fullscreenElement === root ? 'Exit full screen' : 'Expand view';
    });
});
