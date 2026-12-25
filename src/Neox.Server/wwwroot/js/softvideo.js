// Shows video that the browser can't decode itself. A worker decodes it with softdec.wasm,
// and this draws the frames on a canvas, in step with the clock that plays the sound.

export { canDecode } from './softvideo-decoder.js';

const VERTEX = `
attribute vec2 corner;
varying vec2 at;
void main() {
    at = vec2(corner.x * 0.5 + 0.5, 0.5 - corner.y * 0.5);
    gl_Position = vec4(corner, 0.0, 1.0);
}`;

// Turns the three planes into colours. For interlaced video it also blends the lines where
// the two fields of a frame disagree, which would otherwise show as a comb on anything that moves.
const FRAGMENT = `
#ifdef GL_FRAGMENT_PRECISION_HIGH
precision highp float;
#else
precision mediump float;
#endif
varying vec2 at;
uniform sampler2D luma, chromaU, chromaV;
uniform vec2 lumaScale, chromaScale, lumaMax, chromaMax;
uniform float lumaLine, chromaLine;
uniform mat3 colours;
uniform vec3 black;

vec3 pick(float lumaShift, float chromaShift) {
    vec2 l = min(at * lumaScale + vec2(0.0, lumaShift), lumaMax);
    vec2 c = min(at * chromaScale + vec2(0.0, chromaShift), chromaMax);
    return vec3(texture2D(luma, l).r, texture2D(chromaU, c).r, texture2D(chromaV, c).r);
}

void main() {
    vec3 yuv = pick(0.0, 0.0);
    if (lumaLine > 0.0) {
        vec3 above = pick(-lumaLine, -chromaLine);
        vec3 below = pick(lumaLine, chromaLine);
        float a = yuv.x - above.x;
        float b = yuv.x - below.x;
        if (a * b > 0.0005)
            yuv = (above + 2.0 * yuv + below) * 0.25;
    }
    gl_FragColor = vec4(colours * (yuv - black), 1.0);
}`;

// Rows are the columns of the matrices, as WebGL wants them.
const MATRIX = {
    bt601: [1.164, 1.164, 1.164, 0, -0.392, 2.017, 1.596, -0.813, 0],
    bt709: [1.164, 1.164, 1.164, 0, -0.213, 2.112, 1.793, -0.533, 0],
    bt601Full: [1, 1, 1, 0, -0.344, 1.772, 1.402, -0.714, 0],
    bt709Full: [1, 1, 1, 0, -0.187, 1.856, 1.575, -0.468, 0],
};

export class SoftwareVideo {
    #canvas;
    #clock;
    #options;
    #gl = null;
    #uniforms = {};
    #textures = [];
    #worker;
    #frames = [];
    #generation = 0;
    #offset = null;
    #opened = false;
    #offsetKnown = false;
    #awaitingFirst = false;
    #starved = false;
    #ended = false;
    #newest = -Infinity;
    #lastTick = -1;
    #lastTime = 0;
    #seekTarget = -1;
    #animation = 0;
    #abort = new AbortController();

    /** Counts for finding out why a picture stutters: frames drawn, frames skipped because they came too late, and waits for the decoder. */
    stats = { drawn: 0, skipped: 0, waits: 0 };

