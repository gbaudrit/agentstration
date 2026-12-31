# Populated collection checks for #1121

This pass covers the 29 entries with no direct evidence and the four entries previously seen only in a limited state. It complements [the inventory](all-list-adoption-1121.md) and [the manifest](collection-surfaces-1121.json) for #2177 and Epic #2165. This evidence leaves the independent UX acceptance gate open.

## Scope of the checks

The table maps 33 collection IDs to 26 component test methods. One additional test, `StoreDetailsTests.TimedOutRefreshObservesThePendingPublicationWithoutSubmittingItAgain`, guards refresh after a timeout. Several rows share the same user action. Count a parameterized test only once per input, even if it checks multiple collections. The combined selection ran 56 cases with no failures or skips.

The component tests use typed fixtures or local HTTP handlers. They check rendered values and selected transitions. They cannot establish browser reachability, server authorization or responsive behavior. Keep the application observations and the remaining acceptance checks in #1121 and #2177 separate from this matrix.

## Application observations

- The four previously limited states now have live application evidence. A published materialization, a retained Store revision, a model adoption preview and an exact Knowledge release were inspected in English on a light desktop and French on a dark phone viewport. The Store preview left the active revision unchanged.
- The inline Tool publication form in [DataSourceQueries](../../src/Agentstration.Console.Components/Components/Pages/DataSourceQueries.razor) requires `!UsesQueryAuthoring`. The [Dataset editor](../../src/Agentstration.Console.Components/Components/Pages/DataSourceDatasetEditor.razor) exposes Tools only when `SupportsQueries` holds. Both properties use the same predicate. The maintainer classified these three inline selectors as historical in #1121 and #1257. They retain isolated component coverage. The separate saved-query URL selected version 9.0.0, returned the expected PostgreSQL row and cleared it on version change.
- A two-unit Flow exposed #2922 in the causal tree. At 390 CSS pixels the document reached 473 pixels. The scoped grid now allows its single track to shrink. The same run was checked with the compiled stylesheet at 320, 360, 390, 768 and 1440 pixels. Opening and closing the process and expanding its output left document width equal to viewport width. The existing Flow observability smoke checks measure overflow before and after the output toggle.
- Per-surface evidence for all applicable combinations of locale, theme, viewport, keyboard behavior, long values, homonyms and permissions remains a separate acceptance requirement. Reusable journeys under #2168 remain subject to the delivery and UX gates.

## Reachability decision

