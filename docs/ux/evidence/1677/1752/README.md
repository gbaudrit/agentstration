# Portable Knowledge Packs

[#1751](https://github.com/gbaudrit/agentstration/issues/1751) · [#1752](https://github.com/gbaudrit/agentstration/issues/1752) · [41a8bf0d](https://github.com/gbaudrit/agentstration/commit/41a8bf0d91617319b97877be0daa209b1fea346f)

Instance → /packs → install archive → Storage binding → installation receipt. EN desktop 1440 × 960 and FR mobile 390 × 844.

Two disposable local Knowledge Packs required documentation-storage. Missing configuration disabled installation (required-en / required-fr). The labelled selector enabled Install after explicit selection (selected-en). On mobile I checked keyboard focus, Tab and Escape, which restored focus to the opener. Reopening allowed installation. Two Storages called Investigation storage had distinct keys in the same scope. Changing the mobile selection between default/investigation-storage and default/investigation-backup produced byte-identical selected-fr and backup-fr images (SHA-256 28c3d4bfac529d6b5fdfdf433a5ff83670237ee1ab3c72a8cb9536e4906c6be3). Only after committing could I verify the distinct installed bindings, backup on desktop and storage on mobile (receipt-en / receipt-fr). The catalog listed two managed resources for the first installation (installed-en). Three Release component cases passed without skips for explicit selection, scoped installation and unavailable targets with kind, owner and paging constraints.

## Required checks after correction

- [#2647](https://github.com/gbaudrit/agentstration/issues/2647) — Show the full chosen Storage identity and resource paths before installation.
- [#2651](https://github.com/gbaudrit/agentstration/issues/2651) — Port the shared mobile navigation fix from #2631 / #2642 and recheck the first link and context picker.

## Limits

Unavailable targets were checked at component level. The installation dialog provided visible feedback but no live status announcement was verified. The shared mobile platform indicator overlaps the bottom navigation at 390 × 844. Recheck when the #2631 / #2642 shell correction is present. Keyboard and DOM checks do not establish screen-reader behavior.

## Selected observations

![Portable Knowledge Packs · selected-fr](selected-fr.png)

![Portable Knowledge Packs · backup-fr](backup-fr.png)

![Portable Knowledge Packs · receipt-fr](receipt-fr.png)

![Portable Knowledge Packs · receipt-en](receipt-en.png)

## All captures

- [backup-fr.png](backup-fr.png)
- [installed-en.png](installed-en.png)
- [receipt-en.png](receipt-en.png)
- [receipt-fr.png](receipt-fr.png)
- [required-en.png](required-en.png)
- [required-fr.png](required-fr.png)
- [selected-en.png](selected-en.png)
- [selected-fr.png](selected-fr.png)
