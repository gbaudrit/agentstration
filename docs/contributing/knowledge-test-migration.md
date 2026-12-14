# Knowledge test migration

This follow-up to the [main synchronization audit](backend-test-audit-main-sync.md) started at `e54c468f`. It covers Artifact reference budgets, Knowledge preparation retries, and contribution queries.

## Measurement protocol

Each row uses three Release replays in a fresh test process per filter, with the same .NET 10 SDK and MSTest settings on Debian 13. The Integration runs use a disposable PostgreSQL 17 instance through `AGENTSTRATION_TEST_ASC_POSTGRES`. The Fast runs leave that variable unset. Wall time includes runner startup, fixture setup and test execution. Restore, build and PostgreSQL startup are outside the timed interval. The .NET hosting diagnostic probe counts `HostBuilt` and `ApplicationStarted`. The before and after runs use the same local machine and test input sizes for retained scenarios. These are targeted timings and include normal scheduling and provider variation.

Use `dotnet test --project tests/<project> --configuration Release --no-build --filter 'FullyQualifiedName~<method or class>' --report-trx --progress off`. For Integration select `Agentstration.Api.DataSources.Tests`, and for Fast select `Agentstration.Infrastructure.Tests`. Use the names in each section as filters.

## Artifact reference limits

| Guarantee | Fast coverage | Retained PostgreSQL evidence |
| --- | --- | --- |
| Ordinary and DataSpace references use distinct budgets. A reference at its exact threshold encodes, validates and parses. One character below it produces the expected diagnostics. | `ArtifactStorageReferenceLimitTests.EncodeAndReadUseTheExactLimitForTheReferenceKind` covers both reference kinds. The other budget stays larger to exercise selection of the applicable cap. | The host still reads the configured budget and rejects a materialization that exceeds it. |
| A 1,000-member DataSpace reference can exceed the native storage budget and preserve its exact publication identity and member digests in the round trip. | `ArtifactStorageReferenceLimitTests.DataSpaceReferenceAboveTheOrdinaryBudgetRoundTripsAllThousandMembers` exercises the real encoder and parser. | `KnowledgeArtifactReferenceLimitGuardsSnapshotPublication` still loads an actual 10,000-member Artifact, parses the physical reference and compares every durable record and digest. |
| A rejected replacement reports its publication-stage failure, preserves the active snapshot and leaves both prepared publications unsealed. | The direct tests cover the encoded reference rejection. | `KnowledgeArtifactReferenceLimitGuardsSnapshotPublicationWhenRejected` still queries the real publication table. |

The 1,000-member success row exercised the same PostgreSQL readback and membership contract as the 10,000-member capacity witness. Its distinct size is now exercised by the direct test. The structured-documents CI filter retains both integration witnesses and expects 18 cases, down from 19.

| Replay | Cases | Median wall time | Hosts built and started per run |
| --- | ---: | ---: | ---: |
| Before, PostgreSQL | 3 | 44.166 s | 6 |
| After, PostgreSQL | 2 | 37.318 s | 4 |
| After, Fast | 3 | 0.455 s | 0 |

Adding the Fast and PostgreSQL medians gives 37.773 s, a gain of 6.393 s (14.5%). Two of six application host starts were removed. All measured cases passed.

## Knowledge preparation and retry

`PreparationRetriesRejectChangedQueryAndToolCallersShareThePendingSnapshot` runs the real query handler, access service and projection service. A controllable timer expires the browser wait and the Flow gateway holds completion. The test verifies that a retry with a changed page size is rejected, the Agent, MCP and Flow agent callers wait for a single execution, and all receive the same published Snapshot and record. Exact flow, acquisition, artifact and scope inputs reach the boundary doubles. The existing in-memory store fixture serializes concurrent access so the real service can create and reuse its read sessions.

`KnowledgePublicationFailurePreservesTheActiveSnapshot` still publishes valid content with the worker and PostgreSQL, rejects an invalid replacement, verifies that the original Snapshot stays active, and reads its original record. The hosted scenario can begin the first preparation directly because the concurrent wait and retry assertions run in Fast.

