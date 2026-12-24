export function registerCollapsedNavigationTooltips(shell) {
    if (!(shell instanceof Element)) {
        return { dispose() {} };
    }

    const tooltip = document.createElement("div");
    tooltip.className = "sidebar-nav-tooltip";
    tooltip.setAttribute("role", "tooltip");
    tooltip.hidden = true;
    document.body.appendChild(tooltip);

    let activeTarget = null;

    const isCollapsedRail = () =>
        window.matchMedia("(min-width: 621px)").matches
        && (shell.classList.contains("sidebar-collapsed") || window.matchMedia("(max-width: 820px)").matches);

    const hide = () => {
        activeTarget = null;
        tooltip.hidden = true;
        tooltip.classList.remove("notification-overflow-tooltip");
    };

    const show = link => {
        if (!isCollapsedRail()) {
            hide();
            return;
        }

        const label = link.dataset.navTooltip;
        if (!label) return;

        activeTarget = link;
        tooltip.textContent = label;
        tooltip.hidden = false;

        const linkBounds = link.getBoundingClientRect();
        tooltip.style.left = `${Math.round(linkBounds.right + 10)}px`;
        tooltip.style.top = `${Math.round(linkBounds.top + (linkBounds.height / 2))}px`;

        const tooltipBounds = tooltip.getBoundingClientRect();
        const halfHeight = tooltipBounds.height / 2;
        const safeTop = Math.min(
            window.innerHeight - halfHeight - 8,
            Math.max(halfHeight + 8, linkBounds.top + (linkBounds.height / 2)));
        tooltip.style.top = `${Math.round(safeTop)}px`;
    };

    const findLink = target => target instanceof Element ? target.closest(".side-nav a[data-nav-tooltip]") : null;
    const findOverflow = target => target instanceof Element
        ? target.closest("[data-notification-ellipsis]") ?? target.closest(".notice-title")?.querySelector("[data-notification-ellipsis]")
        : null;
    const showOverflow = element => {
        if (element.scrollWidth <= element.clientWidth && element.scrollHeight <= element.clientHeight) {
            hide();
            return;
        }

        activeTarget = element;
        tooltip.classList.add("notification-overflow-tooltip");
        tooltip.textContent = element.textContent;
        tooltip.hidden = false;
        const bounds = element.getBoundingClientRect();
        const width = tooltip.offsetWidth;
        const height = tooltip.offsetHeight;
        tooltip.style.left = `${Math.max(8, Math.min(bounds.left, window.innerWidth - width - 8))}px`;
        tooltip.style.top = `${bounds.top >= height + 12
            ? bounds.top - height - 6
            : Math.min(bounds.bottom + 6, window.innerHeight - height - 8)}px`;
    };
    const isInside = (link, target) =>
        link instanceof Element && target instanceof Node && link.contains(target);
    const onPointerOver = event => {
        const link = findLink(event.target);
        if (link && !isInside(link, event.relatedTarget)) show(link);
        const overflow = findOverflow(event.target);
        if (overflow && !isInside(overflow, event.relatedTarget)) showOverflow(overflow);
    };
    const onPointerOut = event => {
        const link = findLink(event.target) ?? findOverflow(event.target);
        if (link && link === activeTarget && !isInside(link, event.relatedTarget)) hide();
    };
    const onFocusIn = event => {
        const link = findLink(event.target);
        if (link) show(link);
        const overflow = findOverflow(event.target);
        if (overflow) showOverflow(overflow);
    };
    const onFocusOut = event => {
        const link = findLink(event.target) ?? findOverflow(event.target);
        if (link && link === activeTarget && !isInside(link, event.relatedTarget)) hide();
    };

    const hideOverflow = () => {
        if (tooltip.classList.contains("notification-overflow-tooltip")) hide();
    };
    const onClick = event => {
        const overflow = findOverflow(event.target);
        if (event.pointerType === "touch" && overflow && !overflow.closest(".notice-title")) {
            showOverflow(overflow);
        } else {
            hideOverflow();
        }
    };
    const onKeydown = event => {
        if (event.key === "Escape") hideOverflow();
        if (event.altKey || event.ctrlKey || event.metaKey) return;
        if (event.target instanceof Element && event.target.matches('.resource-tabs [role="tab"]')
            && ["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) event.preventDefault();
    };
    shell.addEventListener("keydown", onKeydown);
    shell.addEventListener("click", onClick);
    shell.addEventListener("pointerover", onPointerOver);
    shell.addEventListener("pointerout", onPointerOut);
    shell.addEventListener("focusin", onFocusIn);
    shell.addEventListener("focusout", onFocusOut);
    window.addEventListener("resize", hide);
    window.addEventListener("scroll", hide, true);

    return {
        dispose() {
            shell.removeEventListener("keydown", onKeydown);
            shell.removeEventListener("click", onClick);
            shell.removeEventListener("pointerover", onPointerOver);
            shell.removeEventListener("pointerout", onPointerOut);
            shell.removeEventListener("focusin", onFocusIn);
            shell.removeEventListener("focusout", onFocusOut);
            window.removeEventListener("resize", hide);
            window.removeEventListener("scroll", hide, true);
            tooltip.remove();
        }
    };
}
