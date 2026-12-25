// Reads picture subtitles: the kind that Blu-ray discs (PGS) and DVDs (VobSub) carry. They are pictures
// of the text, so the player draws them over the video. The chunker keeps them exactly as they were.
//
// Both readers return { width, height, cues }: the size of the frame that the pictures are placed in,
// and the cues in the order they show. A cue is { start, end, draw(context) }, with times in seconds
// from the start of the source. draw paints the cue on a 2D canvas of the frame's size.

const LARGEST_SIDE = 4096; // No disc has pictures larger than this. It keeps a broken file from asking for a huge one.

// The cue to show at a time, or null. Only one picture cue shows at a time.
export function cueAt(cues, time) {
    let low = 0, high = cues.length;
    while (low < high) {
        const middle = (low + high) >> 1;
        if (cues[middle].start <= time)
            low = middle + 1;
        else
            high = middle;
    }
    const cue = cues[low - 1];
    return cue && time < cue.end ? cue : null;
}

// A cue that nothing ends is taken off when the next one comes, or after ten seconds.
function close(cues) {
    cues.forEach((cue, i) => {
        if (cue.end === null || cue.end <= cue.start)
            cue.end = Math.min(cues[i + 1]?.start ?? Infinity, cue.start + 10);
    });
    return cues;
}

// ---- PGS, from a .sup file --------------------------------------------------------------------

const PALETTE = 0x14, OBJECT = 0x15, COMPOSITION = 0x16, END = 0x80;

// Discs store colours as limited-range YCbCr: BT.709 for HD frames and BT.601 for smaller ones.
function rgb(y, cb, cr, hd) {
    const l = 1.164 * (y - 16), u = cb - 128, v = cr - 128;
    return hd
        ? [l + 1.793 * v, l - 0.213 * u - 0.533 * v, l + 2.112 * u]
        : [l + 1.596 * v, l - 0.392 * u - 0.813 * v, l + 2.017 * u];
}

export function parsePgs(buffer) {
    const bytes = new Uint8Array(buffer);
    const view = new DataView(buffer);
    const cues = [];
    let palettes = new Map(), objects = new Map();
    let screen = null; // What the display set that is being read puts on the screen.
    let building = null; // The object whose data is still coming in.
    let width = 0, height = 0;

    for (let pos = 0; pos + 13 <= bytes.length;) {
        if (bytes[pos] !== 0x50 || bytes[pos + 1] !== 0x47)
            break; // Not a segment. Nothing after it can be trusted.
        const time = view.getUint32(pos + 2) / 90000;
        const type = bytes[pos + 10];
        const start = pos + 13, end = start + view.getUint16(pos + 11);
        if (end > bytes.length)
            break;
        pos = end;

        if (type === COMPOSITION && end - start >= 11) {
            width = view.getUint16(start);
            height = view.getUint16(start + 2);
            if (bytes[start + 7] >> 6) {
                // A new start: everything that is shown from here on is sent again.
                palettes = new Map();
                objects = new Map();
            }
            const items = [];
            for (let i = 0, at = start + 11; i < bytes[start + 10] && at + 8 <= end; i++) {
                const item = { id: view.getUint16(at), x: view.getUint16(at + 4), y: view.getUint16(at + 6), crop: null };
                const cropped = bytes[at + 3] & 0x80;
                at += 8;
                if (cropped && at + 8 <= end) {
                    item.crop = { x: view.getUint16(at), y: view.getUint16(at + 2), width: view.getUint16(at + 4), height: view.getUint16(at + 6) };
                    at += 8;
                }
                items.push(item);
            }
            screen = { time, palette: bytes[start + 9], items };
        } else if (type === PALETTE && end - start >= 2) {
            // Only the colours that change are sent. Cues that are already made keep the colours they had.
            const palette = new Uint8ClampedArray(1024);
            palette.set(palettes.get(bytes[start]) ?? []);
            for (let at = start + 2; at + 5 <= end; at += 5)
                palette.set([...rgb(bytes[at + 1], bytes[at + 3], bytes[at + 2], height > 576 || !height), bytes[at + 4]], bytes[at] * 4);
            palettes.set(bytes[start], palette);
        } else if (type === OBJECT && end - start >= 4) {
            const id = view.getUint16(start);
            const flags = bytes[start + 3];
            if (flags & 0x80) {
                // The first part of an object says how large it is. A large object goes on in more segments.
                building = null;
                if (end - start >= 11) {
                    building = { id, width: view.getUint16(start + 7), height: view.getUint16(start + 9), parts: [bytes.subarray(start + 11, end)] };
                    objects.set(id, building);
                }
            } else if (building?.id === id) {
                building.parts.push(bytes.subarray(start + 4, end));
            }
        } else if (type === END && screen) {
            const last = cues.at(-1);
            if (last && last.end === null)
                last.end = screen.time;
            const palette = palettes.get(screen.palette);
            const shown = screen.items.map(item => ({ ...item, object: objects.get(item.id) })).filter(item => item.object && palette);
            if (shown.length)
                cues.push({ start: screen.time, end: null, draw: context => drawPgs(context, shown, palette) });
            screen = null;
            building = null;
        }
    }
    return { width, height, cues: close(cues) };
}

