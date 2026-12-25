// Tests the player's reader of picture subtitles (PGS of Blu-rays, VobSub of DVDs).
//
//   node --test tests/js/*.test.mjs
//
// The tests write a PGS file of their own, read it back and compare the pictures. Where ffmpeg is
// installed they also let ffmpeg draw the same subtitles over a black and over a white picture and
// compare the reader's pictures with those, and have ffmpeg turn the subtitles into the DVD kind.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { cueAt, parsePgs, parseVobSub } from '../../src/Neox.Server/wwwroot/js/picture-subtitles.js';

// ---- What a browser gives the reader ---------------------------------------------------------

globalThis.ImageData ??= class {
    constructor(width, height) {
        this.width = width;
        this.height = height;
        this.data = new Uint8ClampedArray(width * height * 4);
    }
};

class Canvas {
    constructor(width, height) {
        this.width = width;
        this.height = height;
        this.data = new Uint8ClampedArray(width * height * 4);
    }

    putImageData(image, left, top, fromX = 0, fromY = 0, wide = image.width, high = image.height) {
        for (let y = Math.max(fromY, 0); y < Math.min(fromY + high, image.height); y++) {
            for (let x = Math.max(fromX, 0); x < Math.min(fromX + wide, image.width); x++) {
                if (left + x < 0 || left + x >= this.width || top + y < 0 || top + y >= this.height)
                    continue;
                const from = (y * image.width + x) * 4;
                this.data.set(image.data.subarray(from, from + 4), ((top + y) * this.width + left + x) * 4);
            }
        }
    }

    // The canvas as it looks over a grey level: three bytes for each pixel.
    over(level) {
        const result = new Uint8Array(this.width * this.height * 3);
        for (let i = 0; i < this.width * this.height; i++) {
            const alpha = this.data[i * 4 + 3];
            for (let c = 0; c < 3; c++)
                result[i * 3 + c] = Math.round((this.data[i * 4 + c] * alpha + level * (255 - alpha)) / 255);
        }
        return result;
    }
}

function drawn(subtitles, time) {
    const canvas = new Canvas(subtitles.width, subtitles.height);
    cueAt(subtitles.cues, time)?.draw(canvas);
    return canvas;
}

// ---- A writer of PGS files -------------------------------------------------------------------

const EPOCH_START = 0x80, NORMAL = 0x00;

function segment(time, type, payload) {
    const header = Buffer.alloc(13);
    header.write('PG', 0, 'latin1');
    header.writeUInt32BE(Math.round(time * 90000), 2);
    header.writeUInt8(type, 10);
    header.writeUInt16BE(payload.length, 11);
    return Buffer.concat([header, payload]);
}

function runLengths(picture) {
    const out = [];
    for (let y = 0; y < picture.height; y++) {
        const row = picture.pixels.subarray(y * picture.width, (y + 1) * picture.width);
        for (let x = 0; x < row.length;) {
            let count = 1;
            while (x + count < row.length && row[x + count] === row[x] && count < 16383)
                count++;
            const colour = row[x];
            if (colour === 0)
                out.push(...(count < 64 ? [0, count] : [0, 0x40 | count >> 8, count & 255]));
            else if (count < 3)
                out.push(...Array(count).fill(colour));
            else
                out.push(...(count < 64 ? [0, 0x80 | count, colour] : [0, 0xc0 | count >> 8, count & 255, colour]));
            x += count;
        }
        out.push(0, 0);
    }
    return Buffer.from(out);
}

