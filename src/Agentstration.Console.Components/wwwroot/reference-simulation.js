export function readReferenceSample(textarea, maxLength) {
    const value = textarea.value;
    if (value.length > maxLength) return null;

    return { content: value.length ? DotNet.createJSStreamReference(new Blob([value])) : null };
}
