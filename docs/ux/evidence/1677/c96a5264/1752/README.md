# Portable Knowledge Packs · Review #1752

**The ZIP dialog passed. A Pack Project installation still obscures the selected Storage.** Stage #1751 needs a focused follow-up and explicit maintainer acceptance.

Tested on c96a526479fb5d914bbab546edba6f929cf27161 with Chromium 154 and a deterministic Release Console in Development. The local Instance contains two authorized Storage resources called Investigation storage. Their keys are default/investigation-backup and default/investigation-storage. All installations used disposable local archives.

## Local ZIP installation

In all four browser contexts, an empty required binding blocked installation. Choosing a Storage populated the accessible description of the labelled select with the exact scope, namespace, key and dependent resource. Switching options changed the description. Clearing removed the target, restored focus to the field and blocked installation again. Both resource paths remain readable. The phone dialog measured 356 px in both languages, with no horizontal scrolling.

| Screen | First choice | Second choice | Receipt after selecting the final target |
| --- | --- | --- | --- |
| EN 390 × 844 | [Backup](backup-en-mobile.png) | [Storage](storage-en-mobile.png) | [Backup installed](receipt-en-mobile.png) |
| FR 390 × 844 | [Backup](backup-fr-mobile.png) | [Storage](storage-fr-mobile.png) | [Storage installed](receipt-fr-mobile.png) |
| EN 1440 × 960 | [Backup](backup-en-desktop.png) | [Storage](storage-en-desktop.png) | [Backup installed](receipt-en-desktop.png) |
| FR 1440 × 960 | [Backup](backup-fr-desktop.png) | [Storage](storage-fr-desktop.png) | [Storage installed](receipt-fr-desktop.png) |

Both mobile receipts showed two managed resources. Reopening the same archive preserved the binding and disabled Install until explicit replacement was checked. Escape cancelled the replacement without a write and restored visible keyboard focus to the opener.

| Mobile state | English | French |
| --- | --- | --- |
| Long resource names and paths | [Preview](resources-en-mobile.png) | [Preview](resources-fr-mobile.png) |
| Required | [Empty](required-en-mobile.png) | [Empty](required-fr-mobile.png) |
| Cleared | [Reset](clear-en-mobile.png) | [Reset](clear-fr-mobile.png) |
| Explicit replacement required | [Reimport](replace-en-mobile.png) | [Reimport](replace-fr-mobile.png) |

## Remaining path under #2647

Fork the installed sample into a local Pack Project. Create its archive with Build Pack and open the stored version under Builds. In Local deployment, switch between the two equally named Storages. At 390 px the 294 px field shows the same prefix under the clear button, offers no accessible description of the selected key, and enables Install locally for each selection. I left this project uninstalled.

- [French mobile, backup](project-backup-fr-mobile.png) and [French mobile, storage](project-storage-fr-mobile.png) are byte-identical. Their SHA-256 is `5e1a6ff221a65ea6e8b1d5fc88ba0c88dc581ea5e384eb656fb88d9e09626cb4`.
- [English compact, backup](project-backup-en-compact.png) and [English compact, storage](project-storage-en-compact.png) show the same clipping after resizing the [desktop preview](project-en-desktop.png) to 390 px.

Use the same full selected identity in the project preview, leave room for the clear button and check that clearing, switching and discarding update both the visible and accessible information. Validate the final installed target on a fresh copy. Unavailable targets have component coverage only.

## Shared navigation

#2651 passed on [EN mobile](catalog-en-mobile.png), [FR mobile](catalog-fr-mobile.png), [EN desktop](catalog-en-desktop.png) and [FR desktop](catalog-fr-desktop.png). With the modal closed, both 390 px pages were exactly 390 px wide and the home, menu and context controls were unobstructed. See [measurements and keyboard checks](../1717/README.md).
