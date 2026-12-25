# Correction checks · PR [#2658](https://github.com/gbaudrit/agentstration/pull/2658)

**Separate from the 67 captures on [41a8bf0d](../README.md).** These checks concern a proposed correction branch and do not establish delivery or maintainer acceptance. The six UX Review Tasks remain blocked until the relevant changes are integrated and verified.

## Local Release run at [2ffaa35f](https://github.com/gbaudrit/agentstration/commit/2ffaa35fe6fdf1e7d9ed20001bb9ad5ec91f7ff9)

The Release Console component and test assembly compiled with zero errors and warnings, reusing unchanged dependency assemblies. 33 targeted cases passed with zero failures and zero skips. The coverage is detailed below.

- Knowledge definition and exact binding selection, offer publication and the Agent wizard in KnowledgeDefinitionsPageTests and KnowledgeSelectionTests.
- Preview of saved Knowledge and private-memory aliases in ToolSectionShowsSavedKnowledgeAndMemoryAliasesFromThePreviewApi.
- Eight English and French Projection regression and recovery cases.
- Four Pack target, replacement and installation cases.
- Two of the KnowledgeSelectionTests rows specifically compare a required need to a successful empty preview in English and French. They are counted only once.

The localized smoke used the Release Web host from 41a8bf0d with the rebuilt Console assembly, French resources and corresponding CSS from the proposed changes. Health returned 200. This is a local component substitution check. A complete deployment on the integrated revision is pending.

| Review | Measured result on the draft | Evidence |
|---|---|---|
| #1731 and #1738 | At 1440 × 1000 the nested tables measured 766/766 and 690/690 px (client/scroll). The previously clipped profile identity wraps at 390 × 844. | [Profile](en-2653.png) |
| #1738 | Invalid 1draft keeps publication disabled and displays draft feedback instead of a publication message. | [Draft](en-2655.png) |
| #1745 | A missing required binding has an explicit instruction, while an optional unbound preview explains that there are no Tools. | [Required](fr-required.png) · [Optional](fr-optional.png) |
| Shared shell | At 390 px the footer is hidden, the menu starts at x=12 and the Instance selector at x=82. | [Mobile navigation](fr-required.png) |

### Further observation on #2653