| Replay | Cases | Median wall time | Hosts built and started per run |
| --- | ---: | ---: | ---: |
| Before, PostgreSQL | 1 | 18.529 s | 2 |
| After, PostgreSQL | 1 | 16.673 s | 2 |
| After, Fast | 1 | 0.629 s | 0 |

Adding the Fast and PostgreSQL medians gives 17.302 s, a gain of 1.227 s (6.6%). The number of hosts needed to prove persistence and failure recovery is two. All measured cases passed.

## Queries by contribution

`ContributionQueryValidatesBeforePreparationAndDescribeKeepsTheExactModel` runs the real access service, DataSpace resolver and CSDL-backed OData validator. The test stores two adopted models with distinct fields and publication identities. It checks that invalid syntax fails with a public diagnostic before preparation or any write, that each description exposes only the selected model's properties and date-time format, and that selecting a field from the sibling contribution is rejected before the provider query. Moq supplies exact provider metadata and controls the resource scope and access boundaries.

`KnowledgeRetainsDistinctDataSpaceContractsAndSortsEachContributionChronologically` still checks the exact borrowed publication per contribution, the source overview and a contribution describe Tool through HTTP, and PostgreSQL sorting by timestamps with differing offsets, continuation, and empty results for both contributions.

| Replay | Cases | Median wall time | Hosts built and started per run |
| --- | ---: | ---: | ---: |
| Before, PostgreSQL | 1 | 18.728 s | 2 |
| After, PostgreSQL | 1 | 17.270 s | 2 |
| After, Fast | 1 | 0.620 s | 0 |

Adding the Fast and PostgreSQL medians gives 17.890 s, a gain of 0.838 s (4.5%). The before and after ranges overlap, so the exact time gain is sensitive to normal run variation. Both real hosts still exercise publication and query. All measured cases passed.

## Combined result

The three groups retain four PostgreSQL cases and add five Fast cases. The sum of the targeted per-group medians goes from 81.423 s to 72.965 s, a gain of 8.458 s (10.4%). Across those groups application host builds and starts fall from ten to eight. The five new Fast cases account for 1.704 s of the summed medians and start zero hosts.

## Projection sequence failures and authoring preview

This follow-up starts at `fb46a0cf` after the [23-priority review](backend-integration-priorities-23.md). Four original hosted cases in `Agentstration.Api.DataSources.Tests` become five component cases in `Agentstration.Infrastructure.Tests` and two integration witnesses. Both sides use the default profile with the PostgreSQL opt-in unset.

| Original behavior | Replacement evidence | Integration witness |
| --- | --- | --- |
| A failed optional input sequence leaves an issue with the binding name and original code. The other input produces a new active Snapshot and the old one remains intact. | `ProjectionSequenceFailuresFollowTheBindingPolicy` row `(false, false)` asserts the projection request contains one Input and its Artifact, the optional issue, the new active Snapshot and the unchanged original. The actual projection service writes to the existing memory store fixture. | `SequenceFailureAfterAggregationDoesNotReplaceTheActiveSnapshot` exercises the worker, exact Flow references and real Snapshot storage. `NativeDatasetAndKnowledgeExecutePinnedOrderedSequencesThroughGovernedChildren` exercises a successful published sequence through the real worker. |
| A required input sequence failure exposes the original code, records a failed projection and leaves the active Snapshot and history intact. | Row `(false, true)` checks the transformation stage, failed projection without a Snapshot, unchanged active and historical data, and no Artifact resolution for publication. The Flow gateway accepts only the expected child sequence for this case. | The failure-after-aggregation witness exercises the real worker's failure propagation and observes persistent state through the same publication and activation path. |
| A failure after aggregation leaves the active Snapshot and its history unchanged. | Row `(true, true)` makes the composed projection runner return the failed post-aggregation step. The service records the projection-stage failure without creating a Snapshot or resolving output Artifacts. | `SequenceFailureAfterAggregationDoesNotReplaceTheActiveSnapshot` publishes the original pair of Artifacts, changes the accepted composition, runs the failing child and reads both the active pointer and the original persisted Snapshot. |
| Authoring preview combines two named consumed samples and reports an absent optional input. An absent required input rejects the preview. The acquisition data and production history stay intact. | Two rows of `PreviewReusesConsumedSamplesAndAppliesRequiredPolicies` run the real preview and sequence services. The positive row checks the exact two sample IDs, both original Artifact values and the optional issue. The negative row checks the required-input diagnostic and verifies that no composite sample is created. | `KnowledgePreviewReplaysAConsumedAcquisitionWithoutPublishing` uses real acquisition, JSON projection and JSON selection for one source. It reads the consumed values, checks the exact Artifact and sample ID, replays the prepared preview, and verifies that there is no Snapshot and the single acquisition is unchanged. |

