import assert from 'node:assert/strict';
import test from 'node:test';
import { gzipSync } from 'node:zlib';
import { ArchiveReader } from '../src/SvnHub.Web/wwwroot/js/solidworks/archive.js';
import { readAppearance } from '../src/SvnHub.Web/wwwroot/js/solidworks/appearances.js';
import { decodeDisplayLists } from '../src/SvnHub.Web/wwwroot/js/solidworks/display-lists.js';
import { writeSilhouette } from '../src/SvnHub.Web/wwwroot/js/solidworks/edges.js';
import { unpack } from '../src/SvnHub.Web/wwwroot/js/solidworks/graphics.js';

function table(edgeIds = new Uint32Array(10), lastTriangle = [0, 0, 0, 1, 0, 0, 0, 1, 0]) {
    const bytes = [];
    function array(size, kind, data) {
        bytes.push(...new Uint8Array(new Uint32Array([size, kind, 2, data.byteLength / size]).buffer));
        bytes.push(...new Uint8Array(data.buffer));
    }
    array(4, 8, new Uint32Array([4, 3]));
    array(12, 100, new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0, ...lastTriangle]));
    array(12, 100, new Float32Array(Array(7).fill([0, 0, 1]).flat()));
    array(4, 8, new Uint32Array(edgeIds));
    array(4, 8, new Uint32Array([6, 4]));
    array(1, 8, new Uint8Array(10));
    return Buffer.from(bytes);
}

function instance(name, translation, rotation = []) {
    const matrix = new Float64Array([...rotation, ...translation, 1]);
    return Buffer.concat([Buffer.from([255, 254, 255, name.length]), Buffer.from(name, 'utf16le'),
        Buffer.from([rotation.length ? 1 : 0]), Buffer.from(matrix.buffer)]);
}

test('unaligned strips alternate winding, restart and preserve normals', () => {
    const bytes = Buffer.concat([Buffer.from([4, 0, 0]), table(), table()]);
    const mesh = decodeDisplayLists(bytes, false);
    assert.deepEqual([...mesh.indices], [0, 1, 2, 2, 1, 3, 4, 5, 6, 7, 8, 9, 9, 8, 10, 11, 12, 13]);
    assert.equal(mesh.positions.length, 42);
    assert.deepEqual([...mesh.normals.slice(0, 3)], [0, 0, 1]);
    assert.equal(mesh.edges.length, 0);
    assert.equal(mesh.adjacency.length, 0);
});

test('saved model edges include tangent joins and exclude strip diagonals and breaks', () => {
    // An XY square and a folded flap. The second strip starts on the
    // square's top edge with duplicated vertices in reverse winding.
    const mesh = decodeDisplayLists(table([1, 42, 43, 0, 44, 0, 1, 0, 45, 46],
        [0, 1, 0, 1, 1, 0, 0, 1, 1]), false);
    assert.deepEqual([...mesh.edges], [0, 1, 2, 0, 1, 3, 6, 4, 5, 6]);
    assert.equal(mesh.adjacency.length, 4);
    const facing = new Uint8Array(3), output = new Uint32Array(4);
    const silhouette = eye => writeSilhouette(mesh.positions, mesh.indices, mesh.adjacency, eye, facing, output);
    assert.equal(silhouette({ x: 1, y: 0, z: 2 }), 0);
    assert.equal(silhouette({ x: 1, y: 2, z: 2 }), 2);
    assert.deepEqual([...output.slice(0, 2)], [4, 5]);
    assert.equal(silhouette({ x: 1, y: 0, z: 2 }), 0);
});

test('nested assembly placements are absolute and hidden parents exclude their descendants', () => {
    const face = table([1, 42, 43, 0, 44, 45, 1, 46, 47, 48]);
    const bytes = Buffer.concat([
        instance('Group-1@Root', [5, 0, 0]), face,
        instance('Group-1@Root/Деталь-2@Group', [1, 2, 3], [0, 0, -1, 0, 1, 0, 1, 0, 0]), face,
        instance('Cover-1@Root/Pin-1@Cover', [10, 0, 0]), face,
    ]);
    const tree = { root: '2', models: new Map([['2', new Map([
        ['Group-1@Root', { model: '3' }], ['Cover-1@Root', { hidden: true }],
    ])]]) };
    const mesh = decodeDisplayLists(bytes, true, tree);
    assert.equal(mesh.positions.length, 42);
    assert.equal(mesh.edges.length, 28);
    assert.deepEqual(mesh.objects, [
        { start: 0, path: 'Group-1@Root' },
        { start: 7, path: 'Group-1@Root/Деталь-2@Group' },
    ]);
    assert.equal(Math.max(...mesh.edges), 13);
    assert.deepEqual([...mesh.positions.slice(0, 3)], [5, 0, 0]);
    assert.deepEqual([...mesh.positions.slice(21, 27)], [1, 2, 3, 1, 2, 2]);
    assert.deepEqual([...mesh.normals.slice(21, 24)], [1, 0, 0]);
});

