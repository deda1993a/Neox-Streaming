// The video player of the site. It plays chunks through hls.js, shows the full length of the title,
// and has the same controls whether the browser or the software decoder shows the picture.
import { SoftwareVideo, canDecode } from './softvideo.js';
import { cueAt, parsePgs, parseVobSub } from './picture-subtitles.js';

const Hls = window.Hls;

// Audio codecs that some browser can play from fMP4 chunks. Anything else needs the AAC copy.
const BROWSER_AUDIO = new Set(['aac', 'mp3', 'opus', 'flac', 'ac3', 'eac3']);

const ICONS = {
    play: 'M8 5v14l11-7z',
    pause: 'M6 5h4v14H6zm8 0h4v14h-4z',
    volume: 'M3 10v4h4l5 5V5L7 10zm13.5 2A4.5 4.5 0 0 0 14 8v8a4.5 4.5 0 0 0 2.5-4z',
    muted: 'M3 10v4h4l5 5V5L7 10zm18.4-.6L20 8l-2.5 2.5L15 8l-1.4 1.4 2.5 2.6-2.5 2.6L15 16l2.5-2.5L20 16l1.4-1.4-2.5-2.6z',
    fullscreen: 'M5 5h5v2H7v3H5zm9 0h5v5h-2V7h-3zM5 14h2v3h3v2H5zm12 3v-3h2v5h-5v-2z',
    quick: 'M13 2 4 14h6l-1 8 9-12h-6z',
    logo: 'M4 6h16v12H4zm2 2v8h12V8zm8 1h3v3h-3z',
};

function element(tag, properties = {}, ...children) {
    const node = Object.assign(document.createElement(tag), properties);
    node.append(...children);
    return node;
}

function icon(name) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('aria-hidden', 'true');
    const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    path.setAttribute('d', ICONS[name]);
    svg.append(path);
    return svg;
}

function button(name, label) {
    const node = element('button', { type: 'button', title: label });
    node.setAttribute('aria-label', label);
    node.append(icon(name));
    return node;
}

export function clockText(seconds) {
    seconds = Math.max(0, Math.floor(seconds));
    const pad = n => String(n).padStart(2, '0');
    const hours = Math.floor(seconds / 3600);
    return `${hours ? `${hours}:` : ''}${hours ? pad(Math.floor(seconds / 60) % 60) : Math.floor(seconds / 60)}:${pad(seconds % 60)}`;
}

function canPlay(type) {
    const source = window.ManagedMediaSource ?? window.MediaSource;
    return source ? source.isTypeSupported(type) : document.createElement('video').canPlayType(type) !== '';
}

function parseSubtitles(text) {
    const cues = [];
    const seconds = (h, m, s, ms) => (h ?? 0) * 3600 + m * 60 + +s + ms / 1000;
    for (const block of text.replace(/\r/g, '').split(/\n{2,}/)) {
        const lines = block.split('\n');
        const at = lines.findIndex(line => line.includes('-->'));
        const times = at < 0 ? null : /(?:(\d+):)?(\d\d):(\d\d)[.,](\d{3})\s+-->\s+(?:(\d+):)?(\d\d):(\d\d)[.,](\d{3})/.exec(lines[at]);
        if (times)
            cues.push({ start: seconds(...times.slice(1, 5)), end: seconds(...times.slice(5, 9)), text: lines.slice(at + 1).join('\n') });
    }
    return cues;
}

// Shows the text of a cue. Italic, bold and underline are kept, every other tag is dropped.
function cueNodes(text) {
    const root = document.createDocumentFragment();
    const entities = { '&amp;': '&', '&lt;': '<', '&gt;': '>', '&nbsp;': '\u00a0', '&lrm;': '', '&rlm;': '' };
    let parent = root;
    for (const part of text.split(/(<[^>]*>)/)) {
        const tag = /^<(\/?)([a-z]+)[^>]*>$/i.exec(part);
        if (!tag && !part.startsWith('<'))
            parent.append(part.replace(/&(amp|lt|gt|nbsp|lrm|rlm);/g, entity => entities[entity]));
        else if (tag && ['i', 'b', 'u'].includes(tag[2].toLowerCase())) {
            if (!tag[1])
                parent = parent.appendChild(document.createElement(tag[2].toLowerCase()));
            else if (parent !== root)
                parent = parent.parentNode;
        }
    }
    return root;
}

