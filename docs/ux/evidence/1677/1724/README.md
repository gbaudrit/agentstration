# Acquisition and Projections

[#1723](https://github.com/gbaudrit/agentstration/issues/1723) · [#1724](https://github.com/gbaudrit/agentstration/issues/1724) · [41a8bf0d](https://github.com/gbaudrit/agentstration/commit/41a8bf0d91617319b97877be0daa209b1fea346f)

Instance → /stores/common-documentation, /data-projections → create → reference-en and reference-fr → Projections, /data-sources/investigation-reference → Acquisitions. EN desktop 1440 × 960 and FR mobile 390 × 844.

Checking freshness returned a localized No publication status. The producer form exposed labels and the default 60-minute policy. With no compatible structured producer, save was disabled and Cancel worked (freshness-en / freshness-fr). I used keyboard navigation, selected a versioned offline Flow and its Data Source, saved, then enabled the Projection. Overview changed from disabled to Ready, generation 2 (editor, input, saved and enabled in EN/FR). Starting showed progress and prevented duplicate starts (accepted-en / accepted-fr). Without acquisition, the history and alert reported acquisition failure and offered details (missing-en / missing-fr). Three focused Release component tests passed with no skips, covering refresh of only the selected feed and timeout recovery by observing the pending publication without resubmission in both cultures. I started an acquisition in the Console with the local AWP Worker (acquiring-fr / acquisition-fr). The documented knowledge-memory-offline fixture produced zero artifacts. Retrying both Projections changed the cause from knowledge_projection_acquisition_missing to knowledge_projection_acquisition_empty and retained both attempts in history (result-en / result-fr).

## Required checks after correction

- [#2649](https://github.com/gbaudrit/agentstration/issues/2649) — Localize readiness, activation and missing or empty acquisition causes. Recheck EN and FR with the original input identifier.
- [#2651](https://github.com/gbaudrit/agentstration/issues/2651) — Port the shared mobile navigation fix from #2631 / #2642 and recheck the first link and context picker.

## Limits

The local direct-result fixture cannot exercise a successful structured producer mapping. Stale refresh and publication timeout coverage relies on component tests. The shared mobile platform indicator overlaps the bottom navigation at 390 × 844. Recheck when the #2631 / #2642 shell correction is present. Keyboard and DOM checks do not establish screen-reader behavior.

## Selected observations

![Acquisition and Projections · saved-fr](saved-fr.png)

![Acquisition and Projections · missing-fr](missing-fr.png)

![Acquisition and Projections · acquisition-fr](acquisition-fr.png)

![Acquisition and Projections · result-fr](result-fr.png)

## All captures

- [accepted-en.png](accepted-en.png)
- [accepted-fr.png](accepted-fr.png)
- [acquiring-fr.png](acquiring-fr.png)
- [acquisition-fr.png](acquisition-fr.png)
- [editor-en.png](editor-en.png)
- [editor-fr.png](editor-fr.png)
- [enabled-en.png](enabled-en.png)
- [enabled-fr.png](enabled-fr.png)
- [freshness-en.png](freshness-en.png)
- [freshness-fr.png](freshness-fr.png)
- [input-en.png](input-en.png)
- [input-fr.png](input-fr.png)
- [missing-en.png](missing-en.png)
- [missing-fr.png](missing-fr.png)
- [result-en.png](result-en.png)
- [result-fr.png](result-fr.png)
- [saved-en.png](saved-en.png)
- [saved-fr.png](saved-fr.png)
