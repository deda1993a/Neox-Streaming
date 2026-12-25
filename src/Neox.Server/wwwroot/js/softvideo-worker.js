// Fetches video chunks, decodes them a little ahead of the playhead and posts the frames to the page.
import { Decoder, parseInit, parseSegment } from './softvideo-decoder.js';

const AHEAD = 0.5; // Seconds of decoded frames to keep ready.
const ATTEMPTS = 5;

let setup = null;
let decoder = null;
let init = null;
let segments = [];
let decodeTimes = false;
let firstTime = null;
let generation = 0;
let playhead = 0;
let wake = null;
const chunks = new Map();

const channel = new MessageChannel();
let resume = null;
channel.port1.onmessage = () => resume?.();
// Lets waiting messages, such as a seek, be handled between two pictures.
const breathe = () => new Promise(resolve => {
    resume = resolve;
    channel.port2.postMessage(0);
});

self.onmessage = ({ data }) => {
    if (data.type === 'open') {
        setup = open(data);
        setup.catch(fail);
    } else if (data.type === 'seek') {
        generation = data.generation;
        playhead = data.time;
        wake?.();
        run(data).catch(error => {
            if (data.generation === generation)
                fail(error);
        });
    } else if (data.type === 'tick') {
        playhead = data.time;
        wake?.();
    }
};

function fail(error) {
    self.postMessage({ type: 'error', message: String(error?.message ?? error) });
}

async function fetchChunk(url) {
    for (let attempt = 1; ; attempt++) {
        try {
            const response = await fetch(url);
            if (response.ok)
                return await response.arrayBuffer();
            if (response.status === 401 || response.status === 404 || attempt === ATTEMPTS)
                throw new Error(`The server answered ${response.status}.`);
        } catch (error) {
            if (attempt === ATTEMPTS || !(error instanceof TypeError))
                throw error;
        }
        await new Promise(resolve => setTimeout(resolve, 500 * 2 ** (attempt - 1)));
    }
}

async function open(data) {
    segments = data.segments;
    decodeTimes = !!data.decodeTimes;
    firstTime = data.firstTime ?? null;
    const [module, initBuffer] = await Promise.all([WebAssembly.compileStreaming(fetch(data.wasm)), fetchChunk(data.init)]);
    init = parseInit(initBuffer);
    decoder = await Decoder.create(module, data.codecName, init);
}

// Loads a chunk, and already asks for the one after it.
function load(index) {
    const get = i => {
        if (!chunks.has(i)) {
            const promise = fetchChunk(segments[i].url);
            promise.catch(() => chunks.delete(i));
            chunks.set(i, promise);
        }
        return chunks.get(i);
    };
    for (const key of chunks.keys()) {
        if (key !== index && key !== index + 1)
            chunks.delete(key);
    }
    if (index + 1 < segments.length)
        get(index + 1);
    return get(index);
}

// Decodes from the keyframe before the wanted time, and goes on for as long as the page keeps playing.
async function run({ generation: mine, time, offset }) {
    await setup;
    if (mine !== generation)
        return;

    // The chunks count time from firstTime, the clock from the offset, which is where the sound starts.
    let base = offset ?? firstTime;
    const shift = base !== null && firstTime !== null ? firstTime - base : 0;
    let index = Math.max(segments.findLastIndex(s => s.start + shift <= time + 0.05), 0);
    let sent = -Infinity;
    let last = NaN, step = 0;
    decoder.flush();

    const emit = () => {
        // A frame without a time of its own follows the one before it.
        const stamp = Number.isNaN(decoder.time) ? last + step : decoder.time;
        last = stamp;
        const at = stamp - base;
        if (Number.isNaN(at) || at < time - 0.06)
            return; // From before the wanted time: only needed to decode what follows.
        const frame = decoder.copyFrame();
        frame.time = sent = at;
        self.postMessage({ type: 'frame', generation: mine, frame }, [frame.data]);
    };

    for (; index < segments.length; index++) {
        const buffer = await load(index);
        if (mine !== generation)
            return;
        const samples = parseSegment(buffer, init);
        // Without sound there is no clock to follow, so the first chunk sets the start of the time line.
        base ??= Math.min(...samples.map(s => s.pts)) - segments[index].start;
        const bytes = new Uint8Array(buffer);
        for (const sample of samples) {
            // Pictures that nothing depends on are left out before the wanted time, and when decoding is too slow.
            decoder.skipping = sample.pts - base < time - 0.06 || (sent > -Infinity && sent < playhead - 0.1);
            step = sample.duration;
            // Where the source only gave decoding times, the decoder is told so, and it times the frames itself.
            const timed = decodeTimes ? { ...sample, pts: NaN } : sample;
            for (const _ of decoder.decode(bytes.subarray(sample.offset, sample.offset + sample.size), timed))
                emit();
            await breathe();
            while (mine === generation && sent > playhead + AHEAD)
                await new Promise(resolve => wake = resolve);
            if (mine !== generation)
                return;
        }
    }
    for (const _ of decoder.decode(null))
        emit();
    self.postMessage({ type: 'end', generation: mine });
}
