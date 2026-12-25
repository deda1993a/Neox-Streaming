import { Player } from './player.js';

const root = document.getElementById('player');
const id = root.dataset.media;
const key = `neox:position:${id}`;
const player = new Player(root, { quickJumps: root.dataset.quickJumps === 'on' });

// Picks up where this browser stopped watching, unless that was near the start or the end.
const stored = parseFloat(localStorage.getItem(key) ?? '0');
await player.load(id, { startAt: stored > 30 ? stored : 0 });
if (stored > player.duration - 60)
    player.seek(0);

setInterval(() => {
    if (player.playing && player.currentTime > 0)
        localStorage.setItem(key, player.currentTime.toFixed(1));
}, 5000);

player.addEventListener('ended', () => {
    localStorage.removeItem(key);
    if (root.dataset.next)
        location.href = root.dataset.next;
});
