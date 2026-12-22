export async function copyText(value) {
    await navigator.clipboard.writeText(value);
}

export function scrollToTop(element) {
    if (element instanceof HTMLElement) element.scrollTop = 0;
}
