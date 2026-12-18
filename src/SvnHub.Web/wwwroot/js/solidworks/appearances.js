import { ArchiveReader, classPayload } from './archive.js';

function rgbFromColorRef(color) {
    return ((color & 255) << 16) | (color & 0xff00) | (color >>> 16);
}

// The display colour is a COLORREF. The shader may have its own tint and
// the engineering material (steel, alloy, etc.) is a separate property.
export function readAppearance(reader) {
    const color = reader.uint();
    reader.skip(8); // line settings and secondary colour
    reader.string();
    const physicalMaterial = reader.string();
    const ambient = reader.double(), diffuse = reader.double(), specular = reader.double();
    const shininess = reader.double(), transparency = reader.double(), emission = reader.double();
    if (color > 0xffffff || ![ambient, diffuse, specular, shininess, transparency, emission]
        .every(value => value >= 0 && value <= 1)) throw new RangeError('Invalid visual properties.');

    const hasMapping = reader.uint();
    if (hasMapping === 1) {
        reader.skip(13 * 8);
        reader.string();
        reader.skip(22);
    } else if (hasMapping !== 0) throw new RangeError('Unknown texture mapping.');
    reader.skip(5 * 4);
    reader.string();
    reader.uint();
    const hasShader = reader.uint();
    const appearance = {
        rgb: rgbFromColorRef(color),
        ambient, diffuse, specular, shininess, transparency, emission, physicalMaterial, shader: '',
    };
    if (hasShader === 1) {
        reader.skip(8);
        appearance.shader = reader.string();
        readShaderProperties(reader, appearance);
    } else if (hasShader !== 0) throw new RangeError('Unknown shader record.');
    return appearance;
}

function skipArray(reader, size) {
    if (reader.uint() !== size || reader.uint() !== 100 || reader.uint() !== 2)
        throw new RangeError('Unsupported face data array.');
    reader.skip(size * reader.uint());
}

// Face attributes follow the six triangle-strip arrays. Newer writers also
// serialize a surface, its edge IDs and control points before the state map.
function faceStates(reader) {
    reader.skip(128); // fixed face bounds and flags
    if (reader.uint()) skipArray(reader, 8);
    if (reader.uint()) {
        skipArray(reader, 12);
        skipArray(reader, 12);
    }
    if (reader.uint()) {
        skipArray(reader, 4);
        skipArray(reader, 4);
    }
    reader.skip(8);
    let count = reader.uint();
    if (count === 0) {
        reader.skip(4 + 3 * 8); // surface ID and direction
        const type = reader.uint();
        if (type < 4001 || type > 4010) throw new RangeError('Unsupported surface.');
        reader.skip(8 * 8);
        reader.skip(reader.uint() * 8); // edge ID / curve type pairs
        reader.skip(20);
        reader.string();
        reader.word();
        const points = reader.uint();
        reader.uint();
        reader.skip(points * (4 + 3 * 8));
        count = reader.uint();
    }
    return count;
}

// The inline shader uses single precision. Its legacy roughness is the
// specular spread, distinct from the perceptual roughness used by PBR.
function readShaderProperties(reader, appearance) {
    reader.skip(49); // tint, mapping and flags
    const reflectivity = reader.float();
    reader.skip(28);
    reader.string(); // external .p2m path, never resolved
    const specularColor = reader.uint();
    const spread = reader.float(), ior = reader.float();

    // Invalid optional fields should not discard the face's display colour.
    if (reflectivity >= 0 && reflectivity <= 1) appearance.reflectivity = reflectivity;
    if (specularColor <= 0xffffff) appearance.specularColor = rgbFromColorRef(specularColor);
    if (spread >= 0 && spread <= 1) appearance.specularSpread = spread;
    if (ior >= 1 && Number.isFinite(ior)) appearance.ior = ior;

    // Secondary maps and optional extension records.
    reader.string();
    reader.skip(76);
    reader.string();
    reader.skip(4);
    const extended = reader.hasString();
    if (extended) {
        reader.string();
        reader.string();
        reader.string();
        reader.skip(92);
        reader.string();
        reader.skip(8);
    } else {
        reader.skip(4);
    }
    reader.string();
    reader.skip(8);
    reader.string();
    reader.skip(extended ? 20 : 12);
}

function skipFaceIdentifiers(reader) {
    reader.skip(8);
    reader.skip(8 * reader.uint()); // state and flag pairs
    reader.skip(4);
    if (reader.hasString(4)) {
        reader.skip(4);
        reader.string(); // surface identifier
        reader.skip(8);
    }
}

// Each newly serialized class and each new object consumes one archive ID.
// References consume none. Hidden components still participate in numbering.
class AppearanceArchive {
    constructor(faceClass) {
        this.next = faceClass + 1;
        this.objects = new Map();
        this.bodyClass = 0;
    }

    visual(reader) {
        const tag = reader.reference();
        if (tag === 0) return;
        if (tag > 0) {
            if (!this.objects.has(tag)) throw new RangeError('Unknown appearance reference.');
            return this.objects.get(tag);
        }
        this.visualClass ??= -tag;
        if (this.visualClass !== -tag) throw new RangeError('Unexpected appearance class.');
        const id = this.next++;
        const appearance = readAppearance(reader);
        this.objects.set(id, appearance);
        return appearance;
    }

    states(reader, count) {
        if (!count || count > 256) throw new RangeError('Invalid display state count.');
        let first;
        for (let i = 0; i < count; i++) {
            reader.uint(); // display state ID
            const value = this.visual(reader);
            if (!i) first = value;
        }
        return first;
    }