// One display set: what comes on the screen at a time. objects: [{ id, picture, x, y, crop, send }].
function displaySet(time, { width, height, state = NORMAL, palette = null, paletteId = 0, objects = [] }) {
    const composition = Buffer.alloc(11 + objects.reduce((sum, o) => sum + (o.crop ? 16 : 8), 0));
    composition.writeUInt16BE(width, 0);
    composition.writeUInt16BE(height, 2);
    composition.writeUInt8(0x10, 4);
    composition.writeUInt8(state, 7);
    composition.writeUInt8(palette && !objects.some(o => o.send !== false) && objects.length ? 0x80 : 0, 8);
    composition.writeUInt8(paletteId, 9);
    composition.writeUInt8(objects.length, 10);
    let at = 11;
    objects.forEach((object, window) => {
        composition.writeUInt16BE(object.id, at);
        composition.writeUInt8(window, at + 2);
        composition.writeUInt8(object.crop ? 0x80 : 0, at + 3);
        composition.writeUInt16BE(object.x, at + 4);
        composition.writeUInt16BE(object.y, at + 6);
        at += 8;
        if (object.crop) {
            [object.crop.x, object.crop.y, object.crop.width, object.crop.height].forEach((value, i) => composition.writeUInt16BE(value, at + i * 2));
            at += 8;
        }
    });
    const segments = [segment(time, 0x16, composition)];

    const windows = Buffer.alloc(1 + objects.length * 9);
    windows.writeUInt8(objects.length, 0);
    objects.forEach((object, window) => {
        windows.writeUInt8(window, 1 + window * 9);
        [object.x, object.y, object.crop?.width ?? object.picture.width, object.crop?.height ?? object.picture.height]
            .forEach((value, i) => windows.writeUInt16BE(value, 2 + window * 9 + i * 2));
    });
    segments.push(segment(time, 0x17, windows));

    if (palette)
        segments.push(segment(time, 0x14, Buffer.from([paletteId, 0, ...palette.flatMap(([id, y, cr, cb, alpha]) => [id, y, cr, cb, alpha])])));

    for (const object of objects.filter(o => o.send !== false)) {
        const data = runLengths(object.picture);
        // A segment holds at most 65535 bytes, so the data of a large object goes on in further segments.
        for (let from = 0, first = true; first || from < data.length; first = false) {
            const room = first ? 65535 - 11 : 65535 - 4;
            const part = data.subarray(from, from + room);
            from += part.length;
            const head = Buffer.alloc(first ? 11 : 4);
            head.writeUInt16BE(object.id, 0);
            head.writeUInt8((first ? 0x80 : 0) | (from >= data.length ? 0x40 : 0), 3);
            if (first) {
                head.writeUIntBE(data.length + 4, 4, 3);
                head.writeUInt16BE(object.picture.width, 7);
                head.writeUInt16BE(object.picture.height, 9);
            }
            segments.push(segment(time, 0x15, Buffer.concat([head, part])));
        }
    }
    segments.push(segment(time, 0x80, Buffer.alloc(0)));
    return Buffer.concat(segments);
}

// ---- Pictures to put in the files ------------------------------------------------------------

// A box with a border, stripes and single dots: long runs, short runs and pixels on their own.
function boxPicture(width, height) {
    const pixels = new Uint8Array(width * height);
    for (let y = 0; y < height; y++) {
        for (let x = 0; x < width; x++) {
            const edge = Math.min(x, y, width - 1 - x, height - 1 - y);
            pixels[y * width + x] = edge < 2 ? 0 : edge < 6 ? 2 : (x + y) % 23 < 4 ? 3 : (x * 7 + y * 13) % 97 === 0 ? 4 : x % 150 > 140 ? 0 : 1;
        }
    }
    return { width, height, pixels };
}

// Every pixel is another colour than its neighbour, which makes the data as long as it can get.
function noisePicture(width, height) {
    const pixels = new Uint8Array(width * height);
    let seed = 12345;
    for (let i = 0; i < pixels.length; i++) {
        seed = (seed * 1103515245 + 12345) >>> 0;
        pixels[i] = 1 + (seed >>> 16) % 7;
    }
    return { width, height, pixels };
}

// Colours as discs store them: number, Y, Cr, Cb, alpha.
const COLOURS = [[1, 235, 128, 128, 255], [2, 16, 128, 128, 255], [3, 210, 146, 16, 128], [4, 170, 16, 166, 200], [5, 81, 240, 90, 64], [6, 145, 34, 54, 255], [7, 41, 110, 240, 30]];
const CHANGED = [[1, 81, 240, 90, 100], [3, 210, 146, 16, 255]];

