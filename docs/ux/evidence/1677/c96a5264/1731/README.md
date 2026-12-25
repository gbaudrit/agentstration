# Shared Knowledge · local bindings

[Review #1731](https://github.com/gbaudrit/agentstration/issues/1731) · [Stage #1730](https://github.com/gbaudrit/agentstration/issues/1730) · [c96a5264](https://github.com/gbaudrit/agentstration/commit/c96a526479fb5d914bbab546edba6f929cf27161)

On the local Release Console, open Knowledge → Library review → Versions and bindings → 1.0.0 → library-local → docs. The [first walk](../../1731/README.md) already exercised creating, correcting and publishing the one-unit definition. The correction changes local binding presentation. This pass reused that disposable publication and changed only its local binding. The separate investigations binding was left intact.

## Selection and recovery

| Action | Observed result |
|---|---|
| Open the saved binding in [English](en-borrow.png) or [French](fr-desktop.png) | The Store link resolves to common-documentation in the default namespace and instance scope. The label is associated with the selector. Its accessible description is the qualified address. |
| Select the [investigation-content profile](en-profile.png) without saving | The help now names the profile and the exact version is 1.0.0. The previously saved Store link disappears immediately. |
| [Clear the target](en-clear.png) and [save](en-unbound.png) | The description reference and old link disappear. The required unit reports that it has no target after saving. |
| [Reselect with the keyboard](en-reselect.png), enable list with Space and [save again](en-restored.png) | The identity is visible before saving. Only the matching saved Store link returns. The borrowed Store now reports “Ready to instantiate.” |

## Mobile identity and navigation

The native select still abbreviates long labels. The complete identity is visible below it without reopening or hovering. Compare [English](en-mobile.png) and [French](fr-store.png) at 390 × 844. Selecting a different [profile at 390 px](en-mobile-profile.png) and [320 px](en-narrow.png) preserved the full address. At 320 px it wraps. The first navigation link took focus, passed the center hit check and had a 50 × 38 px target. Menu and context picker had a 34 px gap at 390 px and 8 px at 320 px. No document overflow.

![Store identity in French](fr-store.png)
![Narrow profile identity in English](en-narrow.png)

## Assessment

The binding portion of [#2653](https://github.com/gbaudrit/agentstration/issues/2653) and the [#2651](https://github.com/gbaudrit/agentstration/issues/2651) shell observations passed. The [Tool panel](../1738/README.md) exercises the other portion of the nested layout. Saving reconstructs controls and focus was on the document body on return. No modal opens during this action. Interrupted and incompatible selections also rely on component evidence. No destructive definition change, assistive-technology session or second-actor publication was attempted. Explicit maintainer acceptance of this revision is pending in #1730.