function drawPgs(context, items, palette) {
    for (const { object, x, y, crop } of items) {
        const image = pgsImage(object, palette);
        if (!image)
            continue;
        if (crop)
            context.putImageData(image, x - crop.x, y - crop.y, crop.x, crop.y, crop.width, crop.height);
        else
            context.putImageData(image, x, y);
    }
}

// The pixels of an object are run-length coded, one palette number for each run.
function pgsImage({ width, height, parts }, palette) {
    if (!width || !height || width > LARGEST_SIDE || height > LARGEST_SIDE)
        return null;
    let data = parts[0];
    if (parts.length > 1) {
        data = new Uint8Array(parts.reduce((sum, part) => sum + part.length, 0));
        parts.reduce((at, part) => (data.set(part, at), at + part.length), 0);
    }
    const image = new ImageData(width, height);
    const pixels = new Uint32Array(image.data.buffer);
    const colours = new Uint32Array(palette.buffer);
    let x = 0, y = 0;
    for (let i = 0; i < data.length && y < height;) {
        let colour = data[i++], count = 1;
        if (!colour) {
            const flags = data[i++];
            if (!flags) {
                x = 0; // The end of a line.
                y++;
                continue;
            }
            count = flags & 0x3f;
            if (flags & 0x40)
                count = count << 8 | data[i++];
            if (flags & 0x80)
                colour = data[i++];
        }
        count = Math.min(count, width - x);
        pixels.fill(colours[colour], y * width + x, y * width + x + count);
        x += count;
    }
    return image;
}

// ---- VobSub, from a Matroska file -------------------------------------------------------------

const SEGMENT = 0x18538067, INFO = 0x1549a966, TIMESTAMP_SCALE = 0x2ad7b1, TRACKS = 0x1654ae6b, TRACK_ENTRY = 0xae,
    TRACK_NUMBER = 0xd7, CODEC_ID = 0x86, CODEC_PRIVATE = 0x63a2, CLUSTER = 0x1f43b675, TIMESTAMP = 0xe7,
    SIMPLE_BLOCK = 0xa3, BLOCK_GROUP = 0xa0, BLOCK = 0xa1, BLOCK_DURATION = 0x9b;

// Where a disc gives no colours, these stand in: background, text, outline, and the soft edge between them.
const PLAIN_COLOURS = [[0, 0, 0], [255, 255, 255], [0, 0, 0], [128, 128, 128]];

// The parts of a Matroska element, each as { id, start, end } of its content.
function* elements(view, start, end) {
    while (start + 2 <= end) {
        const idLength = Math.clz32(view.getUint8(start)) - 23;
        if (idLength > 4 || start + idLength >= end)
            return;
        let id = 0;
        for (let i = 0; i < idLength; i++)
            id = id * 256 + view.getUint8(start + i);
        let pos = start + idLength;

        const first = view.getUint8(pos);
        const sizeLength = Math.clz32(first) - 23;
        if (sizeLength > 8 || pos + sizeLength > end)
            return;
        let size = first & (0xff >> sizeLength);
        let unknown = size === (0xff >> sizeLength);
        for (let i = 1; i < sizeLength; i++) {
            const byte = view.getUint8(pos + i);
            size = size * 256 + byte;
            unknown &&= byte === 0xff;
        }
        pos += sizeLength;
        const stop = unknown ? end : Math.min(pos + size, end); // A size of all ones says "until the end".
        yield { id, start: pos, end: stop };
        start = stop;
    }
}