    body(reader) {
        reader.skip(12); // body ID and flags
        const count = reader.uint();
        if (!count || count > 256) throw new RangeError('Invalid body state count.');
        let body;
        for (let i = 0; i < count; i++) {
            reader.uint(); // display state ID
            if (!this.bodyClass) {
                reader.expectClass('uoBodyPropInfo_c');
                this.bodyClass = this.next++;
            } else if (reader.reference() !== -this.bodyClass) {
                throw new RangeError('Unknown body state.');
            }
            this.next++;
            const visual = this.visual(reader);
            if (!i) body = visual;
            reader.skip(16);
        }
        reader.uint();
        return { name: reader.string(), appearance: body };
    }
}

function componentAppearance(archive, reader) {
    // The saved transform is followed by one flag and ten bounding values.
    reader.skip(1 + 10 * 8);
    return archive.visual(reader);
}

function enterPart(archive, bytes, instances, previous, current, firstFace, partClass) {
    let appearance;
    for (let i = previous + 1; i <= current; i++) {
        const instance = instances[i];
        const end = i === current ? firstFace : instances[i + 1].start;
        archive.next++; // assembly instance
        const reader = new ArchiveReader(bytes, instance.end, end);
        appearance = componentAppearance(archive, reader);
        archive.next++; // part tessellation
        if (i === current) break;
        // Zero-body parts still carry an instance header and a state map.
        reader.string(); // configuration
        reader.skip(12);
        reader.string(); // model
        reader.string(); // path
        reader.skip(60);
        reader.string();
        reader.string();
        reader.string(); // instance display name
        if (reader.hasString()) reader.string();
        reader.skip(24);
        if (reader.word() !== partClass || reader.word() !== 0)
            throw new RangeError('Unsupported empty component.');
        const count = reader.uint();
        if (count) archive.states(reader, count);
    }
    return appearance;
}

function readBodies(bytes, tables, instances, fallback) {
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    const first = tables[0].start;
    const body = classPayload(bytes, 'uoTempBodyTessData_c', 0, first);
    if (body < 0 || classPayload(bytes, 'uoTempFaceTessData_c', body, first) !== first - 8) return false;
    // The first use declares a class. Subsequent objects store its ID in
    // place of the class name. Start the object table at that known ID.
    const faceTag = tables.length > 1 ? view.getUint16(tables[1].start - 10, true) : 0;
    if (tables.length > 1 && !(faceTag & 0x8000)) return false;
    // A body class declaration and its first instance precede the face class.
    const bodyTag = faceTag - 2;
    const archive = new AppearanceArchive(faceTag & 0x7fff);
    let component;
    const firstInstance = tables[0].instance;
    if (firstInstance >= 0) {
        // This override precedes the first body class declaration.
        const reader = new ArchiveReader(bytes, instances[firstInstance].end, first);
        component = componentAppearance(new AppearanceArchive(0), reader);
    }
    let partStart = 0;
    for (let begin = 0; begin < tables.length;) {
        const head = tables[begin];
        if (begin) {
            if (view.getUint16(head.start - 14, true) !== bodyTag) return false;
            archive.next++; // body tessellation
        }
        const count = view.getUint16(begin ? head.start - 12 : body, true);
        const end = begin + count;
        if (!count || end > tables.length) return false;
        const next = tables[end];
        const partDone = next?.instance !== head.instance;
        const limit = partDone ? instances[head.instance + 1]?.start ?? bytes.length : next.start;
        let reader;
        for (let i = begin; i < end; i++) {
            const face = tables[i];
            face.body = begin;
            if (i && view.getUint16(face.start - 10, true) !== faceTag) return false;
            archive.next++; // face tessellation
            reader = new ArchiveReader(bytes, face.end, i + 1 < end ? tables[i + 1].start : limit);
            const appearance = archive.states(reader, faceStates(reader));
            face.appearance = component ?? appearance;
            skipFaceIdentifiers(reader);
            if (i + 1 < end && reader.offset !== tables[i + 1].start - 10) return false;
        }
        const metadata = archive.body(reader);
        head.bodyName = metadata.name;
        for (let i = begin; i < end; i++) tables[i].appearance ??= metadata.appearance;
        if (partDone) {
            // Suppressed geometry can still have a body and a counted array
            // of null face pointers. These bodies have no strip tables.
            while (reader.view.getUint16(reader.offset, true) === bodyTag) {
                reader.word();
                const slots = reader.word();
                for (let i = 0; i < slots; i++) {
                    if (reader.reference()) throw new RangeError('Unsupported body face reference.');
                }
                archive.next++;
                archive.body(reader);
            }
            let stateCount = reader.uint();
            if (!stateCount) stateCount = reader.uint(); // extended body name record
            const part = archive.states(reader, stateCount);
            for (let i = partStart; i < end; i++) tables[i].appearance ??= part ?? fallback;
            partStart = end;
            if (next) {
                component = enterPart(archive, bytes, instances, head.instance, next.instance,
                    next.start, view.getUint16(next.start - 18, true));
            }
        }
        begin = end;
    }
    return true;
}

export function assignAppearances(bytes, tables, instances) {
    if (!tables.length) return false;
    const start = classPayload(bytes, 'moVisualProperties_c', 0, tables[0].start);
    if (start < 0) return false;
    let fallback, complete = false;
    try {
        fallback = readAppearance(new ArchiveReader(bytes, start, tables[0].start));
        complete = readBodies(bytes, tables, instances, fallback);
    } catch (error) {
        // Unsupported optional metadata must not invalidate a valid mesh.
        if (!(error instanceof RangeError)) throw error;
    }
    for (const face of tables) face.appearance ??= fallback;
    return complete;
}

