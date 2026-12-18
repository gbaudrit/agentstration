import { copyText } from "../Agentstration.Web.Components/resource-ui.js";

export async function copyCapture(streamReference) {
    const bytes = await streamReference.arrayBuffer();
    await copyText(new TextDecoder().decode(bytes));
}

export async function downloadCapture(streamReference) {
    const bytes = await streamReference.arrayBuffer();
    const url = URL.createObjectURL(new Blob([bytes], { type: 'text/plain;charset=utf-8' }));
    const link = document.createElement('a');
    link.href = url;
    link.download = 'tool-response.txt';
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}