test('truncated tables, non-finite vertices and missing assembly placements fail cleanly', () => {
    const bad = table();
    assert.throws(() => decodeDisplayLists(bad.subarray(0, -1), false), /No supported/);
    assert.throws(() => decodeDisplayLists(bad, true), /placement/);
    bad.writeFloatLE(NaN, 40);
    assert.throws(() => decodeDisplayLists(bad, false), /coordinates/);
    bad.writeUInt32LE(0xffffffff, 12);
    assert.throws(() => decodeDisplayLists(bad, false), /No supported/);
});

test('gzip size limit and checksum are enforced before decoding', async () => {
    const raw = table();
    const packed = gzipSync(raw);
    assert.deepEqual(Buffer.from(await unpack(new Blob([packed]), raw.length)), raw);
    await assert.rejects(unpack(new Blob([packed]), raw.length - 1), /too large/);
    packed[packed.length - 8] ^= 1;
    await assert.rejects(unpack(new Blob([packed]), raw.length), /damaged/);
    packed.writeUInt32LE(1, packed.length - 4);
    await assert.rejects(unpack(new Blob([packed]), raw.length), /damaged/);
});

// A small, self-contained DisplayLists archive with no proprietary model data.
const words = (...values) => Buffer.from(new Uint16Array(values).buffer);
const uints = (...values) => Buffer.from(new Uint32Array(values).buffer);
const floats = (...values) => Buffer.from(new Float32Array(values).buffer);
const doubles = (...values) => Buffer.from(new Float64Array(values).buffer);
const declaration = name => Buffer.concat([words(0xffff, 1, name.length), Buffer.from(name)]);
const string = value => Buffer.concat([Buffer.from([255, 254, 255, value.length]), Buffer.from(value, 'utf16le')]);

function visual(red, green, blue, transparency = 0) {
    return Buffer.concat([
        Buffer.from([red, green, blue, 0]), uints(0, 0), string(''), string('Сплав'),
        doubles(1, 0.8, 0.5, 0.25, transparency, 0.1),
        uints(0, 1, 0, 1, 1, 1), string(''), uints(1, 1, 55, 0), string('polishedaluminum'),
        Buffer.alloc(49), floats(0.6), Buffer.alloc(28), string('appearance.p2m'),
        Buffer.from([32, 64, 128, 0]), floats(0.7, 1.52), string(''),
        Buffer.alloc(76), string(''), Buffer.alloc(8), string(''), Buffer.alloc(8), string(''), Buffer.alloc(12),
    ]);
}

function appearance(...values) {
    return Buffer.concat([words(0x8032), visual(...values)]);
}

function documentWithAppearances({ faces, component, body = words(0), part = words(0), surface = false, edgeIds }) {
    const entries = [declaration('moVisualProperties_c'), visual(10, 20, 30)];
    if (component) entries.push(instance('Panel-1@Root', [1, 0, 0]), Buffer.alloc(81), component);
    entries.push(declaration('uoTempBodyTessData_c'), words(faces.length));
    for (const [i, face] of faces.entries()) {
        entries.push(i ? words(0x8036) : declaration('uoTempFaceTessData_c'),
            uints(3, 2), table(edgeIds?.[i]), Buffer.alloc(128), uints(0, 0, 0, 0, 0));
        if (surface) entries.push(uints(0, 1), Buffer.alloc(24), uints(4001), Buffer.alloc(64),
            uints(1, 77, 3001), Buffer.alloc(20), string('plane'), words(0), uints(1, 0), Buffer.alloc(28));
        const states = Array.isArray(face) ? face : [face];
        entries.push(uints(states.length));
        for (const [id, state] of states.entries()) entries.push(uints(id + 1), state);
        entries.push(uints(0, 0, 0, 0));
        if (surface) entries.push(uints(0), string('surface'), uints(0, 0));
    }
    entries.push(uints(0, 0, 0, 1, 0xffffffff), declaration('uoBodyPropInfo_c'), body,
        uints(1, 6, 0, 1, 0), string('Panel'), uints(1, 0xffffffff), part);
    return Buffer.concat(entries);
}

test('inline and referenced face appearances share an index range without duplicating vertices', () => {
    // Face class 54, first face 55, its appearance 56. Later references use the object ID.
    const bytes = documentWithAppearances({
        faces: [appearance(255, 0, 0, 0.6), appearance(0, 0, 255), words(56), words(0)],
        body: appearance(0, 128, 0), part: appearance(255, 255, 255), surface: true,
    });
    const mesh = decodeDisplayLists(bytes, false);
    assert.equal(mesh.appearancesComplete, true);
    assert.deepEqual(mesh.groups.map(g => [g.start, g.count, g.material.rgb]),
        [[0, 18, 0xff0000], [18, 9, 0x0000ff], [27, 9, 0x008000]]);
    assert.equal(mesh.positions.length, 4 * 7 * 3);
    assert.deepEqual(mesh.objects, [{ start: 0, name: 'Panel' }]);
    assert.equal(mesh.indices[9], 14);
    assert.deepEqual(mesh.groups[0].material, {
        rgb: 0xff0000, ambient: 1, diffuse: 0.8, specular: 0.5, shininess: 0.25,
        transparency: 0.6, emission: 0.1, physicalMaterial: 'Сплав', shader: 'polishedaluminum',
        reflectivity: Math.fround(0.6), specularColor: 0x204080, specularSpread: Math.fround(0.7),
        ior: Math.fround(1.52),
    });
});

