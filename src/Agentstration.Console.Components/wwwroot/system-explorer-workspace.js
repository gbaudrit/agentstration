export function observeWorkspace(rootId, callback) {
    const root = document.getElementById(rootId);
    if (!root) return { dispose() {} };
    const properties = { library: '--explorer-library-width', inspector: '--explorer-inspector-width', bottom: '--explorer-bottom-height' };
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
    return observePanes(root, handle => {
        const pane = handle.dataset.resizePane;
        const property = properties[pane];
        if (!property) return null;
        return {
            vertical: pane === 'bottom',
            direction: pane === 'library' ? 1 : -1,
            pointerEnabled: pane === 'bottom' || root.clientWidth > 1100,
            read: () => parseFloat(getComputedStyle(root).getPropertyValue(property)),
            bounds: () => bounds(pane),
            write: size => root.style.setProperty(property, `${size}px`),
            commit: size => { void callback.invokeMethodAsync('ResizePane', pane, size).catch(() => {}); },
        };
    });
}

export function observeRelationshipMap(rootId) {
    const root = document.getElementById(rootId);
    if (!root) return { dispose() {} };
    return observePanes(root, handle => {
        const stage = handle.closest('.relationship-map-body');
        const links = handle.dataset.resizePane === 'map-links';
        const panel = stage?.querySelector(links ? '.relationship-map-list' : '.relationship-map-detail');
        if (!stage || !panel || handle.offsetWidth === 0) return null;
        const direction = getComputedStyle(stage).direction === 'rtl' ? -1 : 1;
        const property = links ? '--map-links-width' : '--map-inspector-width';
        return {
            vertical: false,
            direction: links ? direction : -direction,
            pointerEnabled: true,
            read: () => panel.getBoundingClientRect().width,
            bounds: () => links ? [192, Math.min(480, stage.clientWidth * .32)] : [256, Math.min(640, stage.clientWidth * .42)],
            write: size => root.style.setProperty(property, `${size}px`),
        };
    }, true);
}

function observePanes(root, paneFor, syncOnFocus = false) {
    let drag;
    const locate = event => {
        const handle = event.target.closest?.('[data-resize-pane]');
        if (!handle || !root.contains(handle)) return null;
        const config = paneFor(handle);
        return config ? { handle, config } : null;
    };
    const sync = (handle, config) => {
        const [minimum, maximum] = config.bounds();
        handle.setAttribute('aria-valuemin', String(minimum));
        handle.setAttribute('aria-valuemax', String(Math.floor(maximum)));
        handle.setAttribute('aria-valuenow', String(Math.round(config.read())));
    };
    const set = (handle, config, value) => {
        const [minimum, maximum] = config.bounds();
        const size = Math.max(minimum, Math.min(Math.floor(maximum), Math.round(value)));
        config.write(size);
        handle.setAttribute('aria-valuenow', String(size));
        handle.setAttribute('aria-valuemax', String(Math.floor(maximum)));
        return size;
    };
    const finish = cancelled => {
        if (!drag) return;
        const current = drag; drag = undefined;
        root.classList.remove('is-resizing');
        if (cancelled) set(current.handle, current.config, current.start);
        else current.config.commit?.(current.size);
        if (current.handle.hasPointerCapture(current.pointer)) current.handle.releasePointerCapture(current.pointer);
    };
    const down = event => {
        const hit = locate(event);
        if (!hit || !hit.config.pointerEnabled || event.button !== 0 || drag) return;
        const { handle, config } = hit;
        event.preventDefault();
        const start = config.read();
        drag = { handle, config, pointer: event.pointerId, coordinate: config.vertical ? event.clientY : event.clientX, start, size: start };
        handle.focus({ preventScroll: true });
        handle.setPointerCapture(event.pointerId);
        root.classList.add('is-resizing');
    };
    const move = event => {
        if (!drag || drag.pointer !== event.pointerId) return;
        const delta = (drag.config.vertical ? event.clientY : event.clientX) - drag.coordinate;
        drag.size = set(drag.handle, drag.config, drag.start + delta * drag.config.direction);
    };
    const up = event => { if (drag?.pointer === event.pointerId) finish(false); };
    const cancel = event => { if (drag?.pointer === event.pointerId) finish(true); };
    const keys = event => {
        if (event.key === 'Escape' && drag) { event.preventDefault(); event.stopPropagation(); finish(true); return; }
        const hit = locate(event);
        if (!hit) return;
        const { handle, config } = hit;
        const [minimum, maximum] = config.bounds();
        const current = config.read();
        let size;
        if (event.key === 'Home') size = minimum;
        else if (event.key === 'End') size = maximum;
        else if (config.vertical && ['ArrowUp', 'ArrowDown'].includes(event.key)) size = current + (event.key === 'ArrowDown' ? 10 : -10) * config.direction;
        else if (!config.vertical && ['ArrowLeft', 'ArrowRight'].includes(event.key)) size = current + (event.key === 'ArrowRight' ? 10 : -10) * config.direction;
        if (size === undefined) return;
        event.preventDefault(); event.stopPropagation();
        const savedSize = set(handle, config, size);
        config.commit?.(savedSize);
    };
    const focus = event => {
        const hit = locate(event);
        if (hit) sync(hit.handle, hit.config);
    };
    root.addEventListener('pointerdown', down);
    root.addEventListener('pointermove', move);
    root.addEventListener('pointerup', up);
    root.addEventListener('pointercancel', cancel);
    root.addEventListener('lostpointercapture', cancel);
    root.addEventListener('keydown', keys);
    if (syncOnFocus) root.addEventListener('focusin', focus);
    return { dispose() {
        finish(true);
        root.removeEventListener('pointerdown', down); root.removeEventListener('pointermove', move);
        root.removeEventListener('pointerup', up); root.removeEventListener('pointercancel', cancel);
        root.removeEventListener('lostpointercapture', cancel); root.removeEventListener('keydown', keys);
        if (syncOnFocus) root.removeEventListener('focusin', focus);
    } };
}