Moq controls the existing acquisition, exact Flow lookup, Flow dispatch, scope-write and Artifact read boundaries for projection. Each projection test row creates five mocks and reuses the existing in-memory store, request context, authorization and audit fixture. The dispatch mock uses strict behavior because an unexpected projection or child execution would violate the selected failure policy. Each preview row uses two mocks for exact Flow lookup and authoring sample storage. The new cases average **3.8 Moq doubles**, with a maximum of five. Production services, JSON and projection rules run in process. There are no new fakes or production dependencies.

### Focused replay

Three fresh Release MSTest processes per selection ran with the repository .NET 10 SDK on Debian 13. Wall time includes runner startup, fixture and test execution. Restore and compilation are excluded. Both sides use the same runner settings with no parallelism override. TRX verifies every selected row and the .NET startup hook records host construction and successful start. The earlier PostgreSQL benchmarks above use a separate profile.

| Selection | Cases | Wall times | Median | Hosts built and started |
| --- | ---: | --- | ---: | ---: |
| Before, DataSources API | 4 | 31.173 s, 29.802 s, 31.926 s | 31.173 s | 4 |
| After, DataSources API | 2 | 19.971 s, 19.531 s, 18.841 s | 19.531 s | 2 |
| After, Infrastructure Fast | 5 | 0.689 s, 0.720 s, 0.648 s | 0.689 s | 0 |

All targeted replays passed. The sum of the medians fell from **31.173 s to 20.220 s**, a gain of **10.953 s (35.1%)** for the selected cases. A suite process shares setup and initialization across many tests, so the comparison applies to this replay. The component cases also passed with four MSTest workers in method-level parallel mode. The DataSources API assembly discovers 107 cases against its existing CI minimum of 82.

From the repository root, build each revision in Release and run its corresponding filter against the built assembly. Add `--report-trx` to record the individual rows.

```sh
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~SequenceFailuresRespectOptionalInputsAndDoNotReplaceTheActiveSnapshot|FullyQualifiedName~KnowledgePreviewConsumesTransformedResultsOnceAndPreservesNamedRequiredPolicies' \
  --minimum-expected-tests 4 --progress off
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~SequenceFailureAfterAggregationDoesNotReplaceTheActiveSnapshot|FullyQualifiedName~KnowledgePreviewReplaysAConsumedAcquisitionWithoutPublishing' \
  --minimum-expected-tests 2 --progress off
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll \
  --filter 'FullyQualifiedName~ProjectionSequenceFailuresFollowTheBindingPolicy|FullyQualifiedName~PreviewReusesConsumedSamplesAndAppliesRequiredPolicies' \
  --minimum-expected-tests 5 --progress off
```

## Dataset Artifact expansion

The two rows of `ProjectedRecordsExpandIntoIndependentDataSourceArtifactsAndConsumedInputs` at `eec62164` both analyzed and replayed the same authoring sequence, then exercised distinct direct and retained publication paths. The authoring and consumed-member rules now run in one Fast component case. The real deployment paths run together in one integration case with a host and an AWP worker shared by two independently named Data Sources.

