const frames = new WeakMap();

// An opted-in footer groups its controls into flex items. Read their current
// order on Tab so resizing an open dialog never has to move or refocus nodes.
function footerTabOrder(dialog, stops) {
    const footer = dialog.querySelector("[data-modal-flex-footer]");
    if (!footer || footer.childElementCount < 2) return stops;

    const groups = Array.from(footer.children, group => ({
        order: Number(getComputedStyle(group).order),
        controls: stops.filter(stop => group.contains(stop))
    }));
    if (groups.every((group, i) => i === 0 || groups[i - 1].order <= group.order)) return stops;

    return [
        ...stops.filter(stop => !footer.contains(stop)),
        ...groups.sort((a, b) => a.order - b.order).flatMap(group => group.controls)
    ];
}

export function openDialog(dialog) {
    if (!(dialog instanceof HTMLDialogElement) || frames.has(dialog)) return;
    const previous = document.activeElement;
    const cancel = event => {
        event.preventDefault();
        if (dialog.getAttribute("aria-busy") !== "true") dialog.querySelector("[data-modal-close]")?.click();
    };
    const keydown = event => {
        if (event.key !== "Tab") return;
        const focusable = [...dialog.querySelectorAll('button:not(:disabled):not([hidden]),input:not(:disabled),select:not(:disabled),textarea:not(:disabled),a[href],summary,[tabindex="0"]')]
            .filter(element => element.getClientRects().length > 0);
        const ordered = footerTabOrder(dialog, focusable);
        const first = ordered[0], last = ordered.at(-1);
        if (!first) { event.preventDefault(); dialog.focus(); return; }
        if (event.shiftKey && (document.activeElement === first || document.activeElement === dialog)) {
            event.preventDefault(); last.focus();
        } else if (!event.shiftKey && (document.activeElement === last || document.activeElement === dialog)) {
            event.preventDefault(); first.focus();
        } else if (ordered !== focusable && !event.ctrlKey && !event.metaKey && !event.altKey) {
            // Also support browsers without CSS reading-flow.
            const current = ordered.indexOf(document.activeElement);
            if (current < 0) return;
            const next = ordered[current + (event.shiftKey ? -1 : 1)];
            event.preventDefault();
            next.focus();
        }
    };
    const backdrop = event => {
        if (event.target !== dialog || dialog.getAttribute("aria-busy") === "true") return;
        const bounds = dialog.getBoundingClientRect();
        if (event.clientX < bounds.left || event.clientX > bounds.right || event.clientY < bounds.top || event.clientY > bounds.bottom)
            dialog.querySelector("[data-modal-close]")?.click();
    };
    dialog.addEventListener("click", backdrop);
    dialog.addEventListener("cancel", cancel);
    dialog.addEventListener("keydown", keydown);
    frames.set(dialog, { previous, cancel, keydown, backdrop });
    dialog.showModal();
    return { dispose() { disposeDialog(dialog); } };
}

export function disposeDialog(dialog) {
    const frame = frames.get(dialog);
    if (!frame) return;
    dialog.removeEventListener("click", frame.backdrop);
    dialog.removeEventListener("cancel", frame.cancel);
    dialog.removeEventListener("keydown", frame.keydown);
    if (dialog.open) dialog.close();
    if (frame.previous instanceof HTMLElement && frame.previous.isConnected) frame.previous.focus();
    frames.delete(dialog);
}
