document.querySelectorAll('[data-altium-preview]').forEach(root => {

    const frame = root.querySelector('.altium-preview-frame');
    const buttons = Array.from(root.querySelectorAll('[data-altium-side]'));
    const resetButton = root.querySelector('[data-altium-reset]');
    if (!frame) return;

    const documents = document.getElementById('project-documents');
    if (documents) {
        const revealSelection = () => {
            const selected = documents.querySelector('[aria-current="page"]');
            if (selected && documents.clientHeight && selected.offsetTop + selected.offsetHeight > documents.clientHeight) {
                documents.scrollTop = selected.offsetTop - (documents.clientHeight - selected.offsetHeight) / 2;
            }
        };
        revealSelection();
        documents.addEventListener('shown.bs.collapse', revealSelection);
    }

    const expandButton = root.querySelector('[data-altium-expand]');
    if (expandButton && document.fullscreenEnabled) {
        expandButton.hidden = false;
        expandButton.addEventListener('click', async () => {
            try {
                if (document.fullscreenElement === root) await document.exitFullscreen();
                else await root.requestFullscreen();
            } catch {
                // The browser may revoke fullscreen access or cancel a pending transition.
                expandButton.focus();
            }
        });
        document.addEventListener('fullscreenchange', () => {
            expandButton.textContent = document.fullscreenElement === root ? 'Exit full screen' : 'Expand view';
        });
    }

    let svg = null;
    let svgSide;
    let mode = '2d';
    let side = 'top';
    let ruler;
    let viewport;
    let layers;
    let baseViewBox = null;
    let panStart = null;

    function clamp(value, min, max) {
        return Math.min(max, Math.max(min, value));
    }

    function parseViewBox(value) {
        const parts = (value || '')
            .trim()
            .split(/[\s,]+/)
            .map(Number)
            .filter((item) => Number.isFinite(item));

        return parts.length === 4 && parts[2] > 0 && parts[3] > 0 ? parts : null;
    }

    function getSvgViewBox(nextSvg) {
        const explicit = parseViewBox(nextSvg.getAttribute('viewBox'));
        if (explicit) return explicit;

        const width = Number.parseFloat(nextSvg.getAttribute('width'));
        const height = Number.parseFloat(nextSvg.getAttribute('height'));
        if (Number.isFinite(width) && Number.isFinite(height) && width > 0 && height > 0) {
            return [0, 0, width, height];
        }

        return [0, 0, 1600, 1200];
    }

    function setViewBox(x, y, width, height) {
        svg.setAttribute('viewBox', [x, y, width, height].join(' '));
        ruler?.draw();
        layers?.updateLabels();
    }

    function resetView() {
        if (svg && baseViewBox) setViewBox(...baseViewBox);
    }

    function svgPointAt(clientX, clientY) {
        const matrix = svg?.getScreenCTM();
        if (!matrix) return null;
        const point = new DOMPoint(clientX, clientY).matrixTransform(matrix.inverse());
        return Number.isFinite(point.x) && Number.isFinite(point.y) ? point : null;
    }

    function zoomAt(clientX, clientY, delta) {
        const anchor = svgPointAt(clientX, clientY);
        if (!anchor) return;
        const { x, y, width } = svg.viewBox.baseVal;
        const oldZoom = baseViewBox[2] / width;
        const nextZoom = clamp(oldZoom * Math.exp(delta), 0.5, 32);
        if (nextZoom === oldZoom) return;
        const ratio = oldZoom / nextZoom;
        setViewBox(anchor.x + (x - anchor.x) * ratio, anchor.y + (y - anchor.y) * ratio,
            baseViewBox[2] / nextZoom, baseViewBox[3] / nextZoom);
    }

    function stopPan(event) {
        if (!panStart || panStart.pointerId !== event.pointerId) return;
        panStart = null;
        frame.classList.remove('is-panning');
    }

    function attachSvgInteractions() {
        const previewDocument = frame.contentDocument;
        const next = previewDocument?.querySelector('svg') || null;
        if (next === svg) return;
        svg = next;
        panStart = null;
        frame.classList.remove('is-panning');
        if (!previewDocument || !svg) return;

        // The sheet view describes the paper inside the exported canvas. Board SVGs
        // already use the physical board bounds as their viewport.
        const [x, y, width, height] = parseViewBox(svg.querySelector('view#sheet')?.getAttribute('viewBox'))
            ?? getSvgViewBox(svg);
        const fitFraction = 0.96;
        const fitWidth = width / fitFraction;
        const fitHeight = height / fitFraction;
        baseViewBox = [x + (width - fitWidth) / 2, y + (height - fitHeight) / 2, fitWidth, fitHeight];
        previewDocument.documentElement.style.width = '100%';
        previewDocument.documentElement.style.height = '100%';

        if (previewDocument.body) {
            previewDocument.body.style.width = '100%';
            previewDocument.body.style.height = '100%';
            previewDocument.body.style.margin = '0';
            previewDocument.body.style.overflow = 'hidden';
        }

        svg.setAttribute('width', '100%');
        svg.setAttribute('height', '100%');
        svg.setAttribute('preserveAspectRatio', 'xMidYMid meet');
        svg.style.display = 'block';
        svg.style.pointerEvents = 'all';
        viewport = { width, height };
        svgSide = new URL(previewDocument.URL).searchParams.get('side') === 'bottom' ? 'bottom' : 'top';
        orientRoutingSvg();
        ruler?.attachSvg(svg);
        layers?.showSvg(svg, svgSide, viewport);
        resetView();

        previewDocument.addEventListener('wheel', (event) => {
            event.preventDefault();
            zoomAt(event.clientX, event.clientY, -event.deltaY * 0.0015);
        }, { passive: false });

        previewDocument.addEventListener('pointerdown', (event) => {
            if (event.button !== 0) return;
            const anchor = svgPointAt(event.clientX, event.clientY);
            if (!anchor) return;
            event.preventDefault();
            panStart = { pointerId: event.pointerId, anchor };
            frame.classList.add('is-panning');
        });

        previewDocument.addEventListener('pointermove', (event) => {
            if (!panStart || panStart.pointerId !== event.pointerId) return;
            const point = svgPointAt(event.clientX, event.clientY);
            if (!point) return;
            const { x, y, width, height } = svg.viewBox.baseVal;
            setViewBox(x + panStart.anchor.x - point.x, y + panStart.anchor.y - point.y, width, height);
        });

        previewDocument.addEventListener('pointerup', stopPan);
        previewDocument.addEventListener('pointercancel', stopPan);
    }

    frame.addEventListener('load', attachSvgInteractions);
    attachSvgInteractions();
    root.addEventListener('altium-locate', event => {
        if (!svg || !baseViewBox) return;
        const [, , w, h] = baseViewBox;
        const box = event.detail;
        const zoom = clamp(Math.min(w / (box.width + 20), h / (box.height + 20)) * 0.8, 1, 16);
        setViewBox(box.x + (box.width - w / zoom) / 2, box.y + (box.height - h / zoom) / 2, w / zoom, h / zoom);
    });
    const stage = root.querySelector('[data-altium-stage]');
    const status = root.querySelector('[data-altium-status]');
    const modes = Array.from(root.querySelectorAll('[data-altium-mode]'));
    const moduleUrl = new URL('altium-board-3d.js', document.currentScript.src);
    const layersButton = root.querySelector('[data-pcb-layers]');
    let loadingLayers;
    function getLayers() {
        const message = root.querySelector('[data-pcb-layer-status]');
        if (layers) return Promise.resolve(layers);
        if (loadingLayers) return loadingLayers;
        message.textContent = 'Loading layers…';
        loadingLayers = import(new URL('altium-board-layers.js', moduleUrl)).then(async ({ boardLayers }) => {
            layers = await boardLayers(root, stage.dataset.altiumUrl, state => boardControls?.setLayers(state));
            layers.showSvg(svg, svgSide, viewport);
            return layers;
        }).catch(error => {
            message.textContent = 'Could not load layers. ' + error.message;
            throw error;
        }).finally(() => { loadingLayers = null; });
        return loadingLayers;
    }
    layersButton?.addEventListener('shown.bs.dropdown', () => getLayers().catch(() => {}));
    let view = null;
    let loading = null;
    const componentsToggle = root.querySelector('[data-altium-components]');
    const geometryToggle = root.querySelector('[data-altium-geometry]');
    let boardControls = null;
    const rulerButton = root.querySelector('[data-board-ruler]');
    rulerButton?.addEventListener('click', async () => {
        if (!ruler) {
            rulerButton.disabled = true;
            try {
                const { boardRuler } = await import(new URL('altium-board-ruler.js', moduleUrl));
                ruler = boardRuler(root, frame, stage, () => boardControls, () => viewport, () => layers?.state().hidden);
                if (svg) ruler.attachSvg(svg);
            } finally {
                rulerButton.disabled = false;
            }
        }
        ruler.toggle();
    });
    let geometryPending = false;
    geometryToggle?.addEventListener('change', async () => {
        geometryToggle.disabled = true;
        geometryPending = true;
        setStatus('');
        try {
            await boardControls.setGeometryVisible(geometryToggle.checked);
            geometryPending = false;
            setStatus(view?.notice);
        } catch (error) {
            geometryPending = false;
            geometryToggle.checked = false;
            setStatus('Could not build the mesh surface. ' + error.message);
        } finally {
            geometryToggle.disabled = false;
        }
    });
    if (componentsToggle) {
        componentsToggle.addEventListener('change', () => boardControls?.setComponentsVisible(componentsToggle.checked));
        document.addEventListener('keydown', event => {
            if (mode !== '3d' || event.code !== 'KeyZ' || !event.shiftKey || event.ctrlKey || event.altKey || event.metaKey
                || event.repeat || event.isComposing || event.defaultPrevented) return;
            const target = event.target;
            if (target !== document.body && !root.contains(target)) return;
            if (target !== componentsToggle && (target.isContentEditable || target.closest('input, textarea, select, [role="textbox"]'))) return;
            event.preventDefault();
            componentsToggle.click();
        });
    }

    function select(items, active) {
        for (const item of items) {
            item.classList.toggle('active', item === active);
            item.setAttribute('aria-pressed', String(item === active));
        }
    }

    function orientRoutingSvg() {
        if (!svg) return;
        // Mirror the entire SVG viewport so artwork, picking and ruler projection
        // share the same screen transform even when zoomed away from the centre.
        svg.style.transform = mode === 'routing' && side !== svgSide ? 'scaleX(-1)' : '';
    }

    function showSvg() {
        frame.dataset.boardSide = side;
        orientRoutingSvg();
        if (mode === 'routing' && frame.getAttribute('src')) {
            layers?.updateLabels();
            ruler?.draw();
            return;
        }
        const url = buttons.find(button => button.dataset.altiumSide === side)?.dataset.altiumUrl;
        if (url && frame.getAttribute('src') !== url) frame.src = url;
    }

    function setStatus(message) {
        if (mode !== '3d') return;
        if (geometryPending) message = 'Building board geometry…';
        status.textContent = message;
        status.hidden = !message;
    }

    async function showMode(button, layerId) {
        if (mode !== button.dataset.altiumMode) ruler?.clear();
        mode = button.dataset.altiumMode;
        select(modes, button);
        stage.hidden = mode !== '3d';
        componentsToggle.parentElement.hidden = stage.hidden;
        geometryToggle.parentElement.hidden = stage.hidden;
        frame.hidden = mode === '3d';
        stage.dispatchEvent(new Event('board-mode-change'));
        if (mode !== 'routing') layers?.setRouting(false);
        if (mode !== '3d') {
            status.hidden = true;
            showSvg();
            if (mode === 'routing') {
                try {
                    const controls = await getLayers();
                    if (mode === 'routing') controls.setRouting(true, layerId);
                } catch (error) {
                    if (mode === 'routing') {
                        status.textContent = 'Could not load routing layers. ' + error.message;
                        status.hidden = false;
                    }
                }
            }
            return;
        }
        if (stage.dataset.side !== side) boardControls?.reset(side);
        stage.dataset.side = side;
        if (view) return setStatus(view.notice);
        if (loading) return setStatus(status.textContent);
        setStatus('Loading 3D board…');
        stage.setAttribute('aria-busy', 'true');
        try {
            loading = import(moduleUrl.href).then(module => module.createBoardView(
                stage, stage.dataset.altiumUrl, setStatus, controls => {
                    boardControls = controls;
                    geometryToggle.disabled = false;
                    controls.setComponentsVisible(componentsToggle.checked);
                    if (layers) controls.setLayers(layers.state());
                }, () => ruler?.draw()));
            view = await loading;
            setStatus(view.notice);
        } catch (error) {
            boardControls = null;
            geometryToggle.disabled = true;
            setStatus('Could not open the 3D board. ' + error.message);
        } finally {
            loading = null;
            stage.setAttribute('aria-busy', 'false');
        }
    }

    for (const button of modes) button.addEventListener('click', () => showMode(button));
    function restoreBoardView() {
        const fragment = new URLSearchParams(location.hash.slice(1));
        const hasSelection = fragment.has('object');
        side = hasSelection && fragment.get('side') === 'bottom' ? 'bottom' : 'top';
        select(buttons, buttons.find(button => button.dataset.altiumSide === side));
        const initialMode = hasSelection && modes.find(button => button.dataset.altiumMode === fragment.get('mode'));
        void showMode(initialMode || modes[0], Number(fragment.get('layer')));
    }
    if (modes.length) {
        restoreBoardView();
        window.addEventListener('hashchange', restoreBoardView);
    }

    resetButton?.addEventListener('click', () => {
        if (mode === '3d') boardControls?.reset(side);
        else resetView();
    });

    buttons.forEach((button) => {
        button.addEventListener('click', () => {
            side = button.dataset.altiumSide;
            select(buttons, button);
            if (mode !== '3d') showSvg();
            else {
                stage.dataset.side = side;
                boardControls?.reset(side);
            }
        });
    });
});
