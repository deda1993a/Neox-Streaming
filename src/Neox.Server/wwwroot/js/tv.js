import { Player } from './player.js';

const root = document.getElementById('player');
const title = document.getElementById('tv-title');
const times = document.getElementById('tv-times');
const next = document.getElementById('tv-next');
const channel = title.textContent;
const player = new Player(root, {
    live: true,
    logo: { url: root.dataset.logo, corner: root.dataset.logoCorner, opacity: +root.dataset.logoOpacity, shown: root.dataset.showLogo === 'on' },
});

// Times are shown in the channel's time zone, like the guide, wherever the viewer is.
const clock = date => {
    const format = { hour: '2-digit', minute: '2-digit' };
    try {
        return new Date(date).toLocaleTimeString([], { ...format, timeZone: root.dataset.zone });
    } catch {
        return new Date(date).toLocaleTimeString([], format); // The browser doesn't know the zone.
    }
};
let current = null;
let listed = null; // While nothing is on: the programmes that the player names as coming next.
let ahead = 0; // How far the server's clock is ahead of this device's, in milliseconds.
let timer = 0;

// The date in the channel's time zone, or with only a weekday asked for, the name of the day.
const day = (date, format) => {
    try {
        return date.toLocaleDateString(format ? [] : 'en-CA', { ...format, timeZone: root.dataset.zone });
    } catch {
        return date.toLocaleDateString(format ? [] : 'en-CA', format);
    }
};

// "at 8:00 PM", with the day in front when that is not today.
const when = date => {
    const then = new Date(date);
    const today = day(then) === day(new Date(Date.now() + ahead));
    return today ? `at ${clock(then)}` : `on ${day(then, { weekday: 'long' })} at ${clock(then)}`;
};

// "8:00 PM", with the short name of the day in front when that is not today.
const shortWhen = date => {
    const then = new Date(date);
    return day(then) === day(new Date(Date.now() + ahead)) ? clock(then) : `${day(then, { weekday: 'short' })} ${clock(then)}`;
};

// What the player shows while nothing is on: the programmes that come next, as on the card that stream links get.
function comingUp(programmes) {
    if (!programmes.length)
        return 'Nothing is on right now.';
    const list = document.createElement('ol');
    for (const programme of programmes) {
        const name = document.createElement('span');
        name.append(Object.assign(document.createElement('strong'), { textContent: programme.title }));
        if (programme.detail)
            name.append(Object.assign(document.createElement('small'), { textContent: programme.detail }));
        const row = document.createElement('li');
        row.append(Object.assign(document.createElement('time'), { dateTime: programme.start, textContent: programme.when }), name);
        list.append(row);
    }
    const card = Object.assign(document.createElement('div'), { className: 'coming-up' });
    card.append(Object.assign(document.createElement('h2'), { textContent: 'Coming up next' }), list);
    return card;
}

// Where the programme is right now, in seconds from its start.
const livePosition = () => (Date.now() + ahead - Date.parse(current.start)) / 1000;

async function refresh() {
    clearTimeout(timer);
    let state;
    try {
        const response = await fetch('/api/tv');
        if (!response.ok)
            throw new Error();
        state = await response.json();
    } catch {
        timer = setTimeout(refresh, 5000);
        return;
    }
    ahead = Date.parse(state.serverTime) - Date.now();

    if (state.current) {
        if (state.current.id !== current?.id) {
            current = state.current;
            player.load(current.mediaId, { startAt: livePosition() });
        }
        listed = null;
    } else {
        // Nothing is on. The player names what comes next, and names it anew when that changes.
        const coming = (state.upcoming ?? []).map(programme => ({ ...programme, when: shortWhen(programme.start) }));
        const names = JSON.stringify(coming);
        if (current || listed !== names)
            player.showMessage(comingUp(coming));
        current = null;
        listed = names;
    }
    title.textContent = current?.title ?? channel;
    times.textContent = current ? `${clock(current.start)} to ${clock(current.end)}${current.isRepeat ? ' · Repeat' : ''}` : '';
    next.textContent = state.next ? `Next ${when(state.next.start)}: ${state.next.title}` : '';

    // Look again when the programme changes, and now and then in case the admin changed the plan.
    const change = Math.min(...[current?.end, state.next?.start].filter(Boolean).map(t => Date.parse(t) - Date.now() - ahead));
    timer = setTimeout(refresh, Math.min(Math.max(change + 300, 1000), 30_000));
}

// TV is live: after a pause, or when playback drifts, jump back to where the programme is now.
setInterval(() => {
    if (!current || !player.playing || !player.duration)
        return;
    const live = livePosition();
    if (live < player.duration - 1 && Math.abs(player.currentTime - live) > 4)
        player.seek(live);
}, 2000);

refresh();
