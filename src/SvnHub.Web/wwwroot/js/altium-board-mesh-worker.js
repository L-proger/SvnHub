importScripts('../lib/pathkit/pathkit.js', '../lib/clipper2/clipper2z.js');
const engine = PathKitInit({ locateFile: (name) => new URL('../lib/pathkit/' + name, self.location).href });
const clipper = Clipper2ZFactory({ locateFile: (name) => new URL('../lib/clipper2/' + name, self.location).href });
const triangulation = import('./altium-board-triangulation.js');

self.onmessage = async (event) => {
    try {
        const [paths, polygons, { triangulateBoardSide }] = await Promise.all([engine, clipper, triangulation]);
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