export function parseVobSub(buffer) {
    const bytes = new Uint8Array(buffer);
    const view = new DataView(buffer);
    const parts = element => elements(view, element.start, element.end);
    const number = element => {
        let value = 0;
        for (let i = element.start; i < element.end; i++)
            value = value * 256 + bytes[i];
        return value;
    };
    const text = element => new TextDecoder().decode(bytes.subarray(element.start, element.end));

    let tick = 1000000; // Nanoseconds in one unit of the file's times.
    let track = null;
    const packets = [];
    const addBlock = (block, clusterTime, duration) => {
        // A block is its track's number, its time after the cluster's, a byte of flags, and then the packet.
        const length = Math.clz32(bytes[block.start]) - 23;
        let at = block.start + length;
        if (length > 4 || at + 3 > block.end || bytes[at + 2] & 0x06)
            return;
        let trackNumber = bytes[block.start] & (0xff >> length);
        for (let i = 1; i < length; i++)
            trackNumber = trackNumber * 256 + bytes[block.start + i];
        packets.push({
            track: trackNumber,
            time: (clusterTime + view.getInt16(at)) * tick / 1e9,
            duration: duration === null ? null : duration * tick / 1e9,
            data: bytes.subarray(at + 3, block.end),
        });
    };

    for (const top of elements(view, 0, bytes.length)) {
        if (top.id !== SEGMENT)
            continue;
        for (const part of parts(top)) {
            if (part.id === INFO) {
                for (const field of parts(part)) {
                    if (field.id === TIMESTAMP_SCALE)
                        tick = number(field);
                }
            } else if (part.id === TRACKS) {
                for (const entry of parts(part)) {
                    if (entry.id !== TRACK_ENTRY)
                        continue;
                    const found = { number: 0, codec: '', header: '' };
                    for (const field of parts(entry)) {
                        if (field.id === TRACK_NUMBER)
                            found.number = number(field);
                        else if (field.id === CODEC_ID)
                            found.codec = text(field).replace(/\0+$/, '');
                        else if (field.id === CODEC_PRIVATE)
                            found.header = text(field);
                    }
                    if (found.codec === 'S_VOBSUB')
                        track ??= found;
                }
            } else if (part.id === CLUSTER) {
                let clusterTime = 0;
                for (const item of parts(part)) {
                    if (item.id === TIMESTAMP) {
                        clusterTime = number(item);
                    } else if (item.id === SIMPLE_BLOCK) {
                        addBlock(item, clusterTime, null);
                    } else if (item.id === BLOCK_GROUP) {
                        let block = null, duration = null;
                        for (const field of parts(item)) {
                            if (field.id === BLOCK)
                                block = field;
                            else if (field.id === BLOCK_DURATION)
                                duration = number(field);
                        }
                        if (block)
                            addBlock(block, clusterTime, duration);
                    }
                }
            }
        }
    }
    if (!track)
        return { width: 0, height: 0, cues: [] };

    // The track's header is the text of a VobSub .idx file. It gives the frame's size and the disc's sixteen colours.
    const size = /^\s*size:\s*(\d+)\s*x\s*(\d+)/mi.exec(track.header);
    const colours = /^\s*palette:\s*(.+)$/mi.exec(track.header)?.[1].split(',').map(colour => parseInt(colour, 16));
    const palette = colours?.length >= 16 && colours.every(Number.isFinite)
        ? colours.map(colour => [colour >> 16 & 255, colour >> 8 & 255, colour & 255])
        : null;

    const cues = [];
    let lowest = 0;
    for (const packet of packets) {
        const cue = packet.track === track.number ? vobSubCue(packet, palette) : null;
        if (cue) {
            cues.push(cue);
            lowest = Math.max(lowest, cue.bottom);
        }
    }
    cues.sort((a, b) => a.start - b.start);
    return {
        width: size ? +size[1] : 720,
        height: size ? +size[2] : lowest > 480 ? 576 : 480,
        cues: close(cues),
    };
}

