export function attachCtrlWheelZoom(element, dotNetReference) {
    let pendingDelta = 0;
    let animationFrame = 0;

    const flush = () => {
        animationFrame = 0;
        const delta = pendingDelta;
        pendingDelta = 0;
        if (delta !== 0) {
            void dotNetReference.invokeMethodAsync('ApplyCtrlWheelZoom', delta);
        }
    };

    const onWheel = event => {
        if (!event.ctrlKey) return;

        event.preventDefault();
        event.stopPropagation();
        pendingDelta += event.deltaY;
        if (animationFrame === 0) {
            animationFrame = requestAnimationFrame(flush);
        }
    };

    let collectionDrag = null;
    let suppressCollectionClick = false;
    const startCollectionDrag = event => {
        suppressCollectionClick = false;
        const handle = event.target.closest('[data-collection-step]');
        if (!handle || event.button !== 0 || !event.isPrimary) return;
        event.stopPropagation();
        collectionDrag = { step: handle.dataset.collectionStep, pointerId: event.pointerId,
            x: event.clientX, y: event.clientY };
    };

    const finishCollectionDrag = event => {
        if (!collectionDrag || collectionDrag.pointerId !== event.pointerId) return;
        const drag = collectionDrag;
        collectionDrag = null;
        if (Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < 6) return;
        const target = document.elementFromPoint(event.clientX, event.clientY);
        const resource = target?.closest('[data-collection-resource]');
        if (!resource || !element.contains(resource)) return;
        suppressCollectionClick = true;
        const unit = target.closest('[data-collection-unit]')?.dataset.collectionUnit ?? null;
        void dotNetReference.invokeMethodAsync('CompleteCollectionBinding', drag.step, Number(resource.dataset.collectionResource), unit);
    };

    const cancelCollectionDrag = () => { collectionDrag = null; };
    const handleClick = event => {
        if (!suppressCollectionClick) return;
        suppressCollectionClick = false;
        event.preventDefault();
        event.stopPropagation();
    };

    element.addEventListener('pointerdown', startCollectionDrag, true);
    document.addEventListener('pointerup', finishCollectionDrag, true);
    document.addEventListener('pointercancel', cancelCollectionDrag);
    element.addEventListener('click', handleClick, true);
    element.addEventListener('wheel', onWheel, { passive: false });

    return {
        dispose() {
            element.removeEventListener('wheel', onWheel);
            element.removeEventListener('pointerdown', startCollectionDrag, true);
            document.removeEventListener('pointerup', finishCollectionDrag, true);
            document.removeEventListener('pointercancel', cancelCollectionDrag);
            element.removeEventListener('click', handleClick, true);
            if (animationFrame !== 0) cancelAnimationFrame(animationFrame);
        }
    };
}
