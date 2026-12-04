import { DepthFormat, DepthStencilFormat, TextureUtils, UnsignedShortType } from '../lib/three/three.module.min.js';

const numbers = new Intl.NumberFormat();
const mib = bytes => (bytes / (1024 * 1024)).toFixed(1) + ' MiB';

// Logical storage of the scene's 2D textures. Renderbuffers (including MSAA),
// the browser framebuffer and driver overhead are separate allocations.
function textureBytes(texture) {
    let { width, height } = texture.image;
    const { format, type } = texture;
    let bytes = 0;
    while (width && height) {
        if (format === DepthFormat || format === DepthStencilFormat)
            bytes += width * height * (type === UnsignedShortType ? 2 : 4);
        else
            bytes += TextureUtils.getByteLength(width, height, format, type);
        if (!texture.generateMipmaps || (width === 1 && height === 1)) break;
        width = Math.max(1, Math.floor(width / 2));
        height = Math.max(1, Math.floor(height / 2));
    }
    return bytes;
}

function sceneMetrics(scene, textures) {
    const buffers = new Set();
    const geometries = new Set();
    let vertices = 0, triangles = 0, geometryBytes = 0, texturesBytes = 0;
    function addBuffer(attribute) {
        const buffer = attribute.isInterleavedBufferAttribute ? attribute.data : attribute;
        if (buffers.has(buffer)) return;
        buffers.add(buffer);
        geometryBytes += buffer.array.byteLength;
    }
    scene.traverse(object => {
        const geometry = object.geometry;
        if (!geometry || geometries.has(geometry)) return;
        geometries.add(geometry);
        if (geometry.index) addBuffer(geometry.index);
        for (const attribute of Object.values(geometry.attributes)) addBuffer(attribute);
    });
    scene.traverseVisible(object => {
        if (!object.isMesh) return;
        const geometry = object.geometry;
        const count = geometry.attributes.position.count;
        vertices += count;
        triangles += Math.floor((geometry.index?.count ?? count) / 3);
    });
    for (const texture of new Set(textures))
        if (texture) texturesBytes += textureBytes(texture);
    return { vertices: numbers.format(vertices), triangles: numbers.format(triangles),
        geometry: mib(geometryBytes), textures: mib(texturesBytes) };
}

export function sceneStats(panel, scene, getTextures) {
    const fields = Object.fromEntries(Array.from(panel.querySelectorAll('[data-stat]'), el => [el.dataset.stat, el]));
    let pending = 0, idleTimer, sampleStart, frames = 0, lastMetrics = -Infinity;
    function refresh() {
        if (!panel.open) return;
        for (const [key, value] of Object.entries(sceneMetrics(scene, getTextures())))
            if (fields[key].textContent !== value) fields[key].textContent = value;
    }
    function idle() {
        sampleStart = undefined;
        frames = 0;
        fields.fps.textContent = 'Idle';
        refresh();
    }
    function sample(now) {
        pending = 0;
        panel.hidden = false;
        if (sampleStart === undefined) {
            sampleStart = now;
            fields.fps.textContent = '— FPS';
        } else {
            frames++;
            const elapsed = now - sampleStart;
            if (elapsed >= 500) {
                fields.fps.textContent = Math.round(frames * 1000 / elapsed) + ' FPS';
                frames = 0;
                sampleStart = now;
            }
        }
        if (now - lastMetrics >= 500) {
            refresh();
            lastMetrics = now;
        }
        clearTimeout(idleTimer);
        idleTimer = setTimeout(idle, 750);
    }
    panel.addEventListener('toggle', refresh);
    return {
        // Coalesce synchronous draws and count the complete scene once per display frame.
        frame() { if (!pending) pending = requestAnimationFrame(sample); },
        dispose() {
            panel.removeEventListener('toggle', refresh);
            cancelAnimationFrame(pending);
            clearTimeout(idleTimer);
            panel.hidden = true;
        }
    };
}