| Original behavior | Evidence after migration |
| --- | --- |
| Authoring analyzes the root array, preserves the projected item schema, including the optional property, and expands the replay into two independently identified inline Artifacts with derivation evidence. | `DataSourceArtifactExpansionTests.ProjectedSequenceExpandsAndConsumesIndependentObjectsWithDerivedContracts` invokes the real sequence analyzer, schema binding resolver, replay and native handlers for JSON explode, JSON projection and Artifact explode. It checks ordered object contents, the required and optional fields, separate identities, provenance and individual contracts. |
| Knowledge consumes each expanded member as an individual object with its own identity and data contract. | The same Fast case exercises the real expanded-output decoder and consumed Artifact mapping for both direct handoff and stored manifest identifiers. It checks each payload and digest with no collection record contract on either member. |
| The retained acquisition seals its publication, registers two separate Artifacts, can replay an identical registration and rejects a conflicting derivation. Its exact bytes and consumed sample are readable. | `ExpandedArtifactsFromStoredAndDirectInputsPublishTogether` acquires the retained input through HTTP. It verifies the real seal, registered receipt identities, per-member readback, register-or-replay semantics and consumed sample contract. |
| The direct Data Source yields two objects with no stored manifest, and both acquisition modes feed Knowledge. | The same integration case resolves the direct acquisition through Knowledge, reads the actual request-bound handoff, compares it with the retained record set and checks that each binding contributes two Artifacts to the active Snapshot. The retained input reuses its already-published acquisition and the direct input runs one acquisition. |

The Fast case uses two Moq doubles for the exact function catalogue and resource access decision. Production schema, JSON, replay and consumption code run in process. The combined integration scenario keeps the exact source identities and provenance of both inputs while sharing application startup.

### Focused expansion replay

The before revision is `eec62164`. Each selection ran in three fresh .NET 10 MSTest processes from Release builds on the same Debian 13 machine with the PostgreSQL opt-in unset. Wall time includes runner startup, fixture and execution. Restore and compilation are excluded. Each selected case passed in TRX. The hosting diagnostic hook counted both builds and starts.

| Selection | Cases | Wall times | Median | Hosts built and started |
| --- | ---: | --- | ---: | ---: |
| Before, DataSources API | 2 | 17.778 s, 18.770 s, 18.443 s | 18.443 s | 2 |
| After, DataSources API | 1 | 13.836 s, 12.850 s, 12.822 s | 12.850 s | 1 |
| After, Infrastructure Fast | 1 | 0.651 s, 0.633 s, 0.638 s | 0.638 s | 0 |

The sum of project medians fell from **18.443 s to 13.488 s**, a gain of **4.955 s (26.9%)** for the selected cases. The Fast result includes runner startup and the retained integration result includes both publication paths. The DataSources API assembly discovers 106 cases against its existing CI minimum of 82. The component and four adjacent schema cases passed with four MSTest workers in method-level parallel mode.

From the repository root, build each revision in Release and run the matching command three times. Add `--report-trx` to capture the case results.

```sh
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~ProjectedRecordsExpandIntoIndependentDataSourceArtifactsAndConsumedInputs' \
  --minimum-expected-tests 2 --progress off
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~ExpandedArtifactsFromStoredAndDirectInputsPublishTogether' \
  --minimum-expected-tests 1 --progress off
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll \
  --filter 'FullyQualifiedName~DataSourceArtifactExpansionTests' \
  --minimum-expected-tests 1 --progress off
```

## Input freshness, retention windows and read leases

The three hosted scenarios at `0b23a545` cover native acquisition refresh, independent retention windows and a cursor on a replaced Snapshot. Twelve unit cases and two component cases move the deterministic decisions into Fast. Two hosted witnesses retain the Flow worker, the storage provider and the actual cursor session.

