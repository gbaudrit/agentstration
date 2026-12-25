# Governed Knowledge operations

[#1737](https://github.com/gbaudrit/agentstration/issues/1737) · [#1738](https://github.com/gbaudrit/agentstration/issues/1738) · [41a8bf0d](https://github.com/gbaudrit/agentstration/commit/41a8bf0d91617319b97877be0daa209b1fea346f)

Instance → /knowledge/definitions/investigations → Versions and bindings → Review Tool offer. EN and FR desktop 1440 × 1000 and mobile 390 × 844.

I reviewed per-unit operations, toggles, qualified names and caller schema controls. A leading digit caused a localized alert and disabled Publish. I changed the selected list alias to catalog, published it and verified library_documentation_catalog in the Agent wizard. The old FR session rejected the stale offer and removed the publish action. A fresh FR review of the published offer displayed documentation_1draft, invalid-name feedback and “Offre de Tools publiée.” at the same time before submission. The final invalid draft was discarded. At desktop width keyboard focus could scroll the beginning of the validation message out of view. On mobile, nested cards left only a short fragment of the description visible.

## Required checks after correction

- [#2653](https://github.com/gbaudrit/agentstration/issues/2653) — Keep focus and validation text visible in nested binding details.
- [#2655](https://github.com/gbaudrit/agentstration/issues/2655) — Distinguish a draft from successful publication and recheck stale review rejection.
- [#2651](https://github.com/gbaudrit/agentstration/issues/2651) — Port the shared mobile navigation fix from #2631 / #2642 and recheck the first link and context picker.

## Limits

Only local fixture offers and list exposure were exercised interactively. Snapshot selection uses component evidence. The stale tab was reopened to recover. Keyboard, focus and semantic checks do not replace a screen-reader session.

## Selected observations

![Governed Knowledge operations · en-offer-wide](en-offer-wide.png)

![Governed Knowledge operations · fr-contradiction](fr-contradiction.png)

![Governed Knowledge operations · fr-stale](fr-stale.png)

![Governed Knowledge operations · en-published](en-published.png)

## All captures

- [en-draft.png](en-draft.png)
- [en-invalid.png](en-invalid.png)
- [en-offer-mobile.png](en-offer-mobile.png)
- [en-offer-wide.png](en-offer-wide.png)
- [en-preview.png](en-preview.png)
- [en-published.png](en-published.png)
- [fr-contradiction.png](fr-contradiction.png)
- [fr-offer.png](fr-offer.png)
- [fr-stale.png](fr-stale.png)