The original 114-entry follow-up now comprises 111 active IDs and three historical selectors. The 111 include 102 populated local observations and nine targeted browser assertions across revisions. In this last group of 33, the application rendered all 30 active collections on both desktop and mobile. See [the application evidence](https://github.com/gbaudrit/agentstration/issues/1121#issuecomment-8226597651).

Only the inline Tool publication branch is historical. The two query and Tool lists and the saved-query result panel stay active. The panel still owns the live `dataset-query-run-version` selector. The previous description of `dataset-query-publication-choices` also mentioned that control, so the two catalogs now distinguish it from the historical `dataset-tool-query-version` selector. The three historical IDs have empty route lists and retain their test mappings.

## Component coverage

| Collection ID | Component test | Passing cases per method |
| --- | --- | ---: |
| `data-materializations-collection` | [`StorageComponentTests.MaterializationsDisambiguateNamesShowPublishedVersionAndRespectWriteAccess`](../../tests/Agentstration.Console.Components.Tests/StorageComponentTests.DiagnosticsAndMaterializations.cs) | 4 |
| `data-source-queries-data-source-query-tool-publication` | [`DataSourceQueryViewsTests.QueryDraftsAndNamedToolPublicationsReloadAcrossViews`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.cs) | 2 |
| `data-source-query-configuration-summary` | [`DataSourceQueryViewsTests.PublishedSnapshotMemberIsExplicitAndClearsPriorPreview`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `data-source-query-preview-results` | [`DataSourceQueryViewsTests.PublishedSnapshotMemberIsExplicitAndClearsPriorPreview`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `data-source-query-saved-summary` | [`DataSourceQueryResourcePreviewTests.PreviewReusesSavedIdentityAndConfigurationWithOneExactRead`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryResourcePreviewTests.cs) | 2 |
| `dataset-document-query-results` | [`DataSourceQueryViewsTests.AcquisitionDocumentsFilterProfilesAndReplaceEachResultPage`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `dataset-manifest-artifacts` | [`DataSourceEditorTests.AcquisitionOpensFormattedArtifactsOnDemandInTheSameTab`](../../tests/Agentstration.Console.Components.Tests/DataSourceEditorTests.cs) | 2 |
| `dataset-query-publication-choices` | [`DataSourceQueryViewsTests.QueryPublicationChoicesPinExactRetainedAcquisition`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `dataset-query-resource-choices` | [`DataSourceQueryViewsTests.QueryPublicationChoicesPinExactRetainedAcquisition`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `dataset-query-retained-acquisition-choices` | [`DataSourceQueryViewsTests.QueryPublicationChoicesPinExactRetainedAcquisition`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `dataset-saved-query-results` | [`DataSourceQueryViewsTests.SavedQueryExecutionShowsResolvedDocumentAndClearsOnVersionChange`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `execution-progress-active-locations` | [`KnowledgeSourceEditorTests.ProgressReadsTheActiveDescendantInTheExactExecutionScopeAndDisplaysItsStep`](../../tests/Agentstration.Console.Components.Tests/KnowledgeSourceEditorTests.ExecutionPresentation.cs) | 1 |
| `flow-process-ordered-units` | [`FlowDetailsDesignerTests.ProcessUnitsFollowOrdinalsWithScopedRunLinksAndLiveCounts`](../../tests/Agentstration.Console.Components.Tests/FlowDetailsDesignerTests.ProcessesAndArtifacts.cs) | 2 |
| `flow-run-artifact-contracts` | [`FlowDetailsDesignerTests.SelectedStepShowsOnlyItsOrderedReadOnlyArtifactContracts`](../../tests/Agentstration.Console.Components.Tests/FlowDetailsDesignerTests.ProcessesAndArtifacts.cs) | 2 |
| `flow-run-artifact-details-record-row` | [`ArtifactAdministrationComponentTests.RecordMetadataNeedsNoContentReadAndExplicitFailureKeepsTheMetadata`](../../tests/Agentstration.Console.Components.Tests/ArtifactAdministrationComponentTests.cs) | 2 |
| `flow-run-owned-processes` | [`FlowDetailsDesignerTests.CausalProcessGroupsStayInsideTheirOwningRunAndLinkTheExactStep`](../../tests/Agentstration.Console.Components.Tests/FlowDetailsDesignerTests.ProcessesAndArtifacts.cs) | 2 |
| `knowledge-content-record-lineage` | [`KnowledgeSourceEditorTests.KnowledgeDocumentPageAndRecordLineageFollowTheCursor`](../../tests/Agentstration.Console.Components.Tests/KnowledgeSourceEditorTests.DocumentResults.cs) | 2 |
| `knowledge-document-query-results` | [`KnowledgeSourceEditorTests.KnowledgeDocumentPageAndRecordLineageFollowTheCursor`](../../tests/Agentstration.Console.Components.Tests/KnowledgeSourceEditorTests.DocumentResults.cs) | 2 |
| `namespaced-agent-configuration-summary` | [`NamespacedAgentDetailsTests.ManagedAgentConfigurationPreservesQualifiedProfilesAndReadOnlyValues`](../../tests/Agentstration.Console.Components.Tests/NamespacedAgentDetailsTests.ManagedProfiles.cs) | 2 |
| `projection-knowledge-release-choices` | [`KnowledgeSourceEditorTests.ProjectionSavesOnlyTheSelectedReleaseAndPreservesAnUnavailableReference`](../../tests/Agentstration.Console.Components.Tests/KnowledgeSourceEditorTests.Release.cs) | 2 |
| `published-query-snapshot-members` | [`DataSourceQueryViewsTests.PublishedSnapshotMemberIsExplicitAndClearsPriorPreview`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `source-provider-details-configuration-summary` | [`SourceProviderResourcePreviewTests.PreviewReusesSavedIdentityAndConfigurationWithOneExactRead`](../../tests/Agentstration.Console.Components.Tests/SourceProviderResourcePreviewTests.cs) | 2 |
| `storage-details-diagnostics` | [`StorageComponentTests.StorageDiagnosticsShowOrderedLocalizedCodesWithoutPrivateMessages`](../../tests/Agentstration.Console.Components.Tests/StorageComponentTests.DiagnosticsAndMaterializations.cs) | 2 |
| `store-adoption-consumers` | [`StoreDetailsTests.VisibleInventoryRemainsAvailableWhenAccessToTheOtherIsDenied`](../../tests/Agentstration.Console.Components.Tests/StoreDetailsTests.cs) | 2 |
| `store-adoption-model-changes` | [`StoreDetailsTests.AdoptionIsExplicitAndRefreshesTheCurrentModel`](../../tests/Agentstration.Console.Components.Tests/StoreDetailsTests.cs) | 1 |
| `store-adoption-producer-impact` | [`StoreDetailsTests.AdoptionIsExplicitAndRefreshesTheCurrentModel`](../../tests/Agentstration.Console.Components.Tests/StoreDetailsTests.cs) | 1 |
| `store-model-revisions` | [`StoreDetailsTests.HistoricalSchemaCanBeInspectedWithReadOnlyPermissions`](../../tests/Agentstration.Console.Components.Tests/StoreDetailsTests.cs) | 2 |
| `store-producer-freshness` | [`StoreDetailsTests.ProvisionedStoreSeparatesLifecycleAndProducerChecks`](../../tests/Agentstration.Console.Components.Tests/StoreDetailsTests.cs) | 2 |
| `structured-document-query-profile-choices` | [`DataSourceQueryViewsTests.AcquisitionDocumentsFilterProfilesAndReplaceEachResultPage`](../../tests/Agentstration.Console.Components.Tests/DataSourceQueryViewsTests.PublishedResults.cs) | 2 |
| `system-explorer-operational-evidence` | [`SystemExplorerTests.OperationalRowsKeepExecutionScopePlacementsAndAuthorizedWorkerLinks`](../../tests/Agentstration.Console.Components.Tests/SystemExplorerTests.MembersAndOperations.cs) | 2 |
| `system-explorer-system-members` | [`SystemExplorerTests.SystemMembershipKeepsScopeNamespaceAndUidAndGatesRemoval`](../../tests/Agentstration.Console.Components.Tests/SystemExplorerTests.MembersAndOperations.cs) | 4 |
| `system-graph-supporting-link-paths` | [`ResourceRelationsTests.LinkInspectorDisplaysThePathsSuppliedByTheGraph`](../../tests/Agentstration.Console.Components.Tests/ResourceRelationsTests.cs) | 2 |
| `system-reconciliation-review` | [`ReconciliationPreviewTests.PreparedAgentAndDirectFlowRequireSeparateSelectionAndOneExplicitConfirmation`](../../tests/Agentstration.Console.Components.Tests/ReconciliationPreviewTests.cs) | 2 |

## Reproduction

Run the following command at the repository root. The filter combines related checks in one test process.

```bash
filter=$(
  paste -sd '|' <<'FILTER'
FullyQualifiedName~AcquisitionDocumentsFilterProfilesAndReplaceEachResultPage
FullyQualifiedName~AcquisitionOpensFormattedArtifactsOnDemandInTheSameTab
FullyQualifiedName~AdoptionIsExplicitAndRefreshesTheCurrentModel
FullyQualifiedName~CausalProcessGroupsStayInsideTheirOwningRunAndLinkTheExactStep
FullyQualifiedName~DataSourceQueryResourcePreviewTests.PreviewReusesSavedIdentityAndConfigurationWithOneExactRead
FullyQualifiedName~HistoricalSchemaCanBeInspectedWithReadOnlyPermissions
FullyQualifiedName~KnowledgeDocumentPageAndRecordLineageFollowTheCursor
FullyQualifiedName~LinkInspectorDisplaysThePathsSuppliedByTheGraph
FullyQualifiedName~ManagedAgentConfigurationPreservesQualifiedProfilesAndReadOnlyValues
FullyQualifiedName~MaterializationsDisambiguateNamesShowPublishedVersionAndRespectWriteAccess
FullyQualifiedName~OperationalRowsKeepExecutionScopePlacementsAndAuthorizedWorkerLinks
FullyQualifiedName~PreparedAgentAndDirectFlowRequireSeparateSelectionAndOneExplicitConfirmation
FullyQualifiedName~ProcessUnitsFollowOrdinalsWithScopedRunLinksAndLiveCounts
FullyQualifiedName~ProgressReadsTheActiveDescendantInTheExactExecutionScopeAndDisplaysItsStep
FullyQualifiedName~ProjectionSavesOnlyTheSelectedReleaseAndPreservesAnUnavailableReference
FullyQualifiedName~ProvisionedStoreSeparatesLifecycleAndProducerChecks
FullyQualifiedName~PublishedSnapshotMemberIsExplicitAndClearsPriorPreview
FullyQualifiedName~QueryDraftsAndNamedToolPublicationsReloadAcrossViews
FullyQualifiedName~QueryPublicationChoicesPinExactRetainedAcquisition
FullyQualifiedName~RecordMetadataNeedsNoContentReadAndExplicitFailureKeepsTheMetadata
FullyQualifiedName~SavedQueryExecutionShowsResolvedDocumentAndClearsOnVersionChange
FullyQualifiedName~SelectedStepShowsOnlyItsOrderedReadOnlyArtifactContracts
FullyQualifiedName~SourceProviderResourcePreviewTests.PreviewReusesSavedIdentityAndConfigurationWithOneExactRead
FullyQualifiedName~StorageDiagnosticsShowOrderedLocalizedCodesWithoutPrivateMessages
FullyQualifiedName~StoreDetailsTests.TimedOutRefreshObservesThePendingPublicationWithoutSubmittingItAgain
FullyQualifiedName~SystemMembershipKeepsScopeNamespaceAndUidAndGatesRemoval
FullyQualifiedName~VisibleInventoryRemainsAvailableWhenAccessToTheOtherIsDenied
FILTER
)
dotnet test --project tests/Agentstration.Console.Components.Tests -c Release --minimum-expected-tests 56 --filter "$filter"
```