| Original behavior | Evidence in Fast | Retained integration evidence |
| --- | --- | --- |
| A native acquisition refreshes when its own TTL expires. A failed refresh can reuse only a retained acquisition within the configured maximum fallback age. | `KnowledgeInputFreshnessTests` verifies the exact TTL and fallback boundaries, the explicit acquisition pin, direct-input exclusion and validation of a fallback ceiling against the source TTL. The existing `KnowledgeFreshnessTests` cover the legacy binding age calculation. | `SourceTtlRefreshesBeforeFallbackAndRejectsAnOverAgeFallback` keeps the real acquisition reuse and refresh, parent Flow evidence, publication failure and persisted active Snapshot. It checks refusal after the fallback window and the access policy for reading the expired active Snapshot. |
| Acquisition and Snapshot retention have independent deadlines. Cleanup protects the latest success and keeps historical metadata after retirement. | `HistoryWindowsExpireIndependentlyAndProtectTheLatestSuccess` runs actual `SourceHistoryMaintenance` at a tick before and at each deadline. It checks the calls for the exact publication references, preservation of metadata and protection of the current acquisition and active Snapshot. | `HistoryWindowsPreserveSnapshotReadUntilTheLeaseExpires` uses real publication references and keeps the physical read checks before and after each retirement. It verifies the effective publication budget, preserved historical Snapshot and the latest active result. |
| A read session on the old Snapshot protects its bytes during replacement. Cleanup can progress beyond an already retired batch head. | `CleanupSkipsAlreadyRetiredMetadataAndWaitsForTheExactReadLeaseExpiry` seeds sixteen retired entries, verifies the retirement claim with a live session, then verifies one retirement at the exact expiration tick. | The same hosted history witness opens a cursor on the superseded Snapshot just before its deadline, follows that cursor once cleanup has claimed the content, then confirms physical retirement after the session expires. |

`KnowledgeInputFreshness` separates the timestamp and binding decisions from the resolver that performs acquisition, retry and publication I/O. It uses the existing legacy freshness policy where applicable. The two component cases keep the real history maintenance and use a controlled `TimeProvider`. They reuse the existing memory store and use four Moq doubles for flow inventory, access decisions, Storage validation and publication retirement.

### Focused lifecycle replay

The before revision is `0b23a545`. Each selection ran in three fresh .NET 10 MSTest processes from Release builds on the same Debian 13 machine with the PostgreSQL opt-in unset. Wall time includes runner startup, fixture and execution. Restore and compilation are excluded. TRX confirms all selected cases passed. The hosting diagnostic hook counts host builds and successful starts.

| Selection | Cases | Wall times | Median | Hosts built and started |
| --- | ---: | --- | ---: | ---: |
| Before, DataSources API | 3 | 30.215 s, 27.158 s, 27.378 s | 27.378 s | 3 |
| After, DataSources API | 2 | 23.465 s, 23.346 s, 23.793 s | 23.465 s | 2 |
| After, Infrastructure Fast | 14 | 0.702 s, 0.562 s, 0.586 s | 0.586 s | 0 |

The sum of project medians fell from **27.378 s to 24.051 s**, a gain of **3.327 s (12.2%)** for the selected cases. The Fast result includes runner startup. The hosted result retains both the refresh and failure path and the two physical retention windows. The 14 new Fast cases and 13 existing freshness cases passed with four MSTest workers in method-level parallel mode.

A temporary build treated the native acquisition as fresh at its exact TTL and kept a read lease active at its exact expiration. The two exact-TTL cases and the exact lease expiration case failed as expected. The two neighboring TTL cases passed. The experiment used copied sources and isolated binaries outside the checkout. The ordinary Fast build passed all five cases.

From the repository root, build each revision in Release and run its corresponding filter against the built assembly three times. Add `--report-trx` to capture individual cases.

```sh
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~SourceTtlRefreshesBeforeFallbackAndRejectsAnOverAgeFallback|FullyQualifiedName~IndependentHistoryWindowsRetainExactContentUntilTheirDeadlineAndProtectTheLatestSuccess|FullyQualifiedName~ReplacementRetiresOldContentOnlyAfterTheSnapshotReadLeaseExpires' \
  --minimum-expected-tests 3 --progress off
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~SourceTtlRefreshesBeforeFallbackAndRejectsAnOverAgeFallback|FullyQualifiedName~HistoryWindowsPreserveSnapshotReadUntilTheLeaseExpires' \
  --minimum-expected-tests 2 --progress off
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll \
  --filter 'FullyQualifiedName~KnowledgeInputFreshnessTests|FullyQualifiedName~HistoryWindowsExpireIndependentlyAndProtectTheLatestSuccess|FullyQualifiedName~CleanupSkipsAlreadyRetiredMetadataAndWaitsForTheExactReadLeaseExpiry' \
  --minimum-expected-tests 14 --progress off
```

