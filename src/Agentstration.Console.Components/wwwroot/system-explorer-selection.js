export function focusSelection(element) {
    element.querySelector('[data-selection-close]')?.focus({ preventScroll: true });
}
export function observeSelection(element) {
    const previous = document.activeElement;
    const escape = event => {
        if (event.key !== 'Escape' || event.defaultPrevented) return;
        event.preventDefault(); event.stopPropagation();
        element.querySelector('[data-selection-close]')?.click();
    };
    // Keep details inside the remaining viewport even when the page header and
    // filters occupy the upper half of the screen. Nested modal scrolling counts.
    const measure = () => {
        const space = `${Math.max(0, window.innerHeight - Math.max(0, element.getBoundingClientRect().top) - 16)}px`;
        if (element.style.getPropertyValue('--explorer-inspector-space') !== space)
            element.style.setProperty('--explorer-inspector-space', space);
    };
    const resize = new ResizeObserver(measure);
    resize.observe(element);
    window.addEventListener('scroll', measure, { passive: true, capture: true });
    window.addEventListener('resize', measure, { passive: true });
    measure();
    element.addEventListener('keydown', escape);
    focusSelection(element);
    return { dispose() {
        resize.disconnect();
        window.removeEventListener('scroll', measure, true);
        window.removeEventListener('resize', measure);
        element.removeEventListener('keydown', escape);
        if (previous instanceof HTMLElement && previous.isConnected) previous.focus({ preventScroll: true });
    } };
}
