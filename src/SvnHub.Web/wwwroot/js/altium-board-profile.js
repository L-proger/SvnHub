// Each run describes normals on successive edges of one final, clipped contour.
// A corner can carry a different normal on each incident edge.
export function forEachProfileCurveEdge(contours, curves, visit) {
    for (const { ring, start, normals } of curves ?? []) {
        const points = contours[ring];
        for (let j = 0; 2 * j + 3 < normals.length; j++) {
            const i = start + j;
            visit(points[i], points[(i + 1) % points.length],
                normals.slice(2 * j, 2 * j + 2), normals.slice(2 * j + 2, 2 * j + 4));
        }
    }
}
