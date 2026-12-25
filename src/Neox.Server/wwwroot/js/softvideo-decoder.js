// Reads fMP4 chunks and decodes their video with softdec.wasm (FFmpeg's decoders compiled to WebAssembly).
// Used for video that browsers can't decode themselves. Runs in a worker.

const CODECS = { mpeg1video: 1, mpeg2video: 2, vc1: 3 };
const PADDING = 64;

export const canDecode = codecName => codecName in CODECS;

function* boxes(view, start, end) {
    while (start + 8 <= end) {
        let size = view.getUint32(start);
        let header = 8;
        if (size === 1) {
            size = Number(view.getBigUint64(start + 8));
            header = 16;
        } else if (size === 0) {
            size = end - start;
        }
        if (size < header || start + size > end)
            return;
        const type = String.fromCharCode(view.getUint8(start + 4), view.getUint8(start + 5), view.getUint8(start + 6), view.getUint8(start + 7));
        yield { type, start, bodyStart: start + header, end: start + size };
        start += size;
    }
}

function find(view, parent, ...path) {
    let box = parent;
    for (const type of path) {
        box = [...boxes(view, box.bodyStart, box.end)].find(b => b.type === type);
        if (!box)
            return null;
    }
    return box;
}

// The decoder's set-up data, from the "decoder specific info" of an MPEG-4 elementary stream descriptor.
function esdsConfig(bytes, view, box) {
    let pos = box.bodyStart + 4;
    while (pos + 2 < box.end) {
        const tag = bytes[pos++];
        let size = 0;
        for (let i = 0; i < 4; i++) {
            const b = bytes[pos++];
            size = size << 7 | b & 0x7f;
            if (!(b & 0x80))
                break;
        }
        if (tag === 3)
            pos += 3; // Id and flags, then the nested descriptors.
        else if (tag === 4)
            pos += 13;
        else if (tag === 5)
            return bytes.slice(pos, Math.min(pos + size, box.end));
        else
            pos += size;
    }
    return new Uint8Array(0);
}

// Reads what the decoder needs from the init file of a track.
export function parseInit(buffer) {
    const bytes = new Uint8Array(buffer);
    const view = new DataView(buffer);
    const top = { bodyStart: 0, end: bytes.length };
    const mdia = find(view, top, 'moov', 'trak', 'mdia');
    const mdhd = mdia && find(view, mdia, 'mdhd');
    const stsd = mdia && find(view, mdia, 'minf', 'stbl', 'stsd');
    if (!mdhd || !stsd)
        throw new Error('The init file has no track.');
    const timescale = view.getUint32(mdhd.bodyStart + (view.getUint8(mdhd.bodyStart) === 1 ? 20 : 12));

    const entry = [...boxes(view, stsd.bodyStart + 8, stsd.end)][0];
    const width = view.getUint16(entry.bodyStart + 24);
    const height = view.getUint16(entry.bodyStart + 26);
    const config = { bodyStart: entry.bodyStart + 78, end: entry.end };
    let extradata = new Uint8Array(0);
    const esds = find(view, config, 'esds');
    const dvc1 = find(view, config, 'dvc1');
    if (esds)
        extradata = esdsConfig(bytes, view, esds);
    else if (dvc1)
        extradata = bytes.slice(dvc1.bodyStart + 7, dvc1.end); // The sequence header follows seven bytes of profile data.

    const trex = find(view, top, 'moov', 'mvex', 'trex');
    const defaults = trex
        ? { duration: view.getUint32(trex.bodyStart + 12), size: view.getUint32(trex.bodyStart + 16), flags: view.getUint32(trex.bodyStart + 20) }
        : { duration: 0, size: 0, flags: 0 };
    return { timescale, width, height, extradata, defaults };
}

// Lists the coded pictures of a chunk, in decoding order. Times are in seconds.
export function parseSegment(buffer, init) {
    const view = new DataView(buffer);
    const samples = [];
    for (const moof of boxes(view, 0, buffer.byteLength)) {
        if (moof.type !== 'moof')
            continue;
        for (const traf of boxes(view, moof.bodyStart, moof.end)) {
            if (traf.type !== 'traf')
                continue;
            const defaults = { ...init.defaults };
            let base = moof.start;
            let time = 0;
            let next = null;
            for (const box of boxes(view, traf.bodyStart, traf.end)) {
                let pos = box.bodyStart + 4;
                const version = view.getUint8(box.bodyStart);
                const flags = view.getUint32(box.bodyStart) & 0xffffff;
                if (box.type === 'tfhd') {
                    pos += 4;
                    if (flags & 0x1) { base = Number(view.getBigUint64(pos)); pos += 8; }
                    if (flags & 0x2) pos += 4;
                    if (flags & 0x8) { defaults.duration = view.getUint32(pos); pos += 4; }
                    if (flags & 0x10) { defaults.size = view.getUint32(pos); pos += 4; }
                    if (flags & 0x20) defaults.flags = view.getUint32(pos);
                } else if (box.type === 'tfdt') {
                    time = version === 1 ? Number(view.getBigUint64(pos)) : view.getUint32(pos);
                } else if (box.type === 'trun') {
                    const count = view.getUint32(pos);
                    pos += 4;
                    let offset = next ?? base;
                    if (flags & 0x1) { offset = base + view.getInt32(pos); pos += 4; }
                    let firstFlags = null;
                    if (flags & 0x4) { firstFlags = view.getUint32(pos); pos += 4; }
                    for (let i = 0; i < count; i++) {
                        let duration = defaults.duration, size = defaults.size, sampleFlags = defaults.flags, shift = 0;
                        if (flags & 0x100) { duration = view.getUint32(pos); pos += 4; }
                        if (flags & 0x200) { size = view.getUint32(pos); pos += 4; }
                        if (flags & 0x400) { sampleFlags = view.getUint32(pos); pos += 4; }
                        else if (i === 0 && firstFlags !== null) sampleFlags = firstFlags;
                        if (flags & 0x800) { shift = version === 0 ? view.getUint32(pos) : view.getInt32(pos); pos += 4; }
                        if (offset + size > buffer.byteLength)
                            throw new Error('The chunk is cut short.');
                        samples.push({
                            offset, size,
                            dts: time / init.timescale,
                            pts: (time + shift) / init.timescale,
                            duration: duration / init.timescale,
                            key: !(sampleFlags & 0x10000),
                        });
                        offset += size;
                        time += duration;
                    }
                    next = offset;
                }
            }
        }
    }
    return samples;
}

