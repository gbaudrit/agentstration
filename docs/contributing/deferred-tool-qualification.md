# Deferred Tool qualification

Configure `Deferred` on an exact published ToolDefinition and attach that publication to an Agent. Assignment material admission rejects unpublished Tools and transient Runs for this path. An admitted batch uses the same scoped Tool execution pipeline for immediate and deferred siblings. The authority owns the attempt lease and the deadline. Progress notifications do not extend either budget.

The Run's argument and response retention options also apply to calls dispatched from a deferred batch, including after an authority restart. Diagnostic captures use the existing bounded Run inspection stores. Protected continuation data follows the Assignment lifecycle and is purged when the Run reaches a terminal state.

When Ollama's effective `think` option explicitly enables reasoning (including
an effort level), a response requesting a Tool must include usable reasoning
from that model turn. The Ollama extension rejects a missing continuation
with `model_continuation_missing` before the worker can dispatch the Tool.

For a root Graph, publish a static Agent or Tool reference and start a manual
Run with a worker advertising material `1.9`. Check the selected transitions,
the notification count and the original Run ID after a restart. Filter
`Agentstration.Api.DataSources.Tests` by `FullyQualifiedName~DeferredGraph`
for the worker scenarios. In `Agentstration.Runtime.Tests`,
`GraphStepConsumesOneDurableResultEvenWhenConfirmationIsLost` exercises
duplicate suspension and a lost acknowledgement with a recording gateway.
The tests use deterministic doubles and do not deliver external notifications.

| Tool family | Qualification path | Limits |
| --- | --- | --- |
| Knowledge Snapshot query and Relay | `DeferredKnowledgePublishesAndResumesTheSameRunOnAnotherWorker` and `DeferredKnowledgeResumesAfterAuthorityRestart` in `Agentstration.Api.DataSources.Tests` use a published Knowledge Relay and real AWP and ASC boundaries. | An ambiguous acquired attempt records an uncertain result without redispatch, including a verified Snapshot query. |
| Flow-backed | `PublishedDeferredFlowToolReleasesTheOnlyWorkerSlot` in the same project uses one eligible AWP slot for both the parent and its separately admitted Flow Run. A second case cancels the parent after the child has been submitted. | The Flow has a durable parent Tool attempt. Cancellation fences the result and prevents the child from acquiring a new Worker lease. The child has a deadline capped by the owning attempt and the Run. |
| MCP Streamable HTTP and AEP | `McpToolCatalogTests` in `Agentstration.Api.Tests` covers the existing governed target transport. A published Relay uses that transport through the same Tool pipeline when admitted to a batch. `GovernedToolExecutionTests` uses a controlled clock to verify immediate Tool budget enforcement. `StreamableHttpToolCancelsTheProviderWhenItsCallerCancels` verifies that cancellation reaches the provider and that a transport 499 race preserves the caller's cancellation. | External effects are not replayed after an ambiguous attempt. These transport tests qualify independent calls. |
| MCP STDIO | `GovernedMcpInvocationDiscoversAndCallsARealStdioProcess` covers the governed call. `StdioProgressIsDeliveredWhenTheCallerNegotiatesIt` exercises a real `notifications/progress` message from the same fixture when the MCP client supplies a progress token. | The governed adapter does not request progress for Tool calls. Notifications do not refresh Tool or Run budgets. Session continuity is outside this fixture. |

## Runtime follow-up checks

- `RelayPublicationsRetainIndependentVersionsAndDoNotMutateConsumers` admits a Run against policy A and verifies that publishing Tool and ToolSet versions with policy B leaves A in effect until the Agent adopts the new ToolSet. The already admitted Run retains its revision and policy after adoption.
- `LosingTheSuspensionRequestBeforeCommitLeavesTheWorkerLeaseInForce` and `LostSuspensionAcknowledgementCanBeReplayedAfterAuthorityRestart` exercise the two sides of the suspension commit on SQLite and PostgreSQL. An aborted request leaves the original worker lease. After a successful commit, the same request acknowledges the existing batch and a changed request has no mutation authority.
- `MixedContributionToolsetPreviewsWithoutPublicationDescribesAndEnforcesIndependentAccess` sends the exact published Knowledge content Tools through AWP. A bounded `read` follows a `search_regex` range from the same retained Snapshot. The synchronous route rejects the Deferred `read` publication and serves the Immediate `describe` and `get_status` publications.
- `RevokedApproverCannotCauseAnEffectAfterADurableDecision`, `CancellationWhileTheApprovedAttemptRevalidatesPreventsTheEffect`, and `CancellationMakesAnApprovalWithThePreviousAssignmentRevisionIneligible` use the real deferred executor and both assignment stores. They verify the recorded outcome and absence of a provider call when authorization fails or cancellation wins.
- `OwnedFlowHonorsItsParentInvocation` checks cancellation and expiry before child creation, during execution and after completion on both stores. A completed child keeps its successful history when the parent loses permission to publish its result.