// A packet holds one picture, and a list of commands that say where and when it shows and in which colours.
function vobSubCue({ time, duration, data }, palette) {
    if (data.length < 10)
        return null;
    const view = new DataView(data.buffer, data.byteOffset, data.byteLength);
    if (view.getUint16(0) === 0)
        return null; // The packets of HD DVD are laid out another way. Nothing makes those any more.
    const four = at => [data[at + 1] & 15, data[at + 1] >> 4, data[at] & 15, data[at] >> 4];

    let colours = [0, 0, 0, 0], alpha = [0, 0, 0, 0];
    let area = null, fields = null, start = null, stop = null, look = null;
    for (let at = view.getUint16(2), rounds = 0; at > 0 && at + 4 <= data.length && rounds < 64; rounds++) {
        const date = view.getUint16(at) * 1024 / 90000;
        const next = view.getUint16(at + 2);
        let shows = false;
        commands: for (let pos = at + 4; pos < data.length;) {
            const command = data[pos++];
            const left = data.length - pos;
            switch (command) {
                case 0x00: // Show, also when subtitles are off: a menu or a forced subtitle.
                case 0x01:
                    start ??= date;
                    shows = true;
                    break;
                case 0x02:
                    stop ??= date;
                    break;
                case 0x03:
                    if (left < 2) break commands;
                    colours = four(pos);
                    pos += 2;
                    break;
                case 0x04:
                    if (left < 2) break commands;
                    alpha = four(pos);
                    pos += 2;
                    break;
                case 0x05:
                    if (left < 6) break commands;
                    area = {
                        x1: data[pos] << 4 | data[pos + 1] >> 4, x2: (data[pos + 1] & 15) << 8 | data[pos + 2],
                        y1: data[pos + 3] << 4 | data[pos + 4] >> 4, y2: (data[pos + 4] & 15) << 8 | data[pos + 5],
                    };
                    pos += 6;
                    break;
                case 0x06:
                    if (left < 4) break commands;
                    fields = [view.getUint16(pos), view.getUint16(pos + 2)];
                    pos += 4;
                    break;
                case 0x07: // Colours that change inside the picture. They are left out.
                    if (left < 2 || view.getUint16(pos) < 2) break commands;
                    pos += view.getUint16(pos);
                    break;
                default: // 0xFF ends the list.
                    break commands;
            }
        }
        // The colours count as they are when the picture comes on.
        if (shows || (!look && area && fields))
            look = { colours, alpha };
        if (next <= at)
            break;
        at = next;
    }
    if (!area || !fields || !look)
        return null;
    const width = area.x2 - area.x1 + 1, height = area.y2 - area.y1 + 1;
    if (width <= 0 || height <= 1 || width > LARGEST_SIDE || height > LARGEST_SIDE || fields.some(field => field >= data.length))
        return null;

    const shade = new Uint32Array(new Uint8Array(look.colours.flatMap((colour, value) =>
        [...(palette ? palette[colour] : PLAIN_COLOURS[value]), look.alpha[value] * 17])).buffer);
    return {
        start: time + (start ?? 0),
        end: stop !== null ? time + stop : duration !== null ? time + duration : null,
        bottom: area.y2 + 1,
        draw(context) {
            const image = new ImageData(width, height);
            const pixels = new Uint32Array(image.data.buffer);
            vobSubField(data, fields[0], pixels, width, height, 0, shade);
            vobSubField(data, fields[1], pixels, width, height, 1, shade);
            context.putImageData(image, area.x1, area.y1);
        },
    };
}

// The picture is stored as two fields: the even lines and the odd lines. Each run is one to four half bytes:
// how many pixels, and which of the four colours. A run without a count goes on to the end of the line.
function vobSubField(data, from, pixels, width, height, firstLine, shade) {
    let at = from * 2; // Counted in half bytes.
    const half = () => {
        const byte = data[at >> 1] ?? 0;
        return at++ & 1 ? byte & 15 : byte >> 4;
    };
    for (let y = firstLine; y < height; y += 2) {
        for (let x = 0; x < width;) {
            if (at >> 1 >= data.length)
                return;
            let code = half();
            for (let limit = 4; code < limit && limit <= 0x40; limit <<= 2)
                code = code << 4 | half();
            const count = code < 4 ? width - x : Math.min(code >> 2, width - x);
            pixels.fill(shade[code & 3], y * width + x, y * width + x + count);
            x += count;
        }
        at = (at + 1) & ~1; // A line ends on a whole byte.
    }
}
