// Tells the server that this viewer has the site open. It downloads video only while somebody does.
function ping() {
    fetch('/api/presence', { method: 'POST' })
        .then(response => {
            if (response.status === 401)
                location.reload(); // Logged out somewhere else.
        })
        .catch(() => { });
}

setInterval(ping, 30_000);
document.addEventListener('visibilitychange', () => {
    if (!document.hidden)
        ping();
});

// A form with data-confirm asks before it is sent.
document.addEventListener('submit', event => {
    const question = event.target.dataset?.confirm;
    if (question && !confirm(question))
        event.preventDefault();
});

// A button with data-copy copies the address in the field next to it.
document.addEventListener('click', async event => {
    const button = event.target.closest?.('[data-copy]');
    const field = button?.parentElement.querySelector('input');
    if (!field)
        return;
    field.select();
    try {
        await navigator.clipboard.writeText(field.value);
        button.textContent = 'Copied';
    } catch {
        button.textContent = 'Press Ctrl+C';
    }
    setTimeout(() => button.textContent = 'Copy', 2000);
});
