export async function importStepModels(models, bodies, onModel, onProgress) {
    const placements = models.map(() => []);
    for (const body of bodies) placements[body.model]?.push(body);
    const jobs = placements.map((group, index) => ({ group, index })).filter(job => job.group.length);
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
            for (const { group, index } of queue) {
                const result = await new Promise((resolve, reject) => {
                    worker.onmessage = event => resolve(event.data);
                    worker.onerror = event => reject(new Error(event.message || 'STEP worker failed'));
                    worker.onmessageerror = () => reject(new Error('Invalid STEP worker response'));
                    worker.postMessage(models[index]);
                    models[index] = null;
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
