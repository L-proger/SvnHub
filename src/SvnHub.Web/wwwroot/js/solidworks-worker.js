import { decodeDisplayLists } from './solidworks/display-lists.js';
import { unpack } from './solidworks/graphics.js';

self.onmessage = async ({ data }) => {
    try {
        const bytes = await unpack(data.graphics, 128 * 1024 * 1024);
        const mesh = decodeDisplayLists(bytes, data.assembly, data.tree);
        const transfer = [mesh.positions.buffer, mesh.indices.buffer, mesh.edges.buffer, mesh.adjacency.buffer];
        if (mesh.normals) transfer.push(mesh.normals.buffer);
        self.postMessage(mesh, transfer);
    } catch (error) {
        self.postMessage({ error: error.message });
    }
};
