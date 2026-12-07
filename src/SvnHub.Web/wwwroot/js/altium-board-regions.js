// Flatten curves after expanding strokes and mapping them to board coordinates.
// A chord tolerance of 0.001 mm also keeps lettering independent of the camera.
function flatten(path, arcs, steps) {
    const rings = [];
    const curvedRings = new Set();
    let ring, start;
    for (const [verb, ...p] of path.toCmds()) {
        if (verb === 0) {
            ring = [[p[0], p[1]]];
            rings.push(ring);
        } else if (verb === 1) {
            ring.push(p);
        } else if (verb !== 5) {
            curvedRings.add(ring);
            start = ring.at(-1);
            const end = verb === 4 ? p.slice(4, 6) : p.slice(2, 4);
            function at(t) {
                const u = 1 - t;
                if (verb === 4)
                    return [0, 1].map(
                        (i) =>
                            u * u * u * start[i] +
                            3 * u * u * t * p[i] +
                            3 * u * t * t * p[2 + i] +
                            t * t * t * end[i]
                    );
                const w = verb === 3 ? p[4] : 1;
                return [0, 1].map(
                    (i) =>
                        (u * u * start[i] + 2 * u * t * w * p[i] + t * t * end[i]) / (u * u + 2 * u * t * w + t * t)
                );
            }
            // The stroke expander also emits Beziers for round ends and joins.
            // Keep their tangents on the same chords used by the polygon mesh.
            function normalAt(t) {
                const u = 1 - t;
                const derivative = i => {
                    if (verb === 4) return u * u * (p[i] - start[i]) +
                        2 * u * t * (p[2 + i] - p[i]) + t * t * (end[i] - p[2 + i]);
                    const w = verb === 3 ? p[4] : 1;
                    return u * u * w * (p[i] - start[i]) + u * t * (end[i] - start[i]) + t * t * w * (end[i] - p[i]);
                };
                const dx = derivative(0), dy = derivative(1), length = Math.hypot(dx, dy);
                return [dy / length, -dx / length];
            }
            function subdivide(a, b, pa, pb, depth) {
                const mid = (a + b) / 2,
                    pm = at(mid);
                // Test both halves as well to catch the inflection of an S-shaped cubic.
                const error = (t) => {
                    const v = at(a + (b - a) * t);
                    return Math.hypot(v[0] - (pa[0] + (pb[0] - pa[0]) * t), v[1] - (pa[1] + (pb[1] - pa[1]) * t));
                };
                if (depth < 16 && Math.max(error(0.25), error(0.5), error(0.75)) > 0.001) {
                    subdivide(a, mid, pa, pm, depth + 1);
                    subdivide(mid, b, pm, pb, depth + 1);
                } else {
                    ring.push(pb);
                    if (arcs) arcs.add(pa, pb, normalAt(a), normalAt(b));
                }
            }
            subdivide(0, 1, start, end, 0);
        }
    }
    return rings
        .map((points, index) => {
            const unique = points.filter(([x, y], i) => {
                const previous = points[(i + points.length - 1) % points.length];
                return x !== previous[0] || y !== previous[1];
            });
            if (arcs && steps?.[index]) arcs.addQuarters(points, steps[index]);
            else if (arcs && !curvedRings.has(points)) arcs.addSampledQuadratics(unique);
            return unique;
        })
        .filter((points) => points.length >= 3);
}

export function boardRegions(PathKit, Clipper) {
    let owned = new Set();
    function keep(path) {
        if (!path) throw new Error('Could not resolve board contours.');
        owned.add(path);
        return path;
    }
    // A boolean operation may return a borrowed input when there is nothing to
    // clip. Only a newly allocated result escapes a temporary scope.
    function withTemporaryPaths(build) {
        const parent = owned;
        owned = new Set();
        try {
            const result = build();
            if (owned.delete(result)) parent.add(result);
            return result;
        } finally {
            for (const path of owned) path.delete();
            owned = parent;
        }
    }
    const precision = 5; // 10 nm boolean grid in millimetres, well below the curve tolerance.
    const empty = keep(new Clipper.PathsD());
    const op = (a, b, type) => keep(Clipper.BooleanOpD(type, Clipper.FillRule.NonZero, a, b, precision));
    const intersect = (a, b) => a.size() && b.size() ? op(a, b, Clipper.ClipType.Intersection) : empty;
    const minus = (a, b) => a.size() && b.size() ? op(a, b, Clipper.ClipType.Difference) : a;
    const unite = (a, b) => op(a, b, Clipper.ClipType.Union);
    function release(path) {
        if (path !== empty && owned.delete(path)) path.delete();
    }
    function addRing(paths, ring) {
        const path = Clipper.MakePathD(ring.flat());
        try {
            paths.push_back(path);
        } finally {
            path.delete();
        }
    }
    function addFilled(paths, rings, fillRule) {
        const normalized = Clipper.BooleanOpD(Clipper.ClipType.Union, fillRule, rings, empty, precision);
        try {
            for (let i = 0; i < normalized.size(); i++) {
                const path = normalized.get(i);
                paths.push_back(path);
                path.delete();
            }
        } finally {
            normalized.delete();
        }
    }
    function addEvenOddContours(paths, contours) {
        const rings = new Clipper.PathsD();
        try {
            for (const contour of contours) addRing(rings, contour);
            addFilled(paths, rings, Clipper.FillRule.EvenOdd);
        } finally {
            rings.delete();
        }
    }
    function contours(paths, minimum = 3) {
        const rings = [];
        for (let i = 0; i < paths.size(); i++) {
            const path = paths.get(i),
                values = path.view(),
                ring = [];
            for (let j = 0; j < values.length; j += 3) ring.push([values[j], values[j + 1]]);
            path.delete();
            if (ring.length >= minimum) rings.push(ring);
        }
        return rings;
    }
    // Resolve the SVG fill rule of each primitive before combining its rings.
    // Batch consecutive paints of the same polarity, retaining knockout order.
    function region(records, arcs) {
        let out = empty,
            subtract = false;
        const batch = new Clipper.PathsD();
        function flush() {
            if (batch.size()) {
                const previous = out;
                out = subtract ? minus(out, batch) : unite(out, batch);
                if (out !== previous) release(previous);
            }
            batch.clear();
        }
        try {
            for (const r of records) {
                if (!!r.subtract !== subtract) {
                    flush();
                    subtract = !!r.subtract;
                }
                const path = PathKit.FromSVGString(r.path);
                if (!path) throw new Error('Invalid board vector path.');
                const rings = new Clipper.PathsD();
                try {
                    if (
                        r.stroke &&
                        !path.stroke({
                            width: r.stroke,
                            cap: r.round ? PathKit.StrokeCap.ROUND : PathKit.StrokeCap.BUTT,
                            join: PathKit.StrokeJoin.ROUND
                        })
                    )
                        throw new Error('Could not expand board stroke.');
                    if (r.transform) path.transform(...r.transform);
                    for (const ring of flatten(path, arcs, r.arcSteps)) addRing(rings, ring);
                    addFilled(batch, rings, r.evenOdd ? Clipper.FillRule.EvenOdd : Clipper.FillRule.NonZero);
                } finally {
                    path.delete();
                    rings.delete();
                }
            }
            flush();
            return out;
        } finally {
            batch.delete();
        }
    }
    function dispose() {
        for (const path of owned) path.delete();
    }
    return { keep, empty, precision, release, region, contours, intersect, minus, addRing, addEvenOddContours, withTemporaryPaths, dispose };
}