const box = boxPicture(600, 120), small = boxPicture(300, 80), noise = noisePicture(500, 300);
const HD = { width: 1920, height: 1080 };
// Each file starts with an empty screen at time zero, because ffmpeg counts the times of a file from its first entry.
const hdFile = Buffer.concat([
    displaySet(0, HD),
    displaySet(1, { ...HD, state: EPOCH_START, palette: COLOURS, objects: [{ id: 0, picture: box, x: 660, y: 900 }] }),
    displaySet(2, { ...HD, palette: CHANGED, objects: [{ id: 0, picture: box, x: 660, y: 900, send: false }] }), // Only the colours change.
    displaySet(3, HD),
    displaySet(4, { ...HD, state: EPOCH_START, paletteId: 1, palette: COLOURS, objects: [{ id: 0, picture: small, x: 100, y: 100 }, { id: 1, picture: noise, x: 1300, y: 700 }] }),
    displaySet(5.5, HD),
    displaySet(6, { ...HD, state: EPOCH_START, palette: COLOURS, objects: [{ id: 0, picture: box, x: 200, y: 500, crop: { x: 100, y: 20, width: 300, height: 60 } }] }),
    displaySet(7, HD),
]);

// Three colours and see-through, which is all that a DVD subtitle can hold.
const SD = { width: 720, height: 576 };
const plain = picture => ({ ...picture, pixels: picture.pixels.map(colour => colour > 3 ? 1 : colour) });
const sdFile = Buffer.concat([
    displaySet(0, SD),
    displaySet(1, { ...SD, state: EPOCH_START, palette: COLOURS.slice(0, 3), objects: [{ id: 0, picture: plain(boxPicture(400, 60)), x: 160, y: 480 }] }),
    displaySet(2.5, SD),
    displaySet(3, { ...SD, state: EPOCH_START, palette: COLOURS.slice(0, 3), objects: [{ id: 0, picture: plain(boxPicture(301, 41)), x: 100, y: 40 }] }),
    displaySet(4.5, SD),
]);

// ---- Tests without ffmpeg --------------------------------------------------------------------

// The alpha of each pixel that the canvas should hold, from the pictures that went into the file.
function expectAlpha(canvas, picture, left, top, alphaOf, crop = { x: 0, y: 0, width: picture.width, height: picture.height }) {
    for (let y = 0; y < canvas.height; y++) {
        for (let x = 0; x < canvas.width; x++) {
            const px = x - left + crop.x, py = y - top + crop.y;
            const inside = px >= crop.x && px < crop.x + crop.width && py >= crop.y && py < crop.y + crop.height;
            const wanted = inside ? alphaOf[picture.pixels[py * picture.width + px]] ?? 0 : 0;
            if (canvas.data[(y * canvas.width + x) * 4 + 3] !== wanted)
                assert.fail(`The pixel at ${x},${y} has alpha ${canvas.data[(y * canvas.width + x) * 4 + 3]}, not ${wanted}.`);
        }
    }
}

const alphaOf = colours => Object.fromEntries(colours.map(([id, , , , alpha]) => [id, alpha]));

test('PGS: the cues come on and go off at the times in the file', () => {
    const subtitles = parsePgs(hdFile.buffer.slice(hdFile.byteOffset, hdFile.byteOffset + hdFile.length));
    assert.deepEqual([subtitles.width, subtitles.height], [1920, 1080]);
    assert.deepEqual(subtitles.cues.map(cue => [cue.start, cue.end]), [[1, 2], [2, 3], [4, 5.5], [6, 7]]);
    assert.equal(cueAt(subtitles.cues, 0.5), null);
    assert.equal(cueAt(subtitles.cues, 1), subtitles.cues[0]);
    assert.equal(cueAt(subtitles.cues, 2.99), subtitles.cues[1]);
    assert.equal(cueAt(subtitles.cues, 3), null);
    assert.equal(cueAt(subtitles.cues, 99), null);
});

