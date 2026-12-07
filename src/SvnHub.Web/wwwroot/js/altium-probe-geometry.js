// All three views pick against the same source primitives. Coordinates are in sheet
// viewBox units for schematics and millimetres, Y down, for both board views.
export const selectionColors = { primary: '#ff8c14', boardNet: '#e7c449', schematicNet: '#00a3c4' };
// Display-space brightness of the board behind an active selection.
export const boardSelectionBrightness = 0.62;

export function geometry(shape) {
    const [x, y, x2, y2] = shape.points;
    if (shape.kind === 'component')
        return 'M' + x + ' ' + y + 'H' + x2 + 'V' + y2 + 'H' + x + 'Z';
    if (shape.points.length > 2)
        return 'M' + shape.points.join(' ');
    const w = shape.width / 2, h = shape.height / 2;
    const angle = shape.angle * Math.PI / 180;
    const corner = (u, v) => [x + u * Math.cos(angle) - v * Math.sin(angle), y + u * Math.sin(angle) + v * Math.cos(angle)].join(' ');
    if (shape.round && w > 0 && h > 0) {
        const arc = 'A' + w + ' ' + h + ' ' + shape.angle + ' 0 1 ';
        return 'M' + corner(-w, 0) + arc + corner(w, 0) + arc + corner(-w, 0) + 'Z';
    }
    return 'M' + [corner(-w,-h), corner(w,-h), corner(w,h), corner(-w,h)].join(' ') + 'Z';
}

export function hit(shape, x, y, tolerance) {
    const p = shape.points;
    if (!p.length) return false;
    if (shape.kind === 'component')
        return x >= Math.min(p[0],p[2]) && x <= Math.max(p[0],p[2]) &&
            y >= Math.min(p[1],p[3]) && y <= Math.max(p[1],p[3]);
    if (p.length === 2) {
        const a = shape.angle * Math.PI / 180, dx = x - p[0], dy = y - p[1];
        const u = (dx * Math.cos(a) + dy * Math.sin(a)) / (shape.width / 2 + tolerance);
        const v = (-dx * Math.sin(a) + dy * Math.cos(a)) / (shape.height / 2 + tolerance);
        return shape.round ? u*u + v*v <= 1 : Math.max(Math.abs(u),Math.abs(v)) <= 1;
    }
    const radius = shape.width / 2 + tolerance;
    for (let i = 2; i < p.length; i += 2) {
        const dx = p[i] - p[i-2], dy = p[i+1] - p[i-1];
        const u = x - p[i-2], v = y - p[i-1];
        const t = Math.max(0, Math.min(1, (u*dx + v*dy) / (dx*dx + dy*dy || 1)));
        if ((u-t*dx)**2 + (v-t*dy)**2 <= radius**2) return true;
    }
    return false;
}

export function isOnBoardLayer(shape, layer) {
    if (shape.layer === layer || shape.layer === 74) return true;
    if (shape.kind !== 'via') return false;
    return layer >= Math.min(shape.layer, shape.endLayer) && layer <= Math.max(shape.layer, shape.endLayer);
}

export function pick(shapes, x, y, tolerance, layer, includeComponents = true) {
    let best = null, rank = 0;
    for (const s of shapes) {
        if (!includeComponents && s.kind === 'component') continue;
        if (layer && !isOnBoardLayer(s, layer)) continue;
        let priority = s.kind === 'component' ? 1 : ['pin','pad','via'].includes(s.kind) ? 3 : 2;
        if (!hit(s, x, y, tolerance)) continue;
        // A tolerance halo around an adjacent pad must not steal a click on copper.
        if (priority > 1 && hit(s, x, y, 0)) priority += 2;
        if (priority > rank) {
            best = s;
            rank = priority;
        }
    }
    return best;
}

export function onPick(element, callback, signal) {
    let start;
    element.addEventListener('pointerdown', e => {
        start = e.isPrimary && e.button === 0 ? [e.pointerId, e.clientX, e.clientY] : null;
    }, { capture: true, signal });
    element.addEventListener('pointermove', e => {
        if (start && Math.hypot(e.clientX - start[1], e.clientY - start[2]) > 4) start = null;
    }, { signal });
    element.addEventListener('pointercancel', () => { start = null; }, { signal });
    element.addEventListener('pointerup', e => {
        if (start?.[0] === e.pointerId && Math.hypot(e.clientX-start[1], e.clientY-start[2]) <= 4) callback(e);
        start = null;
    }, { signal });
}
