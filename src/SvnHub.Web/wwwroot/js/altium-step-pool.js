export async function importStepModels(boardUrl, revision, bodies, onModel, onProgress) {
    const placements = new Map();
    for (const body of bodies) {
        if (body.model < 0) continue;
        if (!placements.has(body.model)) placements.set(body.model, []);
        placements.get(body.model).push(body);
    }
    if (!placements.size) return;
    const url = new URL(boardUrl, location.href);
    url.searchParams.set('mode', 'step');
    url.searchParams.set('rev', revision);
    const indices = [...placements.keys()].join(',');
    // For unusually large libraries request the complete bundle within normal URL limits.
    if (indices.length < 1500) url.searchParams.set('indices', indices);
    const response = await fetch(url, { credentials: 'same-origin' });
    if (!response.ok) throw new Error('HTTP ' + response.status);
    const jobs = [];
    if (response.status !== 204) {
        for (const [indicesField, file] of await response.formData()) {
            const group = [];
            for (const value of indicesField.split(',')) {
                const index = Number(value);
                for (const body of placements.get(index) || []) group.push(body);
                placements.delete(index);
            }
            if (group.length) jobs.push({ group, file });
        }
    }
    for (const group of placements.values()) onModel(group, { error: 'Missing STEP data' });
    if (!jobs.length) return;

    // Each worker owns an OCCT/WASM heap. Leave CPU capacity for orbiting and drawing.
    const memoryLimit = navigator.deviceMemory <= 2 ? 1 : navigator.deviceMemory <= 4 ? 2 : 4;
    const workerCount = Math.min(jobs.length, memoryLimit, Math.max(1, (navigator.hardwareConcurrency || 2) - 1));
    const queue = jobs.values();
    const workers = new Set();
    let completed = 0;
    async function consume() {
        const worker = new Worker(new URL('./altium-step-worker.js', import.meta.url));
        workers.add(worker);
        try {
            for (const { group, file } of queue) {
                const result = await new Promise((resolve, reject) => {
                    worker.onmessage = event => resolve(event.data);
                    worker.onerror = event => reject(new Error(event.message || 'STEP worker failed'));
                    worker.onmessageerror = () => reject(new Error('Invalid STEP worker response'));
                    worker.postMessage(file);
                });
                onModel(group, result);
                onProgress(++completed, jobs.length);
            }
        } finally {
            worker.terminate();
            workers.delete(worker);
        }
    }

    onProgress(0, jobs.length);
    try {
        await Promise.all(Array.from({ length: workerCount }, consume));
    } finally {
        for (const worker of workers) worker.terminate();
    }
}