Clearing the unit removed its description but left the previously saved link visible on 2ffaa35f. [Unexpected old link](en-clear.png). The [original Bug](https://github.com/gbaudrit/agentstration/issues/2653#issuecomment-8064040252) tracks the follow-up.

## Pack layout check

The separate Pack patch was byte-identical to the patch included in 2ffaa35f. The offline Chromium probe used rendered bUnit markup and generated scoped CSS. Both authorized targets were checked in en-US and fr-FR at 320, 390 and 1440 px. All twelve combinations displayed the selected qualified identity in the accessible description without horizontal overflow. The first resource name area at 390 px grew from 5 to 248 px in French. These images are component renders.

| Locale | Target | 390 px | 1440 px |
|---|---|---|---|
| fr-FR | catalog/docs | [Phone](fr-FR-docs-390.png) | [Desktop](fr-FR-docs-1440.png) |
| fr-FR | catalog/docs-backup | [Phone](fr-FR-docs-backup-390.png) | [Desktop](fr-FR-docs-backup-1440.png) |
| en-US | catalog/docs | [Phone](en-US-docs-390.png) | [Desktop](en-US-docs-1440.png) |
| en-US | catalog/docs-backup | [Phone](en-US-docs-backup-390.png) | [Desktop](en-US-docs-backup-1440.png) |

## Targeted test cases

- `ToolSectionShowsSavedKnowledgeAndMemoryAliasesFromThePreviewApi`
- `DisabledDraftShowsLocalizedReadinessAndCannotStartProjection`
- `DisabledDraftShowsLocalizedReadinessAndCannotStartProjection`
- `ResolvedProjectionLocalizesReadinessAndActivationFeedback`
- `ResolvedProjectionLocalizesReadinessAndActivationFeedback`
- `ProjectionLocalizesAcquisitionFailuresAndPreservesReferences`
- `ProjectionLocalizesAcquisitionFailuresAndPreservesReferences`
- `FailedProjectionStillRefreshesHistoryAndAllowsAnExplicitRetry`
- `FailedProjectionResponseDoesNotDisplayACompletionMessage`
- `InvalidQualifiedOperationKeepsTheDraftUntilItIsCorrected`
- `InvalidQualifiedOperationKeepsTheDraftUntilItIsCorrected`
- `FailedOrReplacedSelectionClearsTheEditableTargetUntilTheNextSuccessfulRead`
- `FailedOrReplacedSelectionClearsTheEditableTargetUntilTheNextSuccessfulRead`
- `FailedOrReplacedSelectionClearsTheEditableTargetUntilTheNextSuccessfulRead`
- `LateResponseCannotReplaceTheMoreRecentSelectionOrItsETag`
- `MajorStateChangesRequireConfirmationAndTheLatestDefinitionETag`
- `MajorStateChangesRequireConfirmationAndTheLatestDefinitionETag`
- `ListLinksToTheExactKnowledgeDefinition`
- `OnlyTheExactPublicationCanSupplyBindingReadinessAndToolOffers`
- `OnlyTheExactPublicationCanSupplyBindingReadinessAndToolOffers`
- `OnlyTheExactPublicationCanSupplyBindingReadinessAndToolOffers`
- `APreviewFromAnotherBindingCannotBePublishedEvenAfterAValidPreview`
- `TheReviewedBindingCanBePublishedUntilItsDraftChanges`
- `ReviewingAPublishedOfferPreservesItsInclusionAndNamesAndCanChangeTheSelection`
- `AgentCanRestrictAFollowingOperationToTheOriginalReleaseWithoutChangingTheSharedOffer`
- `UnboundKnowledgeDistinguishesRequiredInputFromAnEmptyPreview`
- `UnboundKnowledgeDistinguishesRequiredInputFromAnEmptyPreview`
- `DiscoveryIsAnIndependentBindingChoiceAndCanBeRemovedWithoutChangingTheQuery`
- `DirectProjectionOffersStatusUntilAHistoricalSnapshotIsSelected`
- `PackOptionsRespectKindsOwnersAndPagingAndRejectUnavailableTargets`
- `FirstBuildInstallationUsesTheScopedStorageChosenInThePreview`
- `ArchiveInstallOffersExplicitReplacementForAnInstalledPackIdentity`
- `NewArchiveInstallationRequiresAnExplicitScopedStorage`

## Follow-up at [406f5a13](https://github.com/gbaudrit/agentstration/commit/406f5a13917a9947a14c1d6c41ccc1cb7168957a)

Only KnowledgeLocalBindings and its regression test changed after 2ffaa35f. The saved source or Store link is conditional on the current UID. The unit drafts are refreshed from the server-accepted definition after Save. `ClearingTheTargetRemovesThePreviousResourceLinkAndHelp` verifies the visible link and associated help disappear on clearing, the saved definition is unbound and the link stays absent. The expanded selection passed **34/34 with no failures or skips**. This supersedes the earlier 33-case selection. The two counts overlap.

Release component and test assemblies compiled successfully, using the existing dependency outputs from 41a8bf0d and disabling analyzers for this incremental recheck. The preceding build at 2ffaa35f used the normal analyzer configuration. No hosted result from the prior SHA is carried over to this commit.

Review the affected target transitions and link destinations after integration, then the nested Tool review that consumes those bindings. The earlier smoke remains relevant to navigation, Projection feedback, Agent messages and Pack layout because the final two-file delta did not touch those components. Reconfirm across the actual merged diff. No new implementation, delivery or acceptance decision is recorded here.