## Named DataSource queries and continuations

At `af6f0b46`, two PostgreSQL scenarios started the application, the AWP test worker and the PostgreSQL extension fixture. The continuation scenario already injected a peer cursor through `PagedAcquisitionGateway`. Its first replay failed before pagination because the gateway fell back to the interface's default model validation methods. Forwarding those methods to the real adapter let both original cases pass before moving the assertions. The corrected gateway is still used by the retained acquisition-query integration test.

| Original behavior | Evidence in Fast | Retained integration evidence |
| --- | --- | --- |
| A draft edit leaves its published version intact. A dynamic reference follows publication chronology, while an exact reference pins the immutable version. | `DynamicReferenceFollowsPublicationOrderAndExactReferenceIgnoresDraftEdits` publishes `9.0.0` and `1.0.0` using a fixed clock. It verifies increasing publication timestamps, a stable contract for a filter change, the exact version's original filter and the error for replacing that immutable version. | `NamedQueriesEvolveWithoutRepublishingToolsOrFlowsAndPreserveExactVersions` retains HTTP responses, discovered Tool schemas, dynamic and exact Tool results, Flow execution and unchanged published Tool and Flow identities. The same test retains real authorization, contract incompatibility and disabled or replaced query checks. |
| An open named cursor pins its query and acquisition despite later publications. A new request resolves the new query and acquisition. | `ContinuationPinsTheQueryVersionAndAcquisitionWhileNewRequestsFollowLatest` runs the real query and acquisition document services, OData profile, cursor protection and lease updates. Both pages must match the provider-facing request for their exact publication and filter. The two cursor envelopes hide the provider cursor. | `AcquisitionQueriesAndToolsDistinguishLatestAndExactDataSpacePublications` retains PostgreSQL readback and persisted acquisition lease behavior when the chosen acquisition changes. `DocumentConformanceTests.CursorBindsProfileQueryTargetAndCurrentAuthorization` and the existing provider pagination tests exercise PostgreSQL cursors. |
| A tampered cursor or a page-size override on continuation rejects the request. | `ContinuationRejectsTamperingOrExtraParametersBeforeRequestingAnotherPage` checks the public error code and verifies both invalid inputs leave the provider with only the first-page request. | The provider conformance suite retains its independent checks for incompatible profile, cursor and authorization at the wire boundary. |
| The editable draft and its independently published version survive restarting the store. | Version resolution uses per-test memory records. | `QueryDraftAndIndependentImmutablePublicationSurviveARealStoreRestart` retains real SQLite persistence and reopens the store. |

All four new cases are components. Each instantiates the real `DataSourceQueryService`, `DataSourceDocumentAccessService` and OData query profile. The cases reuse the memory resource store and .NET's ephemeral data protection. Each uses four independent Moq doubles for the DataSpace query port, scope resolution, authorization permissions and security audit output. Only the DataSpace effects are verified. The only new fake is a fixed `TimeProvider`. Required constructor arguments for acquisition admission and remote topology are unused by these workspace-scoped reads of already accepted acquisitions. An isolated mutation sorted versions by version string and resolved a resumed request against the latest version. The publication order and continuation cases failed, and both rejection cases passed. The ordinary binaries passed all four cases.

### Focused replay and offline diagnostics

Three fresh .NET 10 MSTest processes per selection ran from Release builds on the same Debian 13 machine. The integration cases used the same disposable PostgreSQL 17 database, with a new schema per fixture. Fast ran without a PostgreSQL connection. Wall time includes runner startup, fixture and execution. Restore, compilation and database startup are outside the timed interval. The before build includes the test gateway forwarding correction described above. All selected rows passed in TRX. The .NET hosting probe counted builds and starts, including the extension fixture.

