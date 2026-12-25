# Agent Knowledge preview after integration

**Review [#1745](https://github.com/gbaudrit/agentstration/issues/1745) · Stage [#1744](https://github.com/gbaudrit/agentstration/issues/1744) · [c96a5264](https://github.com/gbaudrit/agentstration/commit/c96a526479fb5d914bbab546edba6f929cf27161)**

The required and optional paths now give distinct, actionable results. The local binding identity remains available on phones. The first navigation link is reachable by touch and keyboard. These checks support resolving [#2657](https://github.com/gbaudrit/agentstration/issues/2657) and the Agent portion of [#2651](https://github.com/gbaudrit/agentstration/issues/2651). **Maintainer UX acceptance is pending.**

The integrated revision has the same tree as [#2658](https://github.com/gbaudrit/agentstration/pull/2658) at `406f5a13`. I used the local Release Console, Chromium 154 and disposable Development fixtures in `/instance`. The route was `/agents/new` → Identity → Knowledge → Preview Tools. The [original walkthrough](https://github.com/gbaudrit/agentstration/blob/7ebe2f64aa45f48c0f0d444b8900f53623131b38/docs/ux/evidence/1677/1745/README.md) records the findings on `41a8bf0d`.

## Preview and recovery

| Viewport | Missing required binding | Optional preview | Bound preview |
|---|---|---|---|
| English, 1440 × 1000 | [Instruction](en-required.png) | [No Tools](en-empty.png) | [Catalog and context](en-recovery.png) |
| French, 1440 × 1000 | [Instruction](fr-desktop-required.png) | [No Tools](fr-desktop-empty.png) | [Catalog and context](fr-desktop-recovery.png) |
| English, 360 × 800 | [Instruction](en-mobile-required.png) | [No Tools](en-mobile-empty.png) | [Selection](en-mobile-selection.png) · [Catalog](en-mobile-recovery.png) |
| French, 390 × 844 | [Instruction](fr-required.png) | [No Tools](fr-empty.png) | [Selection](fr-selection.png) · [Catalog](fr-recovery.png) |

1. With an Agent identity and the prefix `library`, turning on Required while unbound displayed a localized instruction with the `alert` role and disabled Preview. In an earlier [control without an Agent identity](en-no-identity.png), a preview failure had produced the separate availability alert. Editing the requirement cleared that message. No service outage was induced.
2. Switching Required off enabled Preview. Submitting the unbound need produced the `status` message “No Tools are exposed by this configuration.” or “Cette configuration n’expose aucun Tool.” The result disappeared after the new selection loaded.
3. I selected `default/investigations-local` and `catalog`, then enabled `catalogContext` with Space. The checked switch, localized label and focus ring were visible. Preview returned `library_documentation_catalog` on all four layouts, confirming the downstream use of the published operation. The operation description comes from the English fixture and remains English in the French preview.
4. On French desktop, changing Required removed the previous result. Clearing the binding removed the provider switch and left no stale alias. The required instruction returned and Preview was disabled.
5. On English desktop I applied a disposable YAML draft to the form with a private durable `notes` requirement using the published local profile and per-initiator identity isolation. Returning to Knowledge and previewing [showed both aliases](en-private.png), `library_documentation_catalog` and `notes_list`. I did not save an Agent or start a Run.

The native select shortens the visible value on narrow screens. The full namespace and name appear directly below it. The field has an associated label and references the help text with `aria-describedby`. The narrow operation selector also clips its placeholder. The selected operation and its removal action remain readable in their own row.

## Mobile navigation and cancellation

| Viewport | Top controls | First bottom link | Observed outcome |
|---|---|---|---|
| French, 390 px | Menu x=12–48, [context picker](fr-context.png) starts at x=82 | [Vue d’ensemble](fr-navigation.png) at (12, 797), 50 × 38 px | A tap opened the [unsaved changes dialog](fr-leave.png). Escape preserved the preview and restored focus to the link. |
| English, 360 px | Menu x=12–48, context picker starts at x=56 | [Overview](en-navigation.png) at (12, 753), 50 × 38 px | Enter opened the [confirmation](en-leave.png). Choosing Discard for this disposable draft reached Platform overview. |

After scrolling, the first link, menu and picker each received a hit at their center. The Platform footer and group headings were hidden. The document width matched each viewport. On the French phone, tapping the menu changed the navigation state and tapping the context picker opened and closed its panel. Tab and Shift+Tab restored a visible outline on the first link.

These checks cover the changed interactions and the shared navigation on this route. Keyboard and semantic inspection do not establish full screen-reader compatibility. The initial local page load exceeded the automation wait while the application started. The form then became interactive and the walkthrough completed. No reusable journey was added.
