# Store management · Review #1717

**#2651 passed on c96a526479fb5d914bbab546edba6f929cf27161.** Explicit maintainer acceptance of Stage #1716 is still pending.

Chromium 154, Release Console in Development, deterministic local Instance and disposable SQLite data. The same navigation was checked on Stores, Data Projections and Packs. Measurements use CSS pixels with the installation dialog closed.

| Width | Navigation and layout | English | French |
| --- | --- | --- | --- |
| 390 × 844 | First link fully visible. Menu ends at x=48, context begins at x=82. | [Catalog](catalog-en-mobile.png) | [Catalog](catalog-fr-mobile.png) |
| 390 × 844 | Tab then Shift+Tab restored the outline around the first 50 × 38 link. | [Focus](focus-en-mobile.png) | [Focus](focus-fr-mobile.png) |
| 320 × 752 | Eight pixels between controls. The context name shortens and the picker stays reachable. | [Narrow](narrow-en-mobile.png) | [Narrow](narrow-fr-mobile.png) |
| 1440 × 960 | The desktop footer, status text and navigation group names remain visible. | [Table](catalog-en-desktop.png) | [Table](catalog-fr-desktop.png) |

On both phones the center of the home link hit the link itself. Tapping it opened the Instance home page. Tapping the context picker opened the dialog in both languages and the close button returned to the catalog. The menu toggled independently. Focusing the final navigation item scrolled the rail horizontally by 1,654 px at 320 px. Focusing the first link restored its visibility. No document-level horizontal overflow was measured.

## Scope of requalification

The only correction affecting Store management changed shared navigation spacing. No wizard, Store service, API or retirement logic changed since 41a8bf0d. The previous observations of ownership, borrowing, successful allocation, refused retirement with an active reference, cancellation and confirmed retirement therefore remain applicable. The local provider returned immediately. A prolonged reservation was not exercised interactively. The unchanged pending path retains the reviewed request and exposes the localized reservation and retry instruction as an alert in StoreBindingPage.razor. These observations cover keyboard and touch emulation and DOM semantics. They do not establish screen-reader behavior.