// The few system calls that the module asks for. It only uses them to print messages, which are off.
const SYSTEM = memory => ({
    fd_write(fd, iov, count, written) {
        const view = new DataView(memory().buffer);
        let total = 0;
        for (let i = 0; i < count; i++)
            total += view.getUint32(iov + i * 8 + 4, true);
        view.setUint32(written, total, true);
        return 0;
    },
    clock_time_get(id, precision, result) {
        new DataView(memory().buffer).setBigUint64(result, BigInt(Math.round(performance.now() * 1e6)), true);
        return 0;
    },
    proc_exit(code) {
        throw new Error(`The decoder stopped with code ${code}.`);
    },
    environ_sizes_get(count, size) {
        const view = new DataView(memory().buffer);
        view.setUint32(count, 0, true);
        view.setUint32(size, 0, true);
        return 0;
    },
    fd_read(fd, iov, count, read) {
        new DataView(memory().buffer).setUint32(read, 0, true);
        return 0;
    },
    fd_fdstat_get: () => 8, // Not an open file.
    fd_seek: () => 70, // Can't seek.
});

export class Decoder {
    #wasm;
    #input = 0;
    #inputSize = 0;

    // module: a compiled WebAssembly.Module of softdec.wasm.
    static async create(module, codecName, init) {
        const decoder = new Decoder();
        const system = SYSTEM(() => decoder.#wasm.memory);
        const imports = {};
        for (const { module: from, name, kind } of WebAssembly.Module.imports(module)) {
            if (kind === 'function')
                (imports[from] ??= {})[name] = system[name] ?? (() => 0);
        }
        decoder.#wasm = (await WebAssembly.instantiate(module, imports)).exports;
        decoder.#wasm._initialize?.();

        const extra = decoder.#copyIn(init.extradata);
        if (decoder.#wasm.nx_open(CODECS[codecName], init.width, init.height, extra, init.extradata.length) !== 0)
            throw new Error(`The ${codecName} decoder could not be started.`);
        return decoder;
    }

    #copyIn(bytes) {
        if (bytes.length + PADDING > this.#inputSize) {
            if (this.#input)
                this.#wasm.nx_free(this.#input);
            this.#inputSize = (bytes.length + PADDING) * 2;
            this.#input = this.#wasm.nx_malloc(this.#inputSize);
            if (!this.#input)
                throw new Error('The decoder is out of memory.');
        }
        const memory = new Uint8Array(this.#wasm.memory.buffer);
        memory.set(bytes, this.#input);
        memory.fill(0, this.#input + bytes.length, this.#input + bytes.length + PADDING);
        return this.#input;
    }

    flush() {
        this.#wasm.nx_flush();
    }

    // Leaves out the pictures that no other picture needs. For when decoding can't keep up.
    set skipping(on) {
        this.#wasm.nx_skip(on ? 1 : 0);
    }

    // Decodes one coded picture, or with null finishes the stream. Yields the frames that come out.
    // A sample.pts that is not a number says that only the decoding time is known.
    *decode(bytes, sample) {
        for (let again = true; again;) {
            const result = bytes
                ? this.#wasm.nx_send(this.#copyIn(bytes), bytes.length, sample.pts, sample.dts, sample.key ? 1 : 0)
                : this.#wasm.nx_send(0, 0, 0, 0, 0);
            again = result === 1; // The decoder is full: take its frames, then offer the picture again.
            while (this.#wasm.nx_receive() === 1)
                yield this;
            // A picture that can't be decoded is skipped. The decoder recovers at the next keyframe.
        }
    }

    // The members below describe the frame that decode() yielded last.

    // In seconds. Not a number when the decoder can't tell, as for the last frames of such a stream.
    get time() {
        return this.#wasm.nx_frame_time();
    }

    // Copies the frame out: the three planes one after another, each with its full stride.
    copyFrame() {
        const info = what => this.#wasm.nx_frame_info(what);
        const width = info(0), height = info(1);
        const chromaWidth = -(-width >> info(2)), chromaHeight = -(-height >> info(3));
        const stride = this.#wasm.nx_frame_stride(0), chromaStride = this.#wasm.nx_frame_stride(1);
        const lumaSize = stride * height, chromaSize = chromaStride * chromaHeight;
        const memory = new Uint8Array(this.#wasm.memory.buffer);
        const data = new Uint8Array(lumaSize + 2 * chromaSize);
        const copy = (plane, size, at) => {
            const from = this.#wasm.nx_frame_plane(plane);
            data.set(memory.subarray(from, from + size), at);
        };
        copy(0, lumaSize, 0);
        copy(1, chromaSize, lumaSize);
        copy(2, chromaSize, lumaSize + chromaSize);
        return {
            time: this.time, width, height, chromaWidth, chromaHeight, stride, chromaStride,
            interlaced: info(4) === 1, colours: info(5), fullRange: info(6) === 1, data: data.buffer,
        };
    }
}
