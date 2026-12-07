importScripts('../lib/pathkit/pathkit.js', '../lib/clipper2/clipper2z.js');
const engine = PathKitInit({ locateFile: (name) => new URL('../lib/pathkit/' + name, self.location).href });
const clipper = Clipper2ZFactory({ locateFile: (name) => new URL('../lib/clipper2/' + name, self.location).href });

self.onmessage = async (event) => {
    try {
        const [paths, polygons] = await Promise.all([engine, clipper]);
        if (event.data.ruler) {
            const { rulerContours } = await import('./altium-board-ruler-contours.js');
            const rings = rulerContours(paths, polygons, event.data.ruler);
            self.postMessage({ rings }, rings.map(ring => ring.buffer));
            return;
        }
        const { triangulateBoardSide } = await import('./altium-board-triangulation.js');
        const meshes = triangulateBoardSide(paths, polygons, event.data);
        const buffers = meshes.flatMap(m => [m.positions.buffer, m.normals.buffer, m.indices.buffer]);
        for (const mesh of meshes) {
            if (mesh.shoulder) buffers.push(mesh.shoulder.buffer);
        }
        self.postMessage({ meshes }, buffers);
    } catch (error) {
        self.postMessage({ error: error.message ?? String(error) });
    }
};