| Selection | Cases | Wall times | Median | Hosts built and started |
| --- | ---: | --- | ---: | ---: |
| Before, both PostgreSQL scenarios | 2 | 25.714 s, 24.910 s, 27.849 s | 25.714 s | 4 |
| After, retained PostgreSQL scenario | 1 | 18.431 s, 17.282 s, 18.234 s | 18.234 s | 2 |
| After, Infrastructure Fast | 4 | 0.686 s, 0.661 s, 0.681 s | 0.681 s | 0 |

The sum of project medians fell from **25.714 s to 18.915 s**, a gain of **6.799 s (26.4%)** for the selected cases. The new Fast cases and 40 existing Knowledge metadata cases passed with four MSTest workers in method-level parallel mode.

The existing hosted diagnostics script reproduced an offline shortfall of 80 executed cases against a minimum of 82. The module discovered 105 cases, skipped 25 PostgreSQL cases and reported zero assertion failures. That local run also reached 2,454.9 MiB against its 2,432 MiB failure budget. DataSources API cases that require PostgreSQL now check the opt-in before constructing a host. An instrumented offline replay of all 24 remaining opt-in cases recorded zero host builds or starts. The module's offline minimum reflects its 80 executable cases. The two retained query witnesses are included in the PostgreSQL conformance workflow, whose minimum rises from 18 to 20.

The after diagnostic discovered 104 cases, passed all 80 offline cases and skipped the 24 PostgreSQL cases. The process exited successfully at 2,054.9 MiB peak working set and reported a warning at the existing 2,048 MiB threshold. The failure budget remains 2,432 MiB. The two diagnostic samples took 277.4 s and 255.1 s under different background loads. The focused median above measures the comparable iteration. All 20 PostgreSQL workflow cases passed locally, as did the four additional PostgreSQL cases and the SQLite restart witness.

To replay, build the selected revision in Release. For the before integration run, apply the gateway forwarding correction from `DataSourceDatasetTests.DocumentQueries.cs`. Use the same disposable PostgreSQL connection in all integration runs and unset it for Fast. Use `--report-trx` to record individual outcomes.

```sh
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~NamedQueriesEvolveWithoutRepublishingToolsOrFlowsAndPreserveExactVersions|FullyQualifiedName~NamedQueryContinuationPinsThePublishedQueryAndAcquisitionAcrossNewPublications' \
  --minimum-expected-tests 2 --progress off
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~NamedQueriesEvolveWithoutRepublishingToolsOrFlowsAndPreserveExactVersions' \
  --minimum-expected-tests 1 --progress off
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll \
  --filter 'FullyQualifiedName~DataSourceNamedQueryTests' --minimum-expected-tests 4 --progress off
```

## DataSource authoring sample lifecycle

The five hosted cases at `48d524e2` use the real sample service and store with a simulated acquisition executor. The new Fast cases compose the same sample service, bounded in-process store, authorization context, operation resolution, schema validation and sequence replay. The API and Knowledge cases retain the host, dependency injection, seeded resources and real transformation functions.

