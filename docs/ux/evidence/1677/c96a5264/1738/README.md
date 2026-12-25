# Governed Knowledge · Tool publication

[Review #1738](https://github.com/gbaudrit/agentstration/issues/1738) · [Stage #1737](https://github.com/gbaudrit/agentstration/issues/1737) · [c96a5264](https://github.com/gbaudrit/agentstration/commit/c96a526479fb5d914bbab546edba6f929cf27161) · [Before correction](../../1738/README.md)

After the [binding walk](../1731/README.md), open Review Tool offer for the restored docs unit on default/library-local. The disposable fixture exposes the list operation. The original investigations offer was left untouched. Chromium 154, Development, SQLite, local Release Console.

## Desktop at 1440 × 1000

Use Space to include list. Expand the caller input schema. Type 1draft and Tab from the callable name to the description. [English](en-draft.png) and [French](fr-desktop.png) show the qualified name, wrapped schema, localized alert and a disabled Publish button. The status identifies the draft. The visible table wrappers measured 766 and 690 px, each with matching content width and zero horizontal offset. Before correction the 766 px viewport held a 1024 px table.

Correct the name to [browse](en-valid.png). Publish becomes available. The status still describes a draft. After [successful publication](en-published.png) the editor closes and a status announces publication.

## Mobile at 390 × 844

1. On a French tab holding the previous binding, request a review. The [stale tab](fr-stale.png) reports a changed binding and removes review and publish actions. Reload, reopen the binding and [review the saved offer](fr-reopened.png). The editor shows docs_browse in draft mode.
2. Enter 1draft. The [schema and qualified name](fr-schema.png) remain legible. [The validation message and draft status](fr-edit.png) no longer contradict each other. [English](en-mobile.png) also identifies the draft while publication is disabled.
3. Change the alias to [indexer](fr-valid.png), then [publish](fr-published.png). Only the successful save announces publication. Tab after the editor closes reaches Add binding. In a separate Agent draft select default/library-local and indexer with the prefix reader. [Preview Tools](en-downstream.png) returns reader_docs_indexer.
4. The first bottom link took visible keyboard focus after scrolling. Menu and context picker remained separate. Touching the first link returned to the instance overview in both languages. No horizontal document overflow.

![Validation and draft status](fr-edit.png)
![Successful save](fr-published.png)
![Agent preview](en-downstream.png)

## Assessment

The observed failures in [#2655](https://github.com/gbaudrit/agentstration/issues/2655), [#2653](https://github.com/gbaudrit/agentstration/issues/2653) and [#2651](https://github.com/gbaudrit/agentstration/issues/2651) did not recur. Focus was on the document body just after publication replaced the editor. The stale check used review of an outdated binding, not a simultaneous submission. Only list was published interactively. Snapshot choices rely on existing component evidence. No Agent was saved or executed. Semantic and keyboard checks do not replace a screen-reader session. Explicit maintainer acceptance of this revision is pending in #1737.