test('optional shader fields preserve zeros and invalid values leave the base colour intact', () => {
    const bytes = visual(12, 34, 56);
    const path = string('appearance.p2m');
    const start = bytes.indexOf(path);
    bytes.writeFloatLE(0, start - 32);
    bytes.writeUInt32LE(0, start + path.length);
    bytes.writeFloatLE(NaN, start + path.length + 4);
    bytes.writeFloatLE(Infinity, start + path.length + 8);
    const reader = new ArchiveReader(bytes);
    const surface = readAppearance(reader);
    assert.equal(reader.offset, bytes.length);
    assert.equal(surface.rgb, 0x0c2238);
    assert.equal(surface.reflectivity, 0);
    assert.equal(surface.specularColor, 0);
    assert.equal(surface.specularSpread, undefined);
    assert.equal(surface.ior, undefined);
    assert.throws(() => readAppearance(new ArchiveReader(bytes, 0, start + path.length + 9)), RangeError);
});

test('a shared curve keeps every segment from one face across material groups', () => {
    const mesh = decodeDisplayLists(documentWithAppearances({
        faces: [appearance(255, 0, 0), appearance(0, 0, 255), words(56)],
        edgeIds: [
            [1, 10, 11, 0, 12, 13, 1, 10, 14, 15],
            [1, 10, 11, 0, 12, 13, 1, 10, 14, 15],
            [1, 30, 31, 0, 32, 33, 1, 34, 35, 36],
        ],
    }), false);
    assert.equal(mesh.appearancesComplete, true);
    assert.equal(mesh.edges.length, 28);
    assert.deepEqual([...mesh.edges.slice(0, 14)], [0, 1, 2, 0, 1, 3, 3, 2, 4, 5, 6, 4, 5, 6]);
    assert.ok(mesh.edges.slice(14).every(i => i >= 14 && i < 21));
});

test('component overrides faces and unstyled faces inherit part or document properties', () => {
    const faces = [appearance(99, 0, 0), words(0)];
    const part = appearance(2, 3, 4);
    const component = appearance(25, 33, 100);
    const mesh = decodeDisplayLists(documentWithAppearances({ faces, part, component }), true);
    assert.equal(mesh.appearancesComplete, true);
    assert.equal(mesh.groups.length, 1);
    assert.equal(mesh.groups[0].material.rgb, 0x192164);
    assert.equal(mesh.positions[0], 1);
    assert.equal(decodeDisplayLists(documentWithAppearances({ faces, part }), false).groups[1].material.rgb, 0x020304);
    assert.equal(decodeDisplayLists(documentWithAppearances({ faces }), false).groups[1].material.rgb, 0x0a141e);
});

test('later display states participate in object numbering without replacing the first state', () => {
    const bytes = documentWithAppearances({
        faces: [[appearance(50, 60, 70), appearance(255, 255, 255)], words(57), appearance(50, 60, 70)],
    });
    const mesh = decodeDisplayLists(bytes, false);
    assert.equal(mesh.appearancesComplete, true);
    assert.deepEqual(mesh.groups.map(g => [g.count, g.material.rgb]), [[18, 0x323c46], [9, 0xffffff]]);
});

test('invalid appearance references and truncated records preserve the mesh and report incomplete styles', () => {
    const bytes = documentWithAppearances({ faces: [words(1234)] });
    for (const data of [bytes, bytes.subarray(0, bytes.indexOf(table()) + table().length)]) {
        const mesh = decodeDisplayLists(data, false);
        assert.equal(mesh.appearancesComplete, false);
        assert.equal(mesh.groups[0].material.rgb, 0x0a141e);
        assert.equal(mesh.indices.length, 9);
    }
    const noMaterial = decodeDisplayLists(table(), false);
    assert.equal(noMaterial.appearancesComplete, false);
    assert.equal(noMaterial.groups[0].material, null);
});

test('MFC extended archive references distinguish object and class IDs', () => {
    const reader = new ArchiveReader(Buffer.concat([
        words(0x7fff), uints(65562), words(0x7fff), uints(0x80000032), words(0xffff),
    ]));
    assert.equal(reader.reference(), 65562);
    assert.equal(reader.reference(), -50);
    assert.throws(() => reader.reference(), /declaration/);
});