test('PGS: every pixel is where the file puts it', () => {
    const subtitles = parsePgs(hdFile.buffer.slice(hdFile.byteOffset, hdFile.byteOffset + hdFile.length));
    expectAlpha(drawn(subtitles, 1.5), box, 660, 900, alphaOf(COLOURS));
    // The colours of white and black, which have the same values in every colour system.
    const first = drawn(subtitles, 1.5);
    const at = (x, y) => [...first.data.subarray(((900 + y) * 1920 + 660 + x) * 4, ((900 + y) * 1920 + 660 + x) * 4 + 4)];
    assert.deepEqual(at(3, 3), [0, 0, 0, 255]);
    assert.deepEqual(at(10, 8), [255, 255, 255, 255]);
});

test('PGS: a change of colours alone keeps the picture', () => {
    const subtitles = parsePgs(hdFile.buffer.slice(hdFile.byteOffset, hdFile.byteOffset + hdFile.length));
    expectAlpha(drawn(subtitles, 2.5), box, 660, 900, { ...alphaOf(COLOURS), ...alphaOf(CHANGED) });
    expectAlpha(drawn(subtitles, 1.5), box, 660, 900, alphaOf(COLOURS)); // The earlier cue keeps its own colours.
});

test('PGS: an object that is sent in several segments is whole', () => {
    const subtitles = parsePgs(hdFile.buffer.slice(hdFile.byteOffset, hdFile.byteOffset + hdFile.length));
    const canvas = drawn(subtitles, 4.75);
    const colours = alphaOf(COLOURS);
    for (let y = 0; y < noise.height; y++) {
        for (let x = 0; x < noise.width; x++)
            assert.equal(canvas.data[((700 + y) * 1920 + 1300 + x) * 4 + 3], colours[noise.pixels[y * noise.width + x]]);
    }
});

test('PGS: of a cropped object only the cropped part shows, at the place of the object', () => {
    const subtitles = parsePgs(hdFile.buffer.slice(hdFile.byteOffset, hdFile.byteOffset + hdFile.length));
    expectAlpha(drawn(subtitles, 6.5), box, 200, 500, alphaOf(COLOURS), { x: 100, y: 20, width: 300, height: 60 });
});

test('A file that is cut off or is something else gives no cues and no error', () => {
    const whole = hdFile.buffer.slice(hdFile.byteOffset, hdFile.byteOffset + hdFile.length);
    for (const length of [0, 5, 13, 40, 1000, 70000])
        parsePgs(whole.slice(0, length)).cues.forEach(cue => cue.draw(new Canvas(1920, 1080)));
    const noiseBytes = Uint8Array.from({ length: 5000 }, (_, i) => (i * 7919) % 256).buffer;
    assert.equal(parsePgs(noiseBytes).cues.length, 0);
    assert.equal(parseVobSub(noiseBytes).cues.length, 0);
    assert.equal(parseVobSub(whole).cues.length, 0);
    assert.equal(parseVobSub(new ArrayBuffer(0)).cues.length, 0);
});

// ---- Tests against ffmpeg --------------------------------------------------------------------

const hasFfmpeg = spawnSync('ffmpeg', ['-version']).status === 0;
const withFfmpeg = { skip: hasFfmpeg ? false : 'ffmpeg is not installed' };

function ffmpeg(args) {
    const result = spawnSync('ffmpeg', ['-hide_banner', '-nostdin', '-loglevel', 'error', '-y', ...args], { maxBuffer: 1 << 30 });
    assert.equal(result.status, 0, result.stderr?.toString());
    return result.stdout;
}

