// The browser validates gzip CRC and length. Bound the actual output as well
// as the advertised size before allocating geometry from repository data.
export async function unpack(packed, limit) {
    const trailer = await packed.slice(-4).arrayBuffer();
    const size = new DataView(trailer).getUint32(0, true);
    if (size > limit) throw new Error('Saved graphics are too large for preview.');
    const bytes = new Uint8Array(size);
    const reader = packed.stream().pipeThrough(new DecompressionStream('gzip')).getReader();
    let offset = 0;
    try {
        for (;;) {
            const { done, value } = await reader.read();
            if (done) break;
            bytes.set(value, offset);
            offset += value.length;
        }
        if (offset !== size) throw new Error();
    } catch {
        throw new Error('The saved graphics are damaged or unsupported.');
    }
    return bytes;
}

async function readTree(packed) {
    const xml = new TextDecoder().decode(await unpack(packed, 4 * 1024 * 1024));
    if (xml.includes('<!DOCTYPE')) throw new Error('Unsupported SOLIDWORKS instance tree.');
    const doc = new DOMParser().parseFromString(xml, 'application/xml');
    const active = doc.querySelector('swConfiguration[swMostRecentConfiguration="YES"]');
    if (!active) return null;
    const models = new Map();
    for (const model of doc.querySelectorAll('swModel')) {
        const children = new Map();
        for (const ref of model.children) {
            if (ref.localName !== 'swReference') continue;
            const key = ref.getAttribute('swName') + '-' + ref.getAttribute('swReferenceNumber')
                + '@' + model.getAttribute('swName');
            children.set(key, {
                hidden: ref.getAttribute('swHidden') === 'YES' || ref.getAttribute('swSuppressed') === 'YES',
                model: ref.getAttribute('swModelRef'),
            });
        }
        models.set(model.getAttribute('id'), children);
    }
    return { root: active.getAttribute('swModelRef'), models };
}

// Counterpart to SolidWorksGraphics.Extract. Accept a Blob from any source.
export async function readGraphics(packed) {
    const treeLength = new DataView(await packed.slice(0, 4).arrayBuffer()).getUint32(0, true);
    const tree = treeLength ? await readTree(packed.slice(4, 4 + treeLength)) : null;
    const graphics = packed.slice(4 + treeLength);
    return { tree, graphics };
}
