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