// ffmpeg's drawing of a subtitle file over a grey level, at each of the times: three bytes for each pixel.
function reference(file, { width, height }, level, times, options = []) {
    const colour = level ? 'white' : 'black';
    const frames = times.map(time => `eq(n\\,${Math.round(time * 4)})`).join('+');
    const raw = ffmpeg([
        '-f', 'lavfi', '-i', `color=${colour}:size=${width}x${height}:rate=4:duration=9,format=rgb24`, ...options, '-i', file,
        '-filter_complex', `[0:v][1:s]overlay=format=rgb,select='${frames}'`, '-fps_mode', 'passthrough', '-pix_fmt', 'rgb24', '-f', 'rawvideo', '-',
    ]);
    assert.equal(raw.length, width * height * 3 * times.length);
    return times.map((_, i) => raw.subarray(i * width * height * 3, (i + 1) * width * height * 3));
}

function expectSame(mine, theirs, width, tolerance, what) {
    let worst = 0, differing = 0;
    for (let i = 0; i < mine.length; i++) {
        const difference = Math.abs(mine[i] - theirs[i]);
        if (difference > tolerance && differing++ === 0)
            what += `: first at pixel ${(i / 3 | 0) % width},${(i / 3 | 0) / width | 0} with ${mine[i]} against ${theirs[i]}`;
        worst = Math.max(worst, difference);
    }
    assert.equal(differing, 0, `${what} (${differing} values differ, the worst by ${worst})`);
}

test('PGS: the pictures are the ones ffmpeg draws', withFfmpeg, () => {
    const folder = mkdtempSync(join(tmpdir(), 'neox-subtitles-'));
    try {
        const file = join(folder, 'hd.sup');
        writeFileSync(file, hdFile);
        const subtitles = parsePgs(hdFile.buffer.slice(hdFile.byteOffset, hdFile.byteOffset + hdFile.length));
        const times = [0.5, 1.5, 2.5, 3.5, 4.75, 5.75]; // ffmpeg doesn't crop objects, so the cropped cue is left out.
        for (const level of [0, 255]) {
            reference(file, HD, level, times).forEach((theirs, i) =>
                expectSame(drawn(subtitles, times[i]).over(level), theirs, 1920, 3, `At ${times[i]} s over ${level ? 'white' : 'black'}`));
        }
    } finally {
        rmSync(folder, { recursive: true, force: true });
    }
});

test('VobSub: the pictures are the ones ffmpeg draws', withFfmpeg, () => {
    const folder = mkdtempSync(join(tmpdir(), 'neox-subtitles-'));
    try {
        // ffmpeg turns the PGS subtitles into the DVD kind and puts them in a Matroska file, as the chunker keeps them.
        const source = join(folder, 'sd.sup'), file = join(folder, 'sd.mks');
        writeFileSync(source, sdFile);
        ffmpeg(['-fix_sub_duration', '-i', source, '-c:s', 'dvdsub', '-f', 'matroska', file]);
        const data = readFileSync(file);
        const subtitles = parseVobSub(data.buffer.slice(data.byteOffset, data.byteOffset + data.length));
        assert.deepEqual([subtitles.width, subtitles.height], [720, 576]);
        assert.equal(subtitles.cues.length, 2);
        subtitles.cues.forEach((cue, i) => {
            assert.ok(Math.abs(cue.start - [1, 3][i]) < 0.05, `Cue ${i} starts at ${cue.start}`);
            assert.ok(Math.abs(cue.end - [2.5, 4.5][i]) < 0.05, `Cue ${i} ends at ${cue.end}`);
        });
        const times = [0.5, 1.75, 2.75, 3.75, 5];
        for (const level of [0, 255]) {
            reference(file, SD, level, times).forEach((theirs, i) =>
                expectSame(drawn(subtitles, times[i]).over(level), theirs, 720, 2, `At ${times[i]} s over ${level ? 'white' : 'black'}`));
        }
        // The pictures are not empty: solid text, and a stripe that lets half of the video through.
        const first = drawn(subtitles, 1.75);
        assert.equal(first.data[((480 + 30) * 720 + 160 + 210) * 4 + 3], 255);
        assert.equal(first.data[((480 + 30) * 720 + 160 + 200) * 4 + 3], 136);
    } finally {
        rmSync(folder, { recursive: true, force: true });
    }
});
