# Agent information bindings

[#1744](https://github.com/gbaudrit/agentstration/issues/1744) · [#1745](https://github.com/gbaudrit/agentstration/issues/1745) · [41a8bf0d](https://github.com/gbaudrit/agentstration/commit/41a8bf0d91617319b97877be0daa209b1fea346f)

Instance → /agents/new → Identity → Knowledge → Preview Tools. EN and FR desktop 1440 × 1000 and FR mobile 390 × 844.

I added library, chose default/investigations-local, selected catalog and used Space on catalogContext. The focus ring, localized switch label, operation list and removal buttons were visible. Preview before entering an identity reported unavailability. After entering an identity the EN preview resolved library_documentation_catalog. The YAML view retained the operation and provider selection. With a valid identity a required unbound need showed only the generic FR availability alert. Making the same need optional and retrying removed the alert and left an empty list with no result text. No Tool was exposed for it. Using Apply to form on a disposable YAML draft, I also added a private durable notes Store requirement with the published local profile and per-initiator policy. The same interactive preview then displayed notes_list alongside library_documentation_catalog (en-private). No private Store was provisioned during this preview.

## Required checks after correction

- [#2657](https://github.com/gbaudrit/agentstration/issues/2657) — Distinguish missing required input from an empty optional result and verify recovery.
- [#2651](https://github.com/gbaudrit/agentstration/issues/2651) — Port the shared mobile navigation fix from #2631 / #2642 and recheck the first link and context picker.

## Limits

No model-backed save or Run. Component coverage includes saved Knowledge and private-memory aliases and a pinned release. Check the mobile binding summary and both preview outcomes again after correction. Keyboard, focus and semantic checks do not replace a screen-reader session.

## Selected observations

![Agent information bindings · fr-selection](fr-selection.png)

![Agent information bindings · fr-unresolved](fr-unresolved.png)

![Agent information bindings · fr-optional](fr-optional.png)

![Agent information bindings · en-identified](en-identified.png)

## All captures

- [en-feedback.png](en-feedback.png)
- [en-identified.png](en-identified.png)
- [en-private.png](en-private.png)
- [en-selection.png](en-selection.png)
- [fr-optional.png](fr-optional.png)
- [fr-selection.png](fr-selection.png)
- [fr-unbound.png](fr-unbound.png)
- [fr-unresolved.png](fr-unresolved.png)
