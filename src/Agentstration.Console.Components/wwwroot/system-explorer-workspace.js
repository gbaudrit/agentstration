export function observeWorkspace(rootId, callback) {
    const root = document.getElementById(rootId);
    if (!root) return { dispose() {} };
    const properties = { library: '--explorer-library-width', inspector: '--explorer-inspector-width', bottom: '--explorer-bottom-height' };
    let drag;
    let disposed = false;
    const bounds = pane => {
        const style = getComputedStyle(root);
        const stage = root.querySelector('.explorer-stage');
        const left = stage?.classList.contains('has-library') ? parseFloat(style.getPropertyValue(properties.library)) : 0;
        const right = stage?.classList.contains('has-selection') ? parseFloat(style.getPropertyValue(properties.inspector)) : 0;
        const minimum = pane === 'library' ? 200 : pane === 'inspector' ? 280 : 120;
        const limit = pane === 'library' ? Math.min(520, root.clientWidth - right - 360)
            : pane === 'inspector' ? Math.min(640, root.clientWidth - left - 360)
            : Math.min(600, root.classList.contains('is-maximized') ? root.clientHeight - (root.querySelector('.explorer-commandbar')?.clientHeight ?? 60) - 240 : 600);
        return [minimum, Math.max(minimum, limit)];
    };
    const set = (handle, pane, value) => {
        const [minimum, maximum] = bounds(pane);
        const size = Math.round(Math.max(minimum, Math.min(maximum, value)));
        root.style.setProperty(properties[pane], `${size}px`);
        handle.setAttribute('aria-valuenow', String(size));
        handle.setAttribute('aria-valuemax', String(maximum));
        return size;
    };
    const commit = (pane, size) => { if (!disposed) void callback.invokeMethodAsync('ResizePane', pane, size).catch(() => {}); };
    const finish = cancelled => {
        if (!drag) return;
        const current = drag; drag = undefined;
        root.classList.remove('is-resizing');
        if (cancelled) set(current.handle, current.pane, current.start);
        else commit(current.pane, current.size);
        if (current.handle.hasPointerCapture(current.pointer)) current.handle.releasePointerCapture(current.pointer);
    };
    const down = event => {
        const handle = event.target.closest?.('[data-resize-pane]');
        if (!handle || !root.contains(handle) || event.button !== 0 || drag) return;
        const pane = handle.dataset.resizePane;
        if (!properties[pane] || pane !== 'bottom' && root.clientWidth <= 1100) return;
        event.preventDefault();
        const start = parseFloat(getComputedStyle(root).getPropertyValue(properties[pane]));
        drag = { handle, pane, pointer: event.pointerId, coordinate: pane === 'bottom' ? event.clientY : event.clientX, start, size: start };
        handle.focus({ preventScroll: true });
        handle.setPointerCapture(event.pointerId);
        root.classList.add('is-resizing');
    };
    const move = event => {
        if (!drag || drag.pointer !== event.pointerId) return;
        const delta = (drag.pane === 'bottom' ? event.clientY : event.clientX) - drag.coordinate;
        drag.size = set(drag.handle, drag.pane, drag.start + delta * (drag.pane === 'library' ? 1 : -1));
    };
    const up = event => { if (drag?.pointer === event.pointerId) finish(false); };
    const cancel = event => { if (drag?.pointer === event.pointerId) finish(true); };
    const keys = event => {
        if (event.key === 'Escape' && drag) { event.preventDefault(); event.stopPropagation(); finish(true); return; }
        const handle = event.target.closest?.('[data-resize-pane]');
        if (!handle || !root.contains(handle)) return;
        const pane = handle.dataset.resizePane;
        if (!properties[pane]) return;
        const [minimum, maximum] = bounds(pane);
        const current = parseFloat(getComputedStyle(root).getPropertyValue(properties[pane]));
        let size;
        if (event.key === 'Home') size = minimum;
        else if (event.key === 'End') size = maximum;
        else if (pane === 'bottom' && ['ArrowUp', 'ArrowDown'].includes(event.key)) size = current + (event.key === 'ArrowUp' ? 10 : -10);
        else if (pane !== 'bottom' && ['ArrowLeft', 'ArrowRight'].includes(event.key)) size = current + (event.key === 'ArrowRight' ? 10 : -10) * (pane === 'library' ? 1 : -1);
        if (size === undefined) return;
        event.preventDefault(); event.stopPropagation(); commit(pane, set(handle, pane, size));
    };
    root.addEventListener('pointerdown', down);
    root.addEventListener('pointermove', move);
    root.addEventListener('pointerup', up);
    root.addEventListener('pointercancel', cancel);
    root.addEventListener('lostpointercapture', cancel);
    root.addEventListener('keydown', keys);
    return { dispose() {
        disposed = true; finish(true);
        root.removeEventListener('pointerdown', down); root.removeEventListener('pointermove', move);
        root.removeEventListener('pointerup', up); root.removeEventListener('pointercancel', cancel);
        root.removeEventListener('lostpointercapture', cancel); root.removeEventListener('keydown', keys);
    } };
}
