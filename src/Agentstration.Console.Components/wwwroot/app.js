window.agentstrationEnrollment = {
    theme: function () {
        const shell = document.querySelector(".app-shell");
        if (shell?.classList.contains("theme-dark")) {
            return "dark";
        }
        if (shell?.classList.contains("theme-light")) {
            return "light";
        }
        return null;
    },
    themedUri: function (uri) {
        const target = new URL(uri);
        const theme = window.agentstrationEnrollment.theme();
        if (theme) {
            target.searchParams.set("theme", theme);
        }
        return target.toString();
    },
    postAndOpen: function (code, uri) {
        const popup = window.open("about:blank", "_blank");
        if (!popup) {
            return false;
        }
        const targetName = `agentstration-enrollment-${Date.now()}-${Math.random().toString(16).slice(2)}`;
        popup.name = targetName;
        popup.opener = null;

        const form = document.createElement("form");
        form.method = "post";
        form.action = uri;
        form.target = targetName;
        form.rel = "noopener noreferrer";

        const addField = (name, value) => {
            const input = document.createElement("input");
            input.type = "hidden";
            input.name = name;
            input.value = value;
            form.appendChild(input);
        };
        addField("code", code);
        const theme = window.agentstrationEnrollment.theme();
        if (theme) {
            addField("theme", theme);
        }

        document.body.appendChild(form);
        form.submit();
        form.remove();
        return true;
    },
    copy: async function (code) {
        await navigator.clipboard.writeText(code);
    },
    open: function (uri) {
        window.open(window.agentstrationEnrollment.themedUri(uri), "_blank", "noopener,noreferrer");
    }
};

window.agentstrationRuns = {
    focusStatusAfterStop: function (runner) {
        // Do not move focus if the user has already moved to another control.
        if (document.activeElement !== document.body) return;
        const status = runner?.querySelector(".resource-header .status-indicator");
        if (!status) return;
        status.tabIndex = -1;
        status.focus();
    }
};

// Native Tab scrolling can leave a partly visible control clipped by the comparison frame.
document.addEventListener("focusin", event => {
    const control = event.target;
    if (control instanceof HTMLElement && control.matches(".comparison-table-frame :focus-visible")) {
        control.scrollIntoView({ block: "nearest", inline: "nearest", container: "nearest" });
    }
});

window.agentstrationDataSources = {
    focusTab: function (element) {
        if (!(element instanceof HTMLElement)) {
            return;
        }
        element.focus({ preventScroll: true });
        element.scrollIntoView({ block: "nearest", inline: "nearest" });
    }
};

window.agentstrationDataSources.openDesigner = function (uri) {
    window.open(uri, "_blank", "noopener,noreferrer");
};

window.agentstrationDataSources.bindMappingFocus = function (editor) {
    editor.addEventListener("change", ({ target }) => {
        if (!editor.hasAttribute("data-preview-enabled") || target !== document.activeElement ||
            !target.matches('input[type="checkbox"][data-field-path]')) return;
        preservePreviewFocus(editor, target);
    });
};

document.addEventListener("click", event => {
    const target = event.target.closest?.("button[data-preserve-preview-focus]");
    if (!target || target !== document.activeElement || target.matches(":disabled")) return;
    const editor = target.closest("fieldset.resource-definition-fields");
    if (editor) preservePreviewFocus(editor, target);
}, true);

document.addEventListener("change", ({ target }) => {
    if (target !== document.activeElement || !target.matches?.("select[data-preserve-preview-focus]") ||
        !target.value || target.matches(":disabled")) return;
    // The acquisition picker locks only the select, not its surrounding fieldset.
    preservePreviewFocus(target, target, window.location.href);
}, true);

function preservePreviewFocus(editor, target, previewUrl) {
    // A preview temporarily disables the editor, which blurs its active control.
    const interactions = new AbortController();
    const cancel = () => {
        observer.disconnect();
        interactions.abort();
    };
    const observer = new MutationObserver(records => {
        if (!editor.isConnected || !editor.contains(target)) return cancel();
        if (editor.disabled || !records.some(record => record.attributeName === "disabled")) return;
        cancel();
        if (previewUrl && (window.location.href !== previewUrl || target.closest("[hidden],[inert]"))) return;
        if (document.activeElement === document.body && !target.matches(":disabled"))
            target.focus({ preventScroll: true });
    });
    observer.observe(editor, { attributes: true, attributeFilter: ["disabled"] });
    // Watch only the editor's ancestry for removal during navigation.
    for (let parent = editor.parentElement; parent; parent = parent.parentElement)
        observer.observe(parent, { childList: true });
    if (previewUrl) {
        window.navigation?.addEventListener("navigate", cancel, { signal: interactions.signal });
        for (const event of ["hashchange", "popstate", "pagehide"])
            window.addEventListener(event, cancel, { signal: interactions.signal });
    }
    for (const event of ["keydown", "pointerdown", "focusin"])
        document.addEventListener(event, cancel, { capture: true, signal: interactions.signal });
}

window.agentstrationDataSources.bindTransformationCreator = function (element) {
    element.addEventListener("keydown", function (event) {
        if (event.key !== "Enter" || !(event.target instanceof HTMLInputElement)) return;
        event.preventDefault();
        const create = element.querySelector('[data-action="create-transformation"]');
        if (create && !create.disabled) create.click();
    });
};

// Monaco's AMD bundle requests its stylesheet without waiting for it to be applied.
window.agentstrationMonaco = {
    ready: async function () {
        try {
            if (!window.monaco?.editor) {
                await new Promise((resolve, reject) => window.require(['vs/editor/editor.main'], resolve, reject));
            }

            const href = new URL('_content/BlazorMonaco/lib/monaco-editor/min/vs/editor/editor.main.css', document.baseURI).href;
            const hasStyles = () => [...document.styleSheets].some(sheet => sheet.href === href && sheet.cssRules.length > 0);
            if (hasStyles()) return true;

            const stylesheet = document.createElement('link');
            stylesheet.rel = 'stylesheet';
            stylesheet.href = href;
            try {
                await new Promise((resolve, reject) => {
                    stylesheet.onload = resolve;
                    stylesheet.onerror = reject;
                    document.head.append(stylesheet);
                });
                if (hasStyles()) return true;
            } catch {
                // The plain-text editor is available when the stylesheet cannot be loaded.
            }
            stylesheet.remove();
        } catch {
            // The editor script or stylesheet may be unavailable.
        }
        return false;
    }
};
