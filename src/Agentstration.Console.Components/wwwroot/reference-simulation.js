const sampleObservers = new WeakMap();

export function readReferenceSample(textarea, maxLength, observer, version) {
    sampleObservers.get(textarea)?.abort();
    const listener = new AbortController();
    sampleObservers.set(textarea, listener);
    textarea.addEventListener("input", () => {
        sampleObservers.delete(textarea);
        void observer.invokeMethodAsync("InvalidateSimulationAsync", version).catch(() => {});
    }, { once: true, signal: listener.signal });
    const value = textarea.value;
    if (value.length > maxLength) return null;

    return { content: value.length ? DotNet.createJSStreamReference(new Blob([value])) : null };
}
