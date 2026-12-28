export function focusSelection(element) {
    element.querySelector('[data-selection-close]')?.focus({ preventScroll: true });
    if (!element.closest('dialog')) element.closest('.explorer-stage')?.scrollIntoView({ block: 'nearest', behavior: 'instant' });
}
export function observeSelection(element) {
    let previous = document.activeElement;
    while (previous?.shadowRoot?.activeElement) previous = previous.shadowRoot.activeElement;
    const escape = event => {
        if (event.key !== 'Escape' || event.defaultPrevented) return;
        event.preventDefault(); event.stopPropagation();
        element.querySelector('[data-selection-close]')?.click();
    };
    element.addEventListener('keydown', escape);
    focusSelection(element);
    return { dispose() {
        element.removeEventListener('keydown', escape);
        if (previous?.isConnected && typeof previous.focus === 'function') previous.focus({ preventScroll: true });
    } };
}
