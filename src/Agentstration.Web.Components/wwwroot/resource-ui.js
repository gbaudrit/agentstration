export async function copyText(value) {
    await navigator.clipboard.writeText(value);
}

const readerFocus = new WeakMap();

export function updateNotificationReader(area) {
    const dialog = area?.closest("dialog");
    if (!dialog) return;

    if (!readerFocus.has(dialog)) {
        readerFocus.set(dialog, dialog.querySelector(":focus"));
        dialog.addEventListener("focusin", event => readerFocus.set(dialog, event.target));
        return;
    }

    area.scrollTop = 0;
    // Removing a focused action leaves the next arrow key outside the dialog.
    const previous = readerFocus.get(dialog);
    if (previous && !previous.isConnected && document.activeElement === document.body && dialog.matches(":modal")) {
        area.focus({ preventScroll: true });
    }
}