    // options: mediaId, codecName, pixelAspect, decodeTimes and firstTime as the title's manifest has them,
    // hold(on) to stop the clock while frames are missing,
    // picture(width, height) when the size of the picture is known, fail(message).
    constructor(canvas, clock, options) {
        this.#canvas = canvas;
        this.#clock = clock;
        this.#options = options;
        this.#setUpDrawing();
        const signal = this.#abort.signal;
        canvas.addEventListener('webglcontextlost', event => event.preventDefault(), { signal });
        canvas.addEventListener('webglcontextrestored', () => { this.#setUpDrawing(); this.#seek(); }, { signal });
        clock.addEventListener('seeking', () => {
            // The drawing loop may have noticed the jump already.
            if (!this.#awaitingFirst || Math.abs(clock.currentTime - this.#seekTarget) > 0.001)
                this.#seek();
        }, { signal });
        // A hidden page gets no frames drawn, so on return the picture starts again from where the sound is.
        document.addEventListener('visibilitychange', () => { if (!document.hidden) this.#seek(); }, { signal });

        this.#worker = new Worker(new URL('./softvideo-worker.js', import.meta.url), { type: 'module' });
        this.#worker.onmessage = event => this.#receive(event.data);
        this.#worker.onerror = () => options.fail('The video decoder could not be started.');
        options.hold(true);
        this.#open().catch(() => options.fail('The video could not be loaded.'));

        const draw = () => {
            this.#render();
            this.#animation = requestAnimationFrame(draw);
        };
        this.#animation = requestAnimationFrame(draw);
    }

    // Says which time of the chunks the clock's zero stands for. Null when there is no sound to follow.
    setOffset(offset) {
        this.#offset = offset;
        this.#offsetKnown = true;
        this.#seek();
    }

    destroy() {
        cancelAnimationFrame(this.#animation);
        this.#abort.abort();
        this.#worker.terminate();
        this.#frames.length = 0;
        this.#options.hold(false);
    }

    async #open() {
        const base = `/api/media/${this.#options.mediaId}/`;
        const response = await fetch(`${base}v.m3u8`);
        if (!response.ok)
            throw new Error();
        const segments = [];
        let init = null, start = 0, duration = 0;
        for (const line of (await response.text()).split('\n')) {
            if (line.startsWith('#EXT-X-MAP:'))
                init = base + /URI="([^"]+)"/.exec(line)[1];
            else if (line.startsWith('#EXTINF:'))
                duration = parseFloat(line.slice(8));
            else if (line && !line.startsWith('#')) {
                segments.push({ url: base + line, start, duration });
                start += duration;
            }
        }
        this.#worker.postMessage({
            type: 'open', codecName: this.#options.codecName, init, segments,
            decodeTimes: this.#options.decodeTimes, firstTime: this.#options.firstTime,
            wasm: new URL('../lib/softdec/softdec.wasm', import.meta.url).href,
        });
        this.#opened = true;
        this.#seek();
    }

    #seek() {
        if (!this.#opened || !this.#offsetKnown)
            return;
        this.#generation++;
        this.#frames.length = 0;
        this.#awaitingFirst = true;
        this.#starved = false;
        this.#ended = false;
        this.#newest = -Infinity;
        this.#seekTarget = this.#lastTime = this.#clock.currentTime;
        this.#options.hold(true);
        this.#worker.postMessage({ type: 'seek', generation: this.#generation, time: this.#seekTarget, offset: this.#offset });
    }

    #receive(message) {
        if (message.type === 'error') {
            this.#options.fail('The video could not be loaded.');
            return;
        }
        if (message.generation !== this.#generation)
            return;
        if (message.type === 'frame') {
            this.#frames.push(message.frame);
            this.#newest = message.frame.time;
        } else if (message.type === 'end') {
            this.#ended = true;
        }
        if (this.#awaitingFirst) {
            // The first frame after a jump is shown at once, also while paused.
            this.#awaitingFirst = false;
            if (message.type === 'frame')
                this.#draw(message.frame);
            this.#options.hold(false);
        }
    }

    #render() {
        const time = this.#clock.currentTime;
        // The time jumped, and the event for it has not come yet. The frames in hand are from the old place.
        if (time < this.#lastTime - 0.1 || time > this.#lastTime + 1)
            this.#seek();
        this.#lastTime = time;
        let frame = null;
        while (this.#frames.length && this.#frames[0].time <= time + 0.005) {
            if (frame)
                this.stats.skipped++;
            frame = this.#frames.shift();
        }
        if (frame)
            this.#draw(frame);
        if (Math.abs(time - this.#lastTick) > 0.04) {
            this.#lastTick = time;
            this.#worker.postMessage({ type: 'tick', time });
        }

        if (this.#awaitingFirst || !this.#opened || !this.#offsetKnown)
            return;
        const lead = this.#newest - time;
        if (this.#starved) {
            if (lead > 0.2 || this.#ended) {
                this.#starved = false;
                this.#options.hold(false);
            }
        } else if (!this.#ended && !this.#clock.paused && lead < -0.3) {
            if (lead < -2) {
                this.#seek(); // Too far behind to catch up: start again from where the sound is.
            } else {
                this.#starved = true;
                this.stats.waits++;
                this.#options.hold(true); // Decoding is behind: wait for it, as for a slow download.
            }
        }
    }

    #setUpDrawing() {
        const gl = this.#gl = this.#canvas.getContext('webgl', { alpha: false, antialias: false, depth: false });
        if (!gl) {
            this.#options.fail('This browser can\'t draw the video.');
            return;
        }
        const shader = (type, source) => {
            const s = gl.createShader(type);
            gl.shaderSource(s, source);
            gl.compileShader(s);
            return s;
        };
        const program = gl.createProgram();
        gl.attachShader(program, shader(gl.VERTEX_SHADER, VERTEX));
        gl.attachShader(program, shader(gl.FRAGMENT_SHADER, FRAGMENT));
        gl.linkProgram(program);
        gl.useProgram(program);

        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
        const corner = gl.getAttribLocation(program, 'corner');
        gl.enableVertexAttribArray(corner);
        gl.vertexAttribPointer(corner, 2, gl.FLOAT, false, 0, 0);

        for (const name of ['lumaScale', 'chromaScale', 'lumaMax', 'chromaMax', 'lumaLine', 'chromaLine', 'colours', 'black'])
            this.#uniforms[name] = gl.getUniformLocation(program, name);
        gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
        this.#textures = ['luma', 'chromaU', 'chromaV'].map((name, unit) => {
            const texture = gl.createTexture();
            gl.activeTexture(gl.TEXTURE0 + unit);
            gl.bindTexture(gl.TEXTURE_2D, texture);
            for (const [key, value] of [[gl.TEXTURE_MIN_FILTER, gl.LINEAR], [gl.TEXTURE_MAG_FILTER, gl.LINEAR], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE]])
                gl.texParameteri(gl.TEXTURE_2D, key, value);
            gl.uniform1i(gl.getUniformLocation(program, name), unit);
            return texture;
        });
    }

    #draw(frame) {
        const gl = this.#gl;
        if (!gl || gl.isContextLost())
            return;
        const { width, height, chromaWidth, chromaHeight, stride, chromaStride } = frame;
        const shownWidth = Math.round(width * this.#options.pixelAspect);
        if (this.#canvas.width !== shownWidth || this.#canvas.height !== height) {
            this.#canvas.width = shownWidth;
            this.#canvas.height = height;
            gl.viewport(0, 0, shownWidth, height);
            this.#options.picture(shownWidth, height);
        }

        const data = new Uint8Array(frame.data);
        const lumaSize = stride * height, chromaSize = chromaStride * chromaHeight;
        const upload = (unit, w, h, bytes) => {
            gl.activeTexture(gl.TEXTURE0 + unit);
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.LUMINANCE, w, h, 0, gl.LUMINANCE, gl.UNSIGNED_BYTE, bytes);
        };
        upload(0, stride, height, data.subarray(0, lumaSize));
        upload(1, chromaStride, chromaHeight, data.subarray(lumaSize, lumaSize + chromaSize));
        upload(2, chromaStride, chromaHeight, data.subarray(lumaSize + chromaSize));

        // Rows can be wider than the picture. Only the picture's part of each texture is shown.
        const u = this.#uniforms;
        gl.uniform2f(u.lumaScale, width / stride, 1);
        gl.uniform2f(u.chromaScale, chromaWidth / chromaStride, 1);
        gl.uniform2f(u.lumaMax, (width - 0.5) / stride, 1);
        gl.uniform2f(u.chromaMax, (chromaWidth - 0.5) / chromaStride, 1);
        gl.uniform1f(u.lumaLine, frame.interlaced ? 1 / height : 0);
        gl.uniform1f(u.chromaLine, frame.interlaced ? 1 / chromaHeight : 0);
        const hd = frame.colours === 1 || (frame.colours === -1 && height > 576);
        gl.uniformMatrix3fv(u.colours, false, MATRIX[(hd ? 'bt709' : 'bt601') + (frame.fullRange ? 'Full' : '')]);
        gl.uniform3f(u.black, frame.fullRange ? 0 : 16 / 255, 0.5, 0.5);
        gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
        this.stats.drawn++;
    }
}