| Original behavior | Evidence in Fast | Retained integration evidence |
| --- | --- | --- |
| An invalid response stays inspectable, cannot be replayed and does not trigger a second acquisition. | `InvalidResponseRemainsInspectableButReplayDoesNotCallTheOperationAgain` captures the actual invalid JSON through `ProcessNextAsync`, checks the stored value and diagnostic, and verifies that the executor ran only once. The existing `SourceSampleResponseTests` cover the response policy directly. | `RawSampleCallsOnlyTheOperationAndReplaysTheSameInputWithoutProductionHistory` keeps the public HTTP responses, actual value transformation, stable replay fingerprint, single acquisition and empty production acquisition history. |
| An unrelated caller cannot read a sample. Deleting or cancelling a queued sample prevents execution. A cancelled sample cannot replay. | `ReadRejectsAContextOutsideTheSampleOwner` checks consumer scope, Workspace, principal and tenant independently. `CancellingOrDeletingAQueuedSamplePreventsItsOperation` drains the real bounded queue after each action and verifies the absence of an external invocation. | The HTTP witness keeps the authenticated authoring path and normal request scope. The tests of the real sample lifecycle run directly in Fast. |
| A sample expires without reacquiring data. | `ReadAndReplayRejectTheSampleAtItsExactExpiryWithoutReacquiring` checks successful reads and replay one tick before the deadline, then both refusals at the exact deadline. A separate controlled store clock keeps the sample readable from storage long enough to prove the service's own expiry check. Advancing the store clock then proves the same boundary in storage. | The retained preparation witness keeps the configured resources and actual transformation across the Knowledge boundary. |
| Preparing a direct Knowledge input transforms the raw response once and creates no production acquisition. | The Fast cases cover the raw response and replay prerequisites. | `PreparingDirectKnowledgeInputUsesTheRawSampleAndTransformsOnceWithoutProductionAcquisition` checks the exact raw sample identity and decodes the transformed bytes. |

The eight new component cases instantiate three independent Moq doubles each. The acquisition executor supplies a fixed JSON response or observes the absence of calls. Authorization fixtures allow the selected request context and pinned resource identities. The actual operation service resolves the real resource records in the existing memory resource store. The sample store and its underlying payload persistence are production implementations. The only new fake is the controlled `TimeProvider`.

### Focused sample replay

Three fresh .NET 10 MSTest processes per selection ran from Release builds on the same Debian 13 machine with the PostgreSQL opt-in unset and no parallelism override. Wall time includes runner startup, fixture and execution. Restore and compilation are excluded. TRX confirms all selected rows passed. The .NET hosting probe counted constructions and starts.

| Selection | Cases | Wall times | Median | Hosts built and started |
| --- | ---: | --- | ---: | ---: |
| Before, all hosted sample cases | 5 | 22.486 s, 19.965 s, 20.362 s | 20.362 s | 5 |
| After, retained HTTP and Knowledge cases | 2 | 12.980 s, 14.679 s, 12.900 s | 12.980 s | 2 |
| After, Infrastructure Fast | 8 | 0.540 s, 0.603 s, 0.544 s | 0.544 s | 0 |

The sum of project medians fell from **20.362 s to 13.524 s**, a gain of **6.838 s (33.6%)** for the selected cases. The Fast result includes runner startup.

The eight component cases and three adjacent payload persistence cases passed with four MSTest workers in method-level parallel mode. Both existing response policy cases passed. A temporary isolated build admitted a different principal, accepted the sample at its expiry tick and dispatched a cancelled sample. The corresponding three cases failed and the five other cases passed. The ordinary builds passed all eight cases. The scoped offline DataSources module minimum moves from 80 to 77 to account for the three migrated cases.

To replay, build the selected revision in Release and run the matching commands three times from the repository root. Add `--report-trx` to record individual outcomes.

```sh
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~RawSampleCallsOnlyTheOperationAndReplaysTheSameInputWithoutProductionHistory|FullyQualifiedName~InvalidRawSampleIsInspectableButCannotBecomeAConformantPreview|FullyQualifiedName~SampleIdentityCannotCrossWorkspaceOrPrincipalAndDeletePreventsQueuedExecution|FullyQualifiedName~ExpiredSamplesCannotBeReadOrReplayedAndDoNotReacquireData|FullyQualifiedName~PreparingDirectKnowledgeInputUsesTheRawSampleAndTransformsOnceWithoutProductionAcquisition' \
  --minimum-expected-tests 5 --progress off
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll \
  --filter 'FullyQualifiedName~RawSampleCallsOnlyTheOperationAndReplaysTheSameInputWithoutProductionHistory|FullyQualifiedName~PreparingDirectKnowledgeInputUsesTheRawSampleAndTransformsOnceWithoutProductionAcquisition' \
  --minimum-expected-tests 2 --progress off
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll \
  --filter 'FullyQualifiedName~SourceSampleLifecycleTests' --minimum-expected-tests 8 --progress off
```
