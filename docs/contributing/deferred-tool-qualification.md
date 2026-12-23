# Deferred Tool qualification

Configure `Deferred` on an exact published ToolDefinition and attach that publication to an Agent. Assignment material admission rejects unpublished Tools and transient Runs for this path. An admitted batch uses the same scoped Tool execution pipeline for immediate and deferred siblings. The authority owns the attempt lease and the deadline. Progress notifications do not extend either budget.

The Run's argument and response retention options also apply to calls dispatched from a deferred batch, including after an authority restart. Diagnostic captures use the existing bounded Run inspection stores. Protected continuation data follows the Assignment lifecycle and is purged when the Run reaches a terminal state.

| Tool family | Qualification path | Limits |
| --- | --- | --- |
| Knowledge Snapshot query and Relay | `DeferredKnowledgePublishesAndResumesTheSameRunOnAnotherWorker` and `DeferredKnowledgeResumesAfterAuthorityRestart` in `Agentstration.Api.DataSources.Tests` use a published Knowledge Relay and real AWP and ASC boundaries. | Only the built-in structured Snapshot query with a pinned Snapshot and qualifying bindings can replay an ambiguous attempt. |
| Flow-backed | `PublishedDeferredFlowToolReleasesTheOnlyWorkerSlot` in the same project uses one eligible AWP slot for both the parent and its separately admitted Flow Run. A second case cancels the parent after the child has been submitted. | The Flow has a durable parent Tool attempt. Cancellation fences the result and prevents the child from acquiring a new Worker lease. The child has a deadline capped by the owning attempt and the Run. |
| MCP Streamable HTTP and AEP | `McpToolCatalogTests` in `Agentstration.Api.Tests` covers the existing governed target transport. A published Relay uses that transport through the same Tool pipeline when admitted to a batch. `GovernedToolExecutionTests` uses a controlled clock to verify immediate Tool budget enforcement. `StreamableHttpToolCancelsTheProviderWhenItsCallerCancels` verifies that cancellation reaches the provider and that a transport 499 race preserves the caller's cancellation. | External effects are not replayed after an ambiguous attempt. These transport tests qualify independent calls. |
| MCP STDIO | `GovernedMcpInvocationDiscoversAndCallsARealStdioProcess` covers the governed call. `StdioProgressIsDeliveredWhenTheCallerNegotiatesIt` exercises a real `notifications/progress` message from the same fixture when the MCP client supplies a progress token. | The governed adapter does not request progress for Tool calls. Notifications do not refresh Tool or Run budgets. Session continuity is outside this fixture. |

## Runtime follow-up checks

- `RelayPublicationsRetainIndependentVersionsAndDoNotMutateConsumers` admits a Run against policy A and verifies that publishing Tool and ToolSet versions with policy B leaves A in effect until the Agent adopts the new ToolSet. The already admitted Run retains its revision and policy after adoption.
- `LosingTheSuspensionRequestBeforeCommitLeavesTheWorkerLeaseInForce` and `LostSuspensionAcknowledgementCanBeReplayedAfterAuthorityRestart` exercise the two sides of the suspension commit on SQLite and PostgreSQL. An aborted request leaves the original worker lease. After a successful commit, the same request acknowledges the existing batch and a changed request has no mutation authority.
- `MixedContributionToolsetPreviewsWithoutPublicationDescribesAndEnforcesIndependentAccess` sends the exact published Knowledge content Tools through AWP. A bounded `read` follows a `search_regex` range from the same retained Snapshot. The synchronous route rejects the Deferred `read` publication and serves the Immediate `describe` and `get_status` publications.
- `RevokedApproverCannotCauseAnEffectAfterADurableDecision`, `CancellationWhileTheApprovedAttemptRevalidatesPreventsTheEffect`, and `CancellationMakesAnApprovalWithThePreviousAssignmentRevisionIneligible` use the real deferred executor and both assignment stores. They verify the recorded outcome and absence of a provider call when authorization fails or cancellation wins.

## Milestone 21 acceptance coverage

| Issue | Fast evidence | Retained integration boundary |
| --- | --- | --- |
| #1558 | `DeferredToolAuthorityTests` checks checkpoint admission, mismatched coordinates, cancellation, payload rejection, call identity and acknowledgement replay. `DeferredToolBatchTests.MixedBatchResumesInOrderAndSuspendsAgain` provides scripted MAF inference for streaming and non-streaming calls. | The suspension request-loss and restart fixtures verify the transaction and fencing on SQLite and PostgreSQL. |
| #1560 | The authority fixture drains work without a wake signal, rechecks replay evidence against the exact material, preserves the logical call ID and records uncertainty when proof is missing. The batch rules constrain retries and remaining time. | `ResultCommitFailureAfterAnEffectOnlyReplaysVerifiedWork` fails result publication after a provider response, advances the controlled clock to lease expiry and reconciles against each real store. It checks the number of effects, result publication and the uncertain outcome. |
| #1561 | `ExecutionPolicyRejectsAShortBudgetAndReloadsThePublishedPolicy` checks validation, the publish request and editor readback in English and French. | The Relay publication API tests retain the immutable publication and adoption evidence from #1557. |
| #1562 | The Console component tests cover the localized timeline, scoped cancellation controls and the Tool argument diagnostic. | `DeferredRunHistorySurvivesReopeningAndCancellationRequiresWriteAccess` reopens the persisted Run history through a read-only HTTP client, checks the sequence cursor and verifies that only an authorized caller can cancel, with a single terminal event. The relational cancellation fixtures exercise late publication rejection. |
| #1563 | The MCP adapter component tests verify request mapping, structured output, exact pins and cancellation with a controlled HTTP handler. `ToolDiscoveryTests` and `FlowToolExecutorTests` cover provider eligibility, scope and request mapping. `ToolRelayTests` and `StructuredContributionQueriesOnlyItsExactPublicationAcrossPages` cover Relay bindings and bounded Knowledge queries. `GovernedToolExecutionTests` checks mode admission and the effective timeout with a controlled clock. | The real STDIO and Streamable HTTP fixtures retain transport qualification. AEP, Knowledge and Flow cases retain the governed provider boundaries. |
| #1564 | The authority fixture exercises an immediate approval, mixed batch ordering, duplicate and conflicting decisions, denied and expired requests, revoked authorization and the Run's budget cap. | The authority restart and sibling approval tests cover the HTTP and relational boundaries. |

Maintainer UX validation remains a closure prerequisite for #1561 and #1562. The independent browser scenarios #1567 and #1566 start after their respective implementation issues close as Done.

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
