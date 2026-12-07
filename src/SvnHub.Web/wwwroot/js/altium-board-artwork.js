export function boardArtworkTransform(box, width, height, bottom) {
    return new DOMMatrix().scale(bottom ? -1 : 1, -1)
        .translate(-width / 2, -height / 2).scale(width / box.width, height / box.height);
}

export function artworkReader(svg, world, palette = {}) {
    return function collect(root, material, skipGroups = false, reference = root, knockout) {
        const records = [];
        if (!root) return records;
        function matrix(node) {
            let result = new DOMMatrix();
            const transforms = node.transform?.baseVal;
            for (let i = 0; i < (transforms?.numberOfItems ?? 0); i++)
                result = result.multiply(transforms.getItem(i).matrix);
            return result;
        }
        const ancestors = [];
        for (let node = reference.parentElement; node; node = node.parentElement) ancestors.unshift(node);
        const parent = ancestors.reduce((m, node) => m.multiply(matrix(node)), world);
        function visit(node, m, paint) {
            m = m.multiply(matrix(node));
            const attr = (name) => node.getAttribute(name);
            if (node.localName === 'g' || node.localName === 'clipPath' || node.localName === 'mask') {
                for (const child of node.children)
                    if (!skipGroups || child.localName !== 'g') visit(child, m, paint);
                return;
            }
            const stroke = attr('stroke');
            const color = stroke ?? paint ?? attr('fill') ?? '';
            if (node.localName === 'use') {
                const glyph = svg.getElementById(attr('href').slice(1));
                if (glyph) visit(glyph, m, color);
                return;
            }
            const match = /var\(--([\w-]+),\s*(#[\da-f]+)/i.exec(color);
            // The SVG paints via bores over copper for the flat artwork. In the
            // mesh the shared barrel contour already cuts every physical layer.
            if (material === 'copper' && match?.[1] === 'drill') return;
            if (match) palette[match[1]] ??= { color: match[2], opacity: Number(attr('opacity') ?? 1) };
            let path;
            const num = (name) => Number(attr(name));
            switch (node.localName) {
                case 'path':
                    path = attr('d');
                    break;
                case 'line':
                    path = `M${num('x1')} ${num('y1')}L${num('x2')} ${num('y2')}`;
                    break;
                case 'polygon':
                case 'polyline':
                    path = 'M' + attr('points') + (node.localName === 'polygon' ? 'Z' : '');
                    break;
                case 'ellipse':
                case 'circle': {
                    const x = num('cx'),
                        y = num('cy'),
                        rx = num('rx') || num('r'),
                        ry = num('ry') || rx;
                    path = `M${x - rx} ${y}a${rx} ${ry} 0 1 0 ${2 * rx} 0a${rx} ${ry} 0 1 0 ${-2 * rx} 0Z`;
                    break;
                }
                case 'rect': {
                    const x = num('x'),
                        y = num('y'),
                        w = num('width'),
                        h = num('height');
                    const rx = Math.min(w / 2, num('rx') || num('ry')),
                        ry = Math.min(h / 2, num('ry') || rx);
                    const arc = `a${rx} ${ry} 0 0 1 `;
                    path =
                        rx && ry
                            ? `M${x + rx} ${y}h${w - 2 * rx}${arc}${rx} ${ry}v${h - 2 * ry}${arc}${-rx} ${ry}h${2 * rx - w}${arc}${-rx} ${-ry}v${2 * ry - h}${arc}${rx} ${-ry}Z`
                            : `M${x} ${y}h${w}v${h}h${-w}Z`;
                    break;
                }
                default:
                    throw new Error('Unsupported board artwork element: ' + node.localName);
            }
            records.push({
                path,
                arcSteps: attr('data-arc-steps')?.split(' ').map(Number),
                transform: [m.a, m.c, m.e, m.b, m.d, m.f, 0, 0, 1],
                subtract: match ? !!material && match[1] !== material : color === knockout,
                evenOdd: attr('fill-rule') === 'evenodd',
                stroke: stroke ? num('stroke-width') : 0,
                round: attr('stroke-linecap') === 'round'
            });
        }
        visit(root, parent);
        return records;
    };
}