// Stands in for the media element when a title has no sound: something has to keep the time.
class SilentClock extends EventTarget {
    #position = 0;
    #startedAt = null;
    #timer = 0;
    volume = 1;
    muted = false;
    ended = false;

    constructor(duration) {
        super();
        this.duration = duration;
    }

    get paused() {
        return this.#startedAt === null;
    }

    get currentTime() {
        return this.paused ? this.#position : Math.min(this.duration, this.#position + (performance.now() - this.#startedAt) / 1000);
    }

    set currentTime(time) {
        this.#position = Math.min(Math.max(time, 0), this.duration);
        this.ended = false;
        if (!this.paused)
            this.#startedAt = performance.now();
        for (const name of ['seeking', 'seeked', 'timeupdate'])
            this.dispatchEvent(new Event(name));
    }

    play() {
        if (this.paused) {
            if (this.ended)
                this.#position = 0;
            this.ended = false;
            this.#startedAt = performance.now();
            this.#timer = setInterval(() => {
                this.dispatchEvent(new Event('timeupdate'));
                if (this.currentTime >= this.duration) {
                    this.pause();
                    this.ended = true;
                    this.dispatchEvent(new Event('ended'));
                }
            }, 250);
            this.dispatchEvent(new Event('play'));
            this.dispatchEvent(new Event('playing'));
        }
        return Promise.resolve();
    }

    pause() {
        if (this.paused)
            return;
        this.#position = this.currentTime;
        this.#startedAt = null;
        clearInterval(this.#timer);
        this.dispatchEvent(new Event('pause'));
    }
}

export class Player extends EventTarget {
    #root;
    #live;
    #video = element('video', { className: 'player-video', playsInline: true });
    #canvas = element('canvas', { className: 'player-canvas', hidden: true });
    #picture = element('div', { className: 'player-picture' });
    #subtitleBox = element('div', { className: 'player-subtitles' });
    #subtitlePicture = element('canvas', { className: 'player-subtitle-picture', hidden: true });
    #message = element('div', { className: 'player-message', hidden: true });
    #spinner = element('div', { className: 'player-spinner', hidden: true });
    #bigPlay = button('play', 'Play');
    #playButton = button('play', 'Play');
    #muteButton = button('volume', 'Mute');
    #volume = element('input', { type: 'range', className: 'player-volume', min: 0, max: 1, step: 0.05 });
    #seek = element('input', { type: 'range', className: 'player-seek', min: 0, max: 0, step: 0.1, value: 0 });
    #time = element('span', { className: 'player-time' });
    #audioMenu = element('select', { className: 'player-menu', hidden: true });
    #subtitleMenu = element('select', { className: 'player-menu', hidden: true });
    #quickButton = button('quick', 'Quick jumps');
    #logoButton = button('logo', 'Channel logo');
    #logo = null;

    #clock = this.#video;
    #listeners = null;
    #hls = null;
    #soft = null;
    #media = null;
    #audio = [];
    #audioId = null;
    #cues = [];
    #pictures = null;
    #shownPicture = null;
    #timeBase = null;
    #wantsPlay = false;
    #waiting = false;
    #held = new Set();
    #dragging = false;
    #idleTimer = 0;
    #retryTimer = 0;
    #loads = 0;