## Milestone 21 acceptance coverage

| Issue | Fast evidence | Retained integration boundary |
| --- | --- | --- |
| #1557 | `ToolExecutionPolicyTests` checks the Immediate default, bounded timeouts, an unknown mode and the remaining total budget. | `RejectedPolicyLeavesThePublishedVersionAndDraftAvailableForCorrection` checks HTTP 422, unchanged history, a corrected publication with the original ETag and readback of both policies. The Relay fixture above covers adoption. |
| #1558 | `DeferredToolAuthorityTests` checks checkpoint admission, mismatched coordinates, cancellation, payload rejection, call identity and acknowledgement replay. | The suspension request-loss and restart fixtures verify the transaction and fencing on SQLite and PostgreSQL. |
| #1559 | `MixedBatchResumesInOrderAndSuspendsAgain` checks streaming and non-streaming MAF calls. `IncompleteStreamedArgumentsRejectTheBatchBeforeAnyImmediateEffect` checks that the worker waits for the full response and rejects incomplete arguments before invoking a sibling. | `DeferredBatchRemainsWaitingUntilItsLastDurableResult` prevents the second call from overtaking the first. SQLite and PostgreSQL retain the first result across restart and admit a worker only when both results are durable. |
| #1560 | The authority fixture drains work without a wake signal, preserves the logical call and attempt identities and records uncertainty after an acquired attempt is lost. | `ResultCommitFailureAfterAnEffectDoesNotRedispatch` fails result publication after a provider response, advances the controlled clock to lease expiry and reconciles against each real store. It checks the number of effects, result publication and the uncertain outcome. |
| #1561 | `ExecutionPolicyRejectsAShortBudgetAndReloadsThePublishedPolicy` checks validation, the publish request and editor readback in English and French. | The Relay publication API tests retain the immutable publication and adoption evidence from #1557. |
| #1562 | The Console component tests cover the localized timeline, scoped cancellation controls and the Tool argument diagnostic. | `DeferredRunHistorySurvivesReopeningAndCancellationRequiresWriteAccess` reopens the persisted Run history through a read-only HTTP client, checks the sequence cursor and verifies that only an authorized caller can cancel, with a single terminal event. The relational cancellation fixtures exercise late publication rejection. |
| #1563 | The MCP adapter component tests verify request mapping, structured output, exact pins and cancellation with a controlled HTTP handler. `ToolDiscoveryTests` and `FlowToolExecutorTests` cover provider eligibility, scope and request mapping. `ToolRelayTests` and `StructuredContributionQueriesOnlyItsExactPublicationAcrossPages` cover Relay bindings and bounded Knowledge queries. `GovernedToolExecutionTests` checks mode admission and the effective timeout with a controlled clock. | The real STDIO and Streamable HTTP fixtures retain transport qualification. AEP, Knowledge and Flow cases retain the governed provider boundaries. |
| #1564 | The authority fixture exercises an immediate approval, mixed batch ordering, duplicate and conflicting decisions, denied and expired requests, revoked authorization and the Run's budget cap. | `MixedApprovalSurvivesRestartAndResumesEachFlowCallOnceInOrder` approves the second call first, reopens SQLite and repeats the decision over HTTP. Both effects wait for approval of the first call. The test checks one child per Tool and ordered model results. `DeferredResultSurvivesAConcurrentSiblingApproval` exercises concurrent publication on both stores. |
| #1565 | `SequentialWorkerResumesOnlyThePinnedParticipantAndItsOriginalCall` runs AWP and scripted MAF with an in-memory checkpoint. It checks ordered participants, result correlation, changed revisions, unsupported external input and deadline expiry. | `SequentialWorkflowRestoresItsParticipantCheckpointAfterAuthorityRestart` checks that independent work can use the only slot, then resumes the same checkpoint under the original workflow deadline. `CancelledSequentialWorkflowDiscardsTheCheckpointAndCannotResumeAfterRestart` checks cancellation and payload cleanup. `UnsupportedFlowShapesRefusePublishedDeferredToolsAtMaterialAdmission` covers unsupported shapes and full-history orchestration. The restart tests exercise admitted approval and denial in a supported sequential Flow. `ApprovalPauseSurvivesRestartAndLeavesTheRemainingRunBudget` checks a 24-hour approval wait, expiry, restored assignment state, dispatch-time Tool accounting and final Run expiry in both storage profiles. |

