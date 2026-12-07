import { artworkReader } from './altium-board-artwork.js';
import { boardRegions } from './altium-board-regions.js';

export function loadRulerContours(art, signal) {
    return new Promise((resolve, reject) => {
        signal.throwIfAborted();
        const worker = new Worker(new URL('./altium-board-mesh-worker.js', import.meta.url));
        const abort = () => { worker.terminate(); reject(signal.reason); };
        const finish = () => { worker.terminate(); signal.removeEventListener('abort', abort); };
        signal.addEventListener('abort', abort, { once: true });
        worker.onerror = event => { finish(); reject(new Error(event.message)); };
        worker.onmessage = ({ data }) => {
            finish();
            if (data.error) reject(new Error(data.error));
            else resolve(contourPicker(data.rings));
        };
        try { worker.postMessage({ ruler: art }); }
        catch (error) { finish(); reject(error); }
    });
}

// Read the same SVG that is on screen, including the clipping group that replays exposed copper.
export function rulerArtwork(svg, world, hidden, bottom) {
    const read = artworkReader(svg, world);
    const get = id => svg.getElementById(id);
    const mask = get('soldermask');
    const clip = mask?.querySelector('[clip-path]');
    const openingId = clip?.getAttribute('clip-path').match(/^url\(#(.+)\)$/)?.[1];
    const paint = group => group?.querySelector('[fill]')?.getAttribute('fill');
    return {
        board: read(get('substrate')), cutouts: read(get('cutouts')),
        holes: read(get('drill-apertures')?.querySelector('path')), recess: read(get('drills')),
        copper: hidden?.has(bottom ? 32 : 1) ? [] : read(get('copper'), 'copper', false, get('copper'), paint(get('substrate'))),
        silk: hidden?.has(bottom ? 34 : 33) ? [] : read(get('silkscreen'), 'silk', false, get('silkscreen'), paint(mask)),
        mask: hidden?.has(bottom ? 38 : 37) ? [] : read(mask, 'mask', true),
        opacity: Number(mask?.querySelector('[fill]')?.getAttribute('opacity') ?? 1),
        openings: openingId ? read(get(openingId), null, false, clip) : []
    };
}

// Inspection SVGs are top-view positive/negative coverage in the layer's own bounds.
export async function routingRulerArtwork(svg, world, routing, signal) {
    const read = artworkReader(svg, world);
    const art = { board: read(svg.getElementById('substrate')), cutouts: read(svg.getElementById('cutouts')),
        holes: [], recess: [], copper: [], silk: [], mask: [], openings: [] };
    const layer = await routing.loadActive();
    if (!layer) return art;
    const text = await (await fetch(layer.url, { signal })).text();
    const source = new DOMParser().parseFromString(text, 'image/svg+xml').documentElement;
    const box = source.viewBox.baseVal;
    const toBoard = new DOMMatrix().translate(layer.x - layer.width / 2, layer.y + layer.height / 2)
        .scale(layer.width / box.width, -layer.height / box.height);
    art.copper = artworkReader(source, toBoard)(source.getElementById('layer-coverage'), null, false,
        source, 'rgb(0,0,0)');
    return art;
}

// Raw primitives overlap. Only the borders between the painted areas form visible ruler targets.
export function rulerContours(PathKit, Clipper, art) {
    const { region, minus, intersect, contours, dispose } = boardRegions(PathKit, Clipper);
    try {
        const board = minus(minus(region(art.board), region(art.cutouts)), region(art.holes));
        const recess = intersect(region(art.recess), board);
        const surface = minus(board, recess);
        const silk = intersect(region(art.silk), surface);
        const belowInk = minus(surface, silk);
        const copper = intersect(region(art.copper), belowInk);
        const areas = [board, recess, silk];
        if (art.mask.length && art.opacity > 0) {
            const mask = intersect(minus(region(art.mask), region(art.openings)), belowInk);
            areas.push(mask, minus(copper, mask));
            if (art.opacity < 1) areas.push(intersect(copper, mask));
        } else areas.push(copper);
        return areas.flatMap(area => contours(area).map(ring => new Float64Array(ring.flat())));
    } finally {
        dispose();
    }
}

// Board coordinates are in mm. Allow round-off when testing incidence on a ruler axis.
export const axisEpsilon = 1e-9;

// Signed distances along and across a unit direction, relative to the constrained cursor.
function axisIntersection(a, b, offsetA, offsetB) {
    if (Math.abs(offsetA) <= axisEpsilon) {
        if (Math.abs(offsetB) <= axisEpsilon)
            return Math.max(Math.min(a, b), Math.min(Math.max(a, b), 0));
        return a;
    }
    if (Math.abs(offsetB) <= axisEpsilon) return b;
    if ((offsetA > 0) === (offsetB > 0)) return null;
    return a + (b - a) * offsetA / (offsetA - offsetB);
}

export function contourPicker(rings) {
    const blocks = [];
    for (const points of rings) {
        const corners = new Uint8Array(points.length / 2);
        let block;
        for (let i = 0; i < points.length; i += 2) {
            const x = points[i], y = points[i + 1];
            const j = (i + points.length - 2) % points.length, k = (i + 2) % points.length;
            // Reject whole stretches of large pours before checking individual edges during hover.
            if (i % 64 === 0) {
                block = { points, corners, start: i, end: Math.min(i + 64, points.length),
                    left: points[j], right: points[j], low: points[j + 1], high: points[j + 1] };
                blocks.push(block);
            }
            block.left = Math.min(block.left, x); block.right = Math.max(block.right, x);
            block.low = Math.min(block.low, y); block.high = Math.max(block.high, y);
            const ax = x - points[j], ay = y - points[j + 1], bx = points[k] - x, by = points[k + 1] - y;
            // Small turns along tessellated arcs are continuous edges for picking.
            corners[i / 2] = ax * bx + ay * by < Math.cos(Math.PI / 8) * Math.hypot(ax, ay) * Math.hypot(bx, by);
        }
    }
    // The optional projection returns cursor-relative CSS pixels and camera depth.
    return (x, y, radius, { project, pixelRadius, direction, wantNormal } = {}) => {
        let best = null, cornerDistance = pixelRadius ?? radius, edgeDistance = cornerDistance;
        let normalX, normalY;
        for (const { points, corners, start, end, left, right, low, high } of blocks) {
            if (x < left - radius || x > right + radius || y < low - radius || y > high + radius) continue;
            for (let i = start, j = start ? start - 2 : points.length - 2; i < end; j = i, i += 2) {
                const vx = points[i], vy = points[i + 1];
                const ex = points[j], ey = points[j + 1];
                if (Math.min(vx, ex) > x + radius || Math.max(vx, ex) < x - radius ||
                    Math.min(vy, ey) > y + radius || Math.max(vy, ey) < y - radius) continue;
                const a = project ? project(vx, vy) : [vx - x, vy - y, 1];
                if (!a) continue;
                const across = direction && direction[0] * a[1] - direction[1] * a[0];
                if (corners[i / 2] && (!direction || Math.abs(across) <= axisEpsilon)) {
                    const d = Math.hypot(a[0], a[1]);
                    if (d < cornerDistance) {
                        cornerDistance = d;
                        best = { x: vx, y: vy, corner: true };
                    }
                }
                if (best?.corner) continue;
                if (direction) {
                    const [ux, uy] = direction, bx = ex - x, by = ey - y;
                    const along = axisIntersection(ux * a[0] + uy * a[1], ux * bx + uy * by,
                        across, ux * by - uy * bx);
                    if (along !== null && Math.abs(along) < edgeDistance) {
                        edgeDistance = Math.abs(along);
                        best = { x: x + along * ux, y: y + along * uy, corner: false };
                    }
                    continue;
                }
                const b = project ? project(ex, ey) : [ex - x, ey - y, 1];
                if (!b) continue;
                const dx = b[0] - a[0], dy = b[1] - a[1];
                const t = Math.max(0, Math.min(1, -(a[0] * dx + a[1] * dy) / (dx * dx + dy * dy || 1)));
                const d = Math.hypot(a[0] + t * dx, a[1] + t * dy);
                if (d < edgeDistance) {
                    edgeDistance = d;
                    const u = t * a[2] / ((1 - t) * b[2] + t * a[2]);
                    best = { x: vx + u * (ex - vx), y: vy + u * (ey - vy), corner: false };
                    if (wantNormal) { normalX = vy - ey; normalY = ex - vx; }
                }
            }
        }
        if (wantNormal && best && !best.corner) {
            const length = Math.hypot(normalX, normalY);
            if (length > 0) best.normal = [normalX / length, normalY / length];
        }
        return best;
    };
}
