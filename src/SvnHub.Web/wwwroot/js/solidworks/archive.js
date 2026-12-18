// Scalar, CString and object encodings used by the MFC archive in DisplayLists.
// See https://learn.microsoft.com/cpp/mfc/tn002-persistent-object-data-format
const utf16 = new TextDecoder('utf-16le');

export class ArchiveReader {
    constructor(bytes, offset = 0, end = bytes.length) {
        this.bytes = bytes;
        this.view = new DataView(bytes.buffer, bytes.byteOffset, end);
        this.offset = offset;
    }

    skip(length) {
        if (length > this.view.byteLength - this.offset) throw new RangeError('Truncated archive record.');
        this.offset += length;
    }

    byte() { return this.view.getUint8(this.offset++); }
    word() { this.offset += 2; return this.view.getUint16(this.offset - 2, true); }
    uint() { this.offset += 4; return this.view.getUint32(this.offset - 4, true); }
    float() { this.offset += 4; return this.view.getFloat32(this.offset - 4, true); }
    double() { this.offset += 8; return this.view.getFloat64(this.offset - 8, true); }

    hasString(offset = 0) {
        const at = this.offset + offset;
        return at + 3 <= this.view.byteLength && this.bytes[at] === 0xff &&
            this.bytes[at + 1] === 0xfe && this.bytes[at + 2] === 0xff;
    }

    string() {
        if (this.byte() !== 0xff || this.word() !== 0xfffe) throw new RangeError('Expected a Unicode CString.');
        let length = this.byte();
        if (length === 0xff) length = this.word();
        if (length === 0xffff) length = this.uint();
        if (length > 4096) throw new RangeError('Oversized display string.');
        const start = this.offset;
        this.skip(length * 2);
        return utf16.decode(this.bytes.subarray(start, this.offset));
    }

    expectClass(name) {
        const end = this.offset + 6 + name.length;
        if (end > this.view.byteLength || classPayload(this.bytes, name, this.offset, end) !== end)
            throw new RangeError('Missing class declaration for ' + name + '.');
        this.offset = end;
    }

    // Positive identifiers reference an existing object. Negative identifiers
    // introduce a new object of a previously declared class. Zero means null.
    reference() {
        const tag = this.word();
        if (tag === 0xffff) throw new RangeError('Unexpected class declaration.');
        if (tag !== 0x7fff) return tag & 0x8000 ? -(tag & 0x7fff) : tag;
        const extended = this.uint();
        return extended & 0x80000000 ? -(extended & 0x7fffffff) : extended;
    }
}

// Locate an actual schema-1 declaration, including its byte count, within
// a bounded section. Strings in a file path or material name cannot match.
export function classPayload(bytes, name, start, end) {
    const size = name.length + 6;
    for (let i = start; i + size <= end; i++) {
        if (bytes[i] !== 255 || bytes[i + 1] !== 255 || bytes[i + 2] !== 1 || bytes[i + 3] !== 0 ||
            bytes[i + 4] !== name.length || bytes[i + 5] !== 0) continue;
        let j = 0;
        while (j < name.length && bytes[i + 6 + j] === name.charCodeAt(j)) j++;
        if (j === name.length) return i + size;
    }
    return -1;
}
