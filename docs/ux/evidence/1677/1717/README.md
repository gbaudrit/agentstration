# Store management

[#1716](https://github.com/gbaudrit/agentstration/issues/1716) · [#1717](https://github.com/gbaudrit/agentstration/issues/1717) · [41a8bf0d](https://github.com/gbaudrit/agentstration/commit/41a8bf0d91617319b97877be0daa209b1fea346f)

Instance → /stores → /stores/bind → Store details, including /stores/common-documentation. EN desktop 1440 × 960 and FR mobile 390 × 844.

catalog-en / catalog-fr show table and cards. Enter with no choice gives a localized alert (required-en / required-fr). Labelled controls permit selecting the existing common-documentation Store. Enter moves focus to the review section with visible outline. Borrowing preserved Instance ownership and the catalog count of one (borrow-en / borrow-fr). Eligibility explained the lack of removal support even at zero references (unsupported-en / unsupported-fr). Choosing retirable-notes@1.0.0 displayed the version before allocation (provision-en / provision-fr). Both disposable allocations reached Ready. A genuine active binding on one caused the eligibility check to report one reference and withhold retirement (blocked-en). On the unreferenced Store I cancelled the confirmation, reopened it and confirmed retirement. The result was Retiré with deletion confirmed (confirm-fr / retired-fr). Five Release component cases passed with no skips, covering preview without mutation, retained ownership, and refused confirmation after replacement or denial.

## Required checks after correction

- [#2651](https://github.com/gbaudrit/agentstration/issues/2651) — Port the shared mobile navigation fix from #2631 / #2642 and recheck the first link and context picker.

## Limits

A long-running Store reservation was not induced with the local provider. The shared mobile platform indicator overlaps the bottom navigation at 390 × 844. Recheck when the #2631 / #2642 shell correction is present. Keyboard and DOM checks do not establish screen-reader behavior.

## Selected observations

![Store management · borrow-en](borrow-en.png)

![Store management · blocked-en](blocked-en.png)

![Store management · confirm-fr](confirm-fr.png)

![Store management · retired-fr](retired-fr.png)

## All captures

- [blocked-en.png](blocked-en.png)
- [borrow-en.png](borrow-en.png)
- [borrow-fr.png](borrow-fr.png)
- [catalog-en.png](catalog-en.png)
- [catalog-fr.png](catalog-fr.png)
- [confirm-fr.png](confirm-fr.png)
- [provision-en.png](provision-en.png)
- [provision-fr.png](provision-fr.png)
- [required-en.png](required-en.png)
- [required-fr.png](required-fr.png)
- [retired-fr.png](retired-fr.png)
- [unsupported-en.png](unsupported-en.png)
- [unsupported-fr.png](unsupported-fr.png)