### Regression checks

- **Tool call causality (#1985).** A deferred Tool event can carry `modelToolCallId`, an optional normalized GUID. The Console uses it to link the invocation to the model request and returned result. The durable call ID still identifies the effect and its owner across retries. The Console falls back to the existing call ID when the field is absent. It cannot reconstruct missing historical metadata. `CausalitySeparatesInvocationsWhenTheProviderReusesACallIdInTheSameTurn` checks both Immediate and Deferred histories with repeated model IDs. `DeferredKnowledgeResumesAfterAuthorityRestart` checks the same normalized ID on the model request, persisted Tool event and subsequent model input.
- **Attempt deadline (#1986).** The executor checks the absolute deadline before and after the provider call. The lease grace period allows result publication only. `ResolvingMaterialPastTheAttemptDeadlinePreventsTheProviderEffect` checks expiry before invocation. `AuthorityAttemptCannotPublishSuccessAfterExpiryOrCancellation` checks that the Tool pipeline reports cancellation to lifecycle hooks and Run history, with no success event or captured response. `LateDeferredProviderResponseCannotUseThePublicationGracePeriod` checks a provider that returns despite cancellation on SQLite and PostgreSQL. Replay-safe work records `deferred_tool_timed_out`. An ambiguous effect without replay evidence records `deferred_tool_outcome_uncertain` and cannot repeat automatically.

### Staged qualification

Implementation Stage #1971 covers Tasks #1557–#1565. Closing an implementation Task requires its criteria, tests, applicable browser smoke checks, implementation review, resolved prerequisites and integration into the designated candidate branch. Security review #1972 and UX review #1978 assess the integrated candidate independently. Explicit maintainer UX acceptance of the reviewed revision belongs to #1978. Remediation #1983 tracks confirmed defects. Final delivery validation #1984 checks the reviewed candidate before Feature #1681 ships to `main`.

Standalone coverage Feature #1691 owns Playwright scenarios #1567 for policy editing (#1561) and #1566 for supervision (#1562). Each stays in Backlog until its implementation Task is Done, the corresponding PR has merged into the delivery branch and #1978 has completed with explicit maintainer UX acceptance. Record the merge and acceptance in each scenario before starting. Milestone completion also requires delivery of this coverage or a documented maintainer waiver.

## Optional Ollama reference

Start the Ollama AEP extension against a local Ollama server with a tool-capable model already available. The integration fixture registers that extension, creates a ModelProvider, refreshes the normal model catalog and creates the ModelProfile used by each Agent. The AWP worker runs in a separate process. The model endpoint is reached through the AEP contribution.

```powershell
$env:Ollama__Endpoint = 'http://127.0.0.1:11434'
dotnet run --project src/extensions/Agentstration.Extensions.Ollama --no-launch-profile -- --urls http://127.0.0.1:5260
```

```powershell
$env:AGENTSTRATION_TEST_DEFERRED_OLLAMA_AEP = 'http://127.0.0.1:5260/'
$env:AGENTSTRATION_TEST_DEFERRED_OLLAMA_MODEL = 'qwen3:4b'
dotnet test --project tests/Agentstration.Api.DataSources.Tests --configuration Release -- --filter 'FullyQualifiedName~DeferredKnowledgeWithLocalOllama'
```

Keep this opt-in run separate from the required deterministic suites. Record the extension and model versions and the observed Tool result when reporting qualification.