    // options: live (no seeking), quickJumps (true or false: show the switch), logo ({ url, corner, opacity, shown }).
    constructor(root, options = {}) {
        super();
        this.#root = root;
        root.player = this;
        this.#live = !!options.live;
        root.tabIndex = 0;
        this.#audioMenu.setAttribute('aria-label', 'Sound');
        this.#subtitleMenu.setAttribute('aria-label', 'Subtitles');
        this.#seek.setAttribute('aria-label', 'Position');
        this.#volume.setAttribute('aria-label', 'Volume');
        this.#bigPlay.className = 'player-big-play';
        this.#bigPlay.hidden = true;

        const controls = element('div', { className: 'player-controls' }, this.#playButton);
        if (this.#live)
            controls.append(element('span', { className: 'player-live', textContent: 'Live' }), element('span', { className: 'player-gap' }));
        else
            controls.append(this.#time, this.#seek);
        controls.append(this.#muteButton, this.#volume, this.#audioMenu, this.#subtitleMenu);
        this.#picture.append(this.#subtitlePicture);
        if (typeof options.quickJumps === 'boolean') {
            controls.append(this.#quickButton);
            this.#setPressed(this.#quickButton, options.quickJumps);
            this.#quickButton.addEventListener('click', () => this.#savePreference(this.#quickButton, 'quickJumps'));
        }
        if (options.logo?.url) {
            this.#logo = element('img', { className: `player-logo ${options.logo.corner.toLowerCase()}`, src: options.logo.url, alt: '' });
            this.#logo.style.opacity = options.logo.opacity / 100;
            this.#logo.hidden = !options.logo.shown;
            this.#picture.append(this.#logo);
            controls.append(this.#logoButton);
            this.#setPressed(this.#logoButton, options.logo.shown);
            this.#logoButton.addEventListener('click', () => {
                this.#logo.hidden = !this.#savePreference(this.#logoButton, 'showTvLogo');
            });
        }
        const fullscreen = button('fullscreen', 'Full screen');
        controls.append(fullscreen);
        root.append(this.#canvas, this.#video, this.#picture, this.#subtitleBox, this.#spinner, this.#message, this.#bigPlay, controls);

        const stored = parseFloat(localStorage.getItem('neox:volume') ?? '1');
        this.#video.volume = Number.isFinite(stored) ? Math.min(Math.max(stored, 0), 1) : 1;
        this.#video.muted = localStorage.getItem('neox:muted') === '1';

        this.#playButton.addEventListener('click', () => this.toggle());
        this.#bigPlay.addEventListener('click', () => this.play());
        this.#video.addEventListener('click', () => this.toggle());
        this.#canvas.addEventListener('click', () => this.toggle());
        this.#muteButton.addEventListener('click', () => this.#setSound(this.#clock.volume, !this.#clock.muted));
        this.#volume.addEventListener('input', () => this.#setSound(+this.#volume.value, false));
        this.#seek.addEventListener('pointerdown', () => this.#dragging = true);
        this.#seek.addEventListener('input', () => this.#showTime(+this.#seek.value));
        this.#seek.addEventListener('change', () => {
            this.#dragging = false;
            this.seek(+this.#seek.value);
        });
        this.#audioMenu.addEventListener('change', () => this.#chooseAudio(this.#audioMenu.value, true));
        this.#subtitleMenu.addEventListener('change', () => this.#chooseSubtitles(this.#subtitleMenu.value, true));
        fullscreen.addEventListener('click', () => this.#toggleFullscreen());
        root.addEventListener('dblclick', event => {
            if (event.target === this.#video || event.target === this.#canvas)
                this.#toggleFullscreen();
        });
        root.addEventListener('keydown', event => this.#key(event));
        for (const name of ['pointermove', 'pointerdown', 'keydown'])
            root.addEventListener(name, () => this.#wake());
        new ResizeObserver(() => this.#layout()).observe(root);
        this.#video.addEventListener('loadedmetadata', () => this.#layout());
        setInterval(() => this.#showSubtitles(), 100);
        this.#update();
    }

    get currentTime() {
        return this.#clock.currentTime;
    }

    get duration() {
        return this.#media?.duration ?? 0;
    }

    // Null while the browser decodes the video itself. Otherwise the counts of the software decoder.
    get softwareStats() {
        return this.#soft?.stats ?? null;
    }

    // True while the viewer wants the video to run, even if it is waiting for data at the moment.
    get playing() {
        return this.#wantsPlay;
    }

    play() {
        this.#wantsPlay = true;
        this.#follow();
    }

    pause() {
        this.#wantsPlay = false;
        this.#follow();
    }

    toggle() {
        if (this.#media)
            this.#wantsPlay ? this.pause() : this.play();
    }

    seek(time) {
        if (this.#media)
            this.#clock.currentTime = Math.min(Math.max(time, 0), Math.max(this.duration - 0.25, 0));
    }

    // Shows a text instead of a video, such as "Nothing is on right now". It can also be an element with more in it.
    showMessage(text) {
        this.#unload();
        this.#say(text);
    }

    async load(mediaId, { startAt = 0, autoplay = true } = {}) {
        this.#unload();
        const load = this.#loads;
        this.#wantsPlay = autoplay;
        this.#held.add('loading');
        this.#update();
        let media;
        try {
            const response = await fetch(`/api/media/${mediaId}`);
            if (!response.ok)
                throw new Error();
            media = await response.json();
        } catch {
            if (load === this.#loads) {
                this.#say('The video could not be loaded. Trying again.');
                this.#retryTimer = setTimeout(() => this.load(mediaId, { startAt, autoplay }), 5000);
            }
            return;
        }
        if (load !== this.#loads)
            return;

        this.#media = media;
        this.#audio = this.#playableAudio(media.audio);
        this.#seek.max = media.duration;
        startAt = Math.min(Math.max(startAt, 0), Math.max(media.duration - 1, 0));

        const remembered = localStorage.getItem('neox:audio');
        const audio = this.#audio.find(a => a.language && a.language === remembered) ?? this.#audio.find(a => a.default) ?? this.#audio[0];
        this.#audioId = audio?.id ?? null;
        this.#fillMenu(this.#audioMenu, this.#audio, this.#audioId, this.#audio.length > 1);
        const subtitleLanguage = localStorage.getItem('neox:subtitles');
        const subtitles = media.subtitles.find(s => s.language && s.language === subtitleLanguage) ?? media.subtitles.find(s => s.forced);
        this.#fillMenu(this.#subtitleMenu, [{ id: '', label: 'Subtitles off' }, ...media.subtitles], subtitles?.id ?? '', media.subtitles.length > 0);
        this.#chooseSubtitles(subtitles?.id ?? '', false);

        if (canPlay(`video/mp4; codecs="${media.video.codec}"`))
            this.#startBrowserVideo(startAt);
        else if (canDecode(media.video.codecName) && window.WebAssembly && this.#canvas.getContext)
            this.#startSoftwareVideo(startAt);
        else
            return this.#say(`This browser can't play ${media.video.codecName} video.`);

        this.#listen();
        this.#held.delete('loading');
        this.#follow();
    }

    #unload() {
        this.#loads++;
        clearTimeout(this.#retryTimer);
        this.#listeners?.abort();
        this.#listeners = null;
        this.#soft?.destroy();
        this.#soft = null;
        this.#hls?.destroy();
        this.#hls = null;
        if (this.#clock !== this.#video) {
            this.#clock.pause();
            this.#clock = this.#video;
        }
        this.#video.removeAttribute('src');
        this.#video.load();
        this.#canvas.hidden = true;
        this.#media = null;
        this.#cues = [];
        this.#setPictures(null);
        this.#timeBase = null;
        this.#held.clear();
        this.#waiting = false;
        this.#message.hidden = true;
        this.#subtitleBox.replaceChildren();
        // The menus list the tracks of a title, and there is none now.
        this.#audioMenu.hidden = true;
        this.#subtitleMenu.hidden = true;
        this.#update();
    }

    // The sound tracks this browser can play: the original where it can, otherwise its AAC copy.
    #playableAudio(tracks) {
        const plays = track => BROWSER_AUDIO.has(track.codecName) && canPlay(`audio/mp4; codecs="${track.codec}"`);
        const result = [];
        for (const track of tracks.filter(t => !t.compatibleCopyOf)) {
            const copy = tracks.find(t => t.compatibleCopyOf === track.id);
            if (plays(track))
                result.push(track);
            else if (copy && plays(copy))
                result.push({ ...copy, id: copy.id });
        }
        // An AAC copy whose original could not be cut into chunks stands alone.
        for (const copy of tracks.filter(t => t.compatibleCopyOf && !tracks.some(o => o.id === t.compatibleCopyOf))) {
            if (plays(copy))
                result.push(copy);
        }
        return result.sort((a, b) => a.id.localeCompare(b.id, undefined, { numeric: true }));
    }

    #startBrowserVideo(startAt) {
        const url = `/api/media/${this.#media.id}/master.m3u8?audio=${this.#audio.map(a => a.id).join(',')}`;
        if (Hls?.isSupported()) {
            const hls = this.#attach(url, startAt);
            hls.on(Hls.Events.MANIFEST_PARSED, () => this.#chooseAudio(this.#audioId, false));
        } else if (this.#video.canPlayType('application/vnd.apple.mpegurl')) {
            // Browsers that play HLS by themselves, such as Safari on older iPhones.
            this.#video.src = url;
            this.#video.addEventListener('loadedmetadata', () => {
                this.#video.currentTime = startAt;
                this.#chooseAudio(this.#audioId, false);
            }, { once: true });
        } else {
            this.#say('This browser can\'t play the video.');
        }
    }

    #startSoftwareVideo(startAt) {
        const media = this.#media;
        this.#canvas.hidden = false;
        if (this.#audioId && Hls?.isSupported()) {
            this.#attach(`/api/media/${media.id}/${this.#audioId}.m3u8`, startAt);
        } else {
            this.#clock = new SilentClock(media.duration);
            this.#clock.currentTime = startAt;
        }
        this.#soft = new SoftwareVideo(this.#canvas, this.#clock, {
            mediaId: media.id,
            codecName: media.video.codecName,
            pixelAspect: media.video.pixelAspect || 1,
            decodeTimes: media.video.decodeTimes,
            firstTime: media.video.firstTime,
            hold: on => this.#hold('picture', on),
            picture: () => this.#layout(),
            fail: text => this.#say(text),
        });
        if (this.#clock !== this.#video)
            this.#soft.setOffset(null);
    }

    #attach(url, startAt) {
        // The browser keeps about half a minute ready. More would make the server download chunks that may never be watched.
        const hls = this.#hls = new Hls({ startPosition: startAt, maxBufferLength: 30, maxMaxBufferLength: 40, backBufferLength: 60 });
        let failures = 0;
        hls.on(Hls.Events.INIT_PTS_FOUND, (_, data) => {
            this.#timeBase = data.initPTS / data.timescale;
            this.#soft?.setOffset(this.#timeBase);
        });
        hls.on(Hls.Events.FRAG_BUFFERED, () => {
            failures = 0;
            if (this.#message.dataset.temporary)
                this.#message.hidden = true;
        });
        hls.on(Hls.Events.ERROR, (_, data) => {
            if (!data.fatal)
                return;
            if (data.type === Hls.ErrorTypes.MEDIA_ERROR && failures++ < 3) {
                hls.recoverMediaError();
            } else if (data.type === Hls.ErrorTypes.NETWORK_ERROR) {
                // The server could not get a chunk, or the connection dropped. Keep trying.
                this.#say('The video is not loading. Trying again.', true);
                clearTimeout(this.#retryTimer);
                this.#retryTimer = setTimeout(() => hls.startLoad(this.#clock.currentTime), 3000);
            } else {
                this.#say('The video can\'t be played.');
            }
        });
        hls.loadSource(url);
        hls.attachMedia(this.#video);
        return hls;
    }

    #chooseAudio(id, remember) {
        const track = this.#audio.find(a => a.id === id);
        if (!track)
            return;
        this.#audioId = id;
        if (remember && track.language)
            localStorage.setItem('neox:audio', track.language);
        if (this.#soft) {
            // The picture is drawn by the software decoder, and the media element plays only this sound track.
            if (remember) {
                const time = this.currentTime;
                this.#hls?.destroy();
                this.#attach(`/api/media/${this.#media.id}/${id}.m3u8`, time);
            }
        } else if (this.#hls) {
            const index = this.#hls.audioTracks.findIndex(t => t.name.startsWith(`${id} `));
            if (index >= 0 && this.#hls.audioTrack !== index)
                this.#hls.audioTrack = index;
        } else if (this.#video.audioTracks) {
            const position = this.#audio.indexOf(track);
            Array.from(this.#video.audioTracks).forEach((t, i) => t.enabled = i === position);
        }
    }

    async #chooseSubtitles(id, remember) {
        const track = this.#media.subtitles.find(s => s.id === id);
        if (remember)
            track?.language ? localStorage.setItem('neox:subtitles', track.language) : localStorage.removeItem('neox:subtitles');
        this.#cues = [];
        this.#setPictures(null);
        if (!track)
            return;
        const load = this.#loads;
        try {
            const response = await fetch(track.url);
            if (!response.ok)
                return;
            // Text subtitles come as WebVTT. Picture subtitles come as the file that was in the source.
            const data = track.kind === 'text' ? await response.text() : await response.arrayBuffer();
            if (load !== this.#loads || this.#subtitleMenu.value !== id)
                return;
            if (track.kind === 'text')
                this.#cues = parseSubtitles(data);
            else
                this.#setPictures(track.kind === 'pgs' ? parsePgs(data) : parseVobSub(data));
        } catch {
            // The video plays on without subtitles.
        }
    }

    // Picture subtitles are placed in the frame of the disc they come from. That frame is laid over the picture,
    // and it reaches past it where the video was cut down to the picture without its black bars.
    #setPictures(pictures) {
        const canvas = this.#subtitlePicture;
        const video = this.#media?.video;
        this.#pictures = pictures?.cues.length && pictures.width && pictures.height && video ? pictures : null;
        this.#shownPicture = null;
        canvas.hidden = !this.#pictures;
        canvas.width = this.#pictures?.width ?? 0; // Setting the size also wipes the canvas.
        canvas.height = this.#pictures?.height ?? 0;
        if (!this.#pictures)
            return;
        const wide = pictures.width / video.width, high = pictures.height / video.height;
        Object.assign(canvas.style, { width: `${wide * 100}%`, height: `${high * 100}%`, left: `${(1 - wide) * 50}%`, top: `${(1 - high) * 50}%` });
    }

    #showSubtitles() {
        if (!this.#media)
            return;
        // Cue times count from the start of the source. The chunks add an offset, and the clock starts at a time base.
        const time = this.currentTime + (this.#timeBase ?? this.#media.timeOffset) - this.#media.timeOffset;
        const picture = this.#pictures ? cueAt(this.#pictures.cues, time) : null;
        if (picture !== this.#shownPicture) {
            this.#shownPicture = picture;
            const context = this.#subtitlePicture.getContext('2d');
            context.clearRect(0, 0, this.#subtitlePicture.width, this.#subtitlePicture.height);
            try {
                picture?.draw(context);
            } catch {
                // A picture that can't be read is left out.
            }
        }
        const text = this.#cues.filter(cue => cue.start <= time && time < cue.end).map(cue => cue.text).join('\n');
        if (this.#subtitleBox.dataset.text === text)
            return;
        this.#subtitleBox.dataset.text = text;
        this.#subtitleBox.replaceChildren(...text ? [element('span', {}, cueNodes(text))] : []);
    }

    #fillMenu(menu, items, selected, shown) {
        menu.replaceChildren(...items.map(item => element('option', { value: item.id, textContent: item.label, selected: item.id === selected })));
        menu.hidden = !shown;
    }

    #listen() {
        this.#listeners = new AbortController();
        const signal = this.#listeners.signal;
        const on = (names, handler) => names.split(' ').forEach(name => this.#clock.addEventListener(name, handler, { signal }));
        on('timeupdate seeked durationchange', () => this.#update());
        on('waiting', () => { this.#waiting = true; this.#update(); });
        on('playing canplay seeked', () => { this.#waiting = false; this.#update(); });
        on('volumechange', () => this.#update());
        // Play and pause can also come from outside, such as from the keys on a headset.
        on('play', () => { this.#wantsPlay = true; this.#update(); });
        on('pause', () => {
            if (this.#held.size === 0 && !this.#clock.ended && !this.#clock.seeking)
                this.#wantsPlay = false;
            this.#update();
        });
        on('ended', () => {
            this.#wantsPlay = false;
            this.#update();
            this.dispatchEvent(new Event('ended'));
        });
        if (this.#clock !== this.#video) {
            this.#clock.volume = this.#video.volume;
            this.#clock.muted = this.#video.muted;
        }
    }

    // Stops the clock while something is missing, without changing what the viewer asked for.
    #hold(reason, on) {
        on ? this.#held.add(reason) : this.#held.delete(reason);
        this.#follow();
    }

    #follow() {
        const run = this.#wantsPlay && this.#held.size === 0 && !!this.#media;
        if (run && this.#clock.paused) {
            this.#clock.play()?.catch(error => {
                if (error.name === 'NotAllowedError') {
                    // The browser wants a click before it plays sound.
                    this.#wantsPlay = false;
                    this.#update();
                }
            });
        } else if (!run && !this.#clock.paused) {
            this.#clock.pause();
        }
        this.#update();
    }

    #update() {
        const playing = this.#wantsPlay;
        const time = this.currentTime;
        this.#root.classList.toggle('playing', playing);
        this.#playButton.replaceChildren(icon(playing ? 'pause' : 'play'));
        this.#playButton.title = playing ? 'Pause' : 'Play';
        this.#playButton.setAttribute('aria-label', this.#playButton.title);
        this.#bigPlay.hidden = playing || !this.#media || !this.#message.hidden;
        this.#spinner.hidden = !(playing && this.#message.hidden && (this.#held.size > 0 || this.#waiting));
        const silent = this.#clock.muted || this.#clock.volume === 0;
        this.#muteButton.replaceChildren(icon(silent ? 'muted' : 'volume'));
        this.#volume.value = this.#clock.muted ? 0 : this.#clock.volume;
        if (!this.#dragging) {
            this.#seek.value = time;
            this.#showTime(time);
        }
    }

    #showTime(time) {
        this.#time.textContent = `${clockText(time)} / ${clockText(this.duration)}`;
        this.#seek.style.setProperty('--played', `${this.duration ? time / this.duration * 100 : 0}%`);
    }

    #setSound(volume, muted) {
        this.#clock.volume = this.#video.volume = volume;
        this.#clock.muted = this.#video.muted = muted;
        localStorage.setItem('neox:volume', volume);
        localStorage.setItem('neox:muted', muted ? '1' : '0');
        this.#update();
    }

    #setPressed(control, on) {
        control.setAttribute('aria-pressed', on);
        return on;
    }

    // Flips a switch in the controls and saves it to the viewer's account. Returns the new state.
    #savePreference(control, name) {
        const on = this.#setPressed(control, control.getAttribute('aria-pressed') !== 'true');
        fetch('/api/preferences', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ [name]: on }) }).catch(() => { });
        return on;
    }

    #say(text, temporary = false) {
        this.#message.replaceChildren(text);
        this.#message.hidden = false;
        temporary ? this.#message.dataset.temporary = '1' : delete this.#message.dataset.temporary;
        this.#update();
    }

    #key(event) {
        if (event.target instanceof HTMLSelectElement || event.target instanceof HTMLInputElement || event.ctrlKey || event.metaKey || event.altKey)
            return;
        const jump = { ArrowLeft: -10, ArrowRight: 10 }[event.key];
        if (event.key === ' ' || event.key === 'k') {
            if (event.target instanceof HTMLButtonElement && event.key === ' ')
                return;
            this.toggle();
        } else if (jump && !this.#live)
            this.seek(this.currentTime + jump);
        else if (event.key === 'f')
            this.#toggleFullscreen();
        else if (event.key === 'm')
            this.#setSound(this.#clock.volume, !this.#clock.muted);
        else
            return;
        event.preventDefault();
    }

    #toggleFullscreen() {
        if (document.fullscreenElement)
            document.exitFullscreen();
        else if (this.#root.requestFullscreen)
            this.#root.requestFullscreen().catch(() => { });
        else
            this.#video.webkitEnterFullscreen?.(); // iPhones only put the video itself on the full screen.
    }

    // Hides the controls and the pointer after a few seconds of playing without input.
    #wake() {
        this.#root.classList.remove('idle');
        clearTimeout(this.#idleTimer);
        this.#idleTimer = setTimeout(() => this.#root.classList.add('idle'), 3000);
    }

    // Puts the logo layer exactly over the picture, which can be narrower or lower than the player.
    #layout() {
        const width = this.#soft ? this.#canvas.width : this.#video.videoWidth;
        const height = this.#soft ? this.#canvas.height : this.#video.videoHeight;
        const box = this.#root.getBoundingClientRect();
        if (!width || !height || !box.width || !box.height)
            return;
        const scale = Math.min(box.width / width, box.height / height);
        const style = this.#picture.style;
        style.width = `${width * scale}px`;
        style.height = `${height * scale}px`;
        style.left = `${(box.width - width * scale) / 2}px`;
        style.top = `${(box.height - height * scale) / 2}px`;
    }
}
