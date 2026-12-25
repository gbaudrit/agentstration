# Data acquisition and Projections · Review #1724

**The original readiness and acquisition reasons passed. A required refresh failure still shows a fixed English message.** Stage #1723 needs a focused follow-up and explicit maintainer acceptance.

Tested on c96a526479fb5d914bbab546edba6f929cf27161 in Chromium 154. The local Release Console ran with deterministic Development data and a local AWP Worker. Disposable sources and Projections were created through the normal API using the offline profile. Each actual Projection was controlled in the Console.

## #2649 · Readiness, progress and input failures

| Observation | EN 390 × 844 | FR 390 × 844 | EN 1440 × 960 | FR 1440 × 960 |
| --- | --- | --- | --- | --- |
| Disabled with guidance | [EN](disabled-en-mobile.png) | [FR](disabled-fr-mobile.png) | [EN](disabled-en-desktop.png) | [FR](disabled-fr-desktop.png) |
| Ready after Space | [EN](enabled-en-mobile.png) | [FR](enabled-fr-mobile.png) | [EN](enabled-en-desktop.png) | [FR](enabled-fr-desktop.png) |
| Missing acquisition | [EN](missing-en-mobile.png) | [FR](missing-fr-mobile.png) | [EN](missing-en-desktop.png) | [FR](missing-fr-desktop.png) |
| Empty acquisition | [EN](empty-en-mobile.png) | [FR](empty-fr-mobile.png) | [EN](empty-en-desktop.png) | [FR](empty-fr-desktop.png) |

All four cases moved from generation 1 disabled to generation 2 Ready. Both the disabled explanation and the activation notice used the current product terms. While the Worker ran, the [English](starting-en-mobile.png) and [French](starting-fr-mobile.png) progress controls blocked a second submission.

Without a prior acquisition, each run reported `knowledge_projection_acquisition_missing`, kept the exact binding name input-1 and guided the operator to start acquisition. I started one [real acquisition](acquisition-fr-mobile.png) from the linked Data Source. The offline Flow returned zero artifacts by design. Retrying in the Console reported `knowledge_projection_acquisition_empty`, retained the acquisition identity, and suggested checking the output in the selected language. The two consecutive runs remained in each history.

## Positive control

A separate local acquisition returned an actual sealed text artifact created through the normal staging API. The real AWP runs on [English mobile](succeeded-en-mobile.png) and [French desktop](succeeded-fr-desktop.png) both succeeded with one input, a manifest and no error. The provenance linked the input to its acquisition. This was direct output without a retained Snapshot.

## Required refresh failure

A new local sample Flow returned an unsupported artifact kind in its acquisition manifest. On a Projection requesting automatic refresh this correctly failed validation. The French summary underneath “Échec de l’acquisition” still read “The required acquisition refresh failed.” This was reproduced on a second real run.

- [French desktop](refresh-fr-desktop.png), [French mobile](refresh-fr-mobile.png) and [English mobile](refresh-en-mobile.png) — `data_source_acquisition_manifest_invalid`.
- [French desktop with an invalid staged reference](artifact-fr-desktop.png) — `data_source_acquisition_artifact_invalid`. The same summary appeared for a distinct cause.

The product sets this sentence in KnowledgeProjectionAdapters.cs, line 257, passing along the acquisition error code. It is separate from the provider diagnostic. Localize this fixed refresh outcome, preserve distinct codes and unrelated diagnostics, and recheck the two conditions before closing the review.

## Shared navigation and retained evidence

#2651 passed. The disabled, enabled and error screens retained an unobstructed menu, context picker and first mobile navigation link. The document stayed within the viewport in both languages. See [measurements and keyboard checks](../1717/README.md).

The changes only affect human-readable status text and shared navigation here. The original form authoring and producer evidence on 41a8bf0d still applies. The offline direct-result profile has no compatible structured producer. Stale feed and publication timeout evidence comes from component tests. Keyboard and DOM checks do not establish screen-reader behavior.
