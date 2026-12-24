# Durable execution security review

Independent review of [`b5c541be611536bc68998683a7769c0a0fedb617`](https://github.com/gbaudrit/agentstration/commit/b5c541be611536bc68998683a7769c0a0fedb617) on `integration/m21-qualification`. The Feature and Epic delivery target is `main`.

Independent Security Stage owner verified the five selected reviews for #1681. No implementation overlap, unresolved in-scope security defect or exception. Recheck affected conclusions on material candidate changes. #1978 and #1984 remain independent decisions.

[Qualification matrix](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/docs/contributing/deferred-tool-qualification.md) and ADRs 0301–0307. The change since bb5fcbfa is confined to governance and documentation. No production dependency was added in the delivery delta.

On this candidate, 265 focused deterministic Release tests passed across 12 modules, 0 failed and 31 optional PostgreSQL rows were skipped. One separate Discover-only adoption check passed. The counts exclude earlier implementation runs.
Publication, role checks and exact ownership passed in #1973 and #1974. Continuation cleanup, opt-in capture and #1985 correlation passed in #1975. #1976 confirmed the #1986 deadlines and conditional effect ownership. #1977 verified worker and provider contracts and #2114 synchronization.
The implementation handoff [#1971](https://github.com/gbaudrit/agentstration/issues/1971#issuecomment-8029471190) records 112/112 across SQLite and PostgreSQL. [#2006 CI](https://github.com/gbaudrit/agentstration/actions/runs/51543660683) and [#2114 PostgreSQL](https://github.com/gbaudrit/agentstration/actions/runs/51561674506) were read back with 27/27 and 1/1 jobs successful respectively. These are historical runs.

Scoped local assurance only. No live or intrusive tests. Uncertain external effects stay uncertain without replay proof. #2158 retains the ADR-0307 decision. Reassess the exact final candidate before #1984.

## Review Tasks

### [#1973](https://github.com/gbaudrit/agentstration/issues/1973) · Review durable execution permissions

**Passed.** Publication and ToolSet adoption, Scoped Run reads, cancellation and approval, Revalidation before effects.

- ADRs 0301 and 0305. ToolDefinition and ToolSet publication and Agent revisions require resources/write. [AgentManagementService.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Agents/AgentManagementService.cs#L544-L607) requires a published version and cross-owner Use before adopting selected members.
- [RuntimeToolInputsEndpoint.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Api/Api/Runtime/RuntimeToolInputsEndpoint.cs#L12-L36) and CancelRuntimeRunEndpoint distinguish runs/read from runs/execute. [WorkspaceRuntimeRunExecutionScope.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Infrastructure/Runtime/WorkspaceRuntimeRunExecutionScope.cs#L13-L41) validates active identity and scope. The deferred executor rechecks initiator and approver before protected effects.

- `RelayPublicationsRetainIndependentVersionsAndDoNotMutateConsumers` preserved admitted A through explicit adoption of B. A disposable Management API fixture based on ToolSetApiTests granted Discover alone. The visible inherited version was refused by PutAgentAsync with resource_access_denied. The stored ETag and ToolSets were unchanged.
- `OwnerReaderCanInspectToolDefinitionButCannotEditActivateOrDeleteIt`, `WaitingRunExposesCancellationAccordingToTheScopedPermission`, `DeferredRunHistorySurvivesReopeningAndCancellationRequiresWriteAccess` passed. A reader reopened history and received HTTP 403 on cancellation. The operator cancelled twice with one terminal event.
- `MixedApprovalSurvivesRestartAndResumesEachFlowCallOnceInOrder`, `RevokedApproverCannotCauseAnEffectAfterADurableDecision`, `CancellationWhileTheApprovedAttemptRevalidatesPreventsTheEffect` passed. Revocation and cancellation each left zero provider calls.

Local roles and scoped grants only. Revocation uses a controlled permission port. Discover-only adoption was a one-off service check, separate from the committed test counts.

### [#1974](https://github.com/gbaudrit/agentstration/issues/1974) · Review execution scope isolation

**Passed.** Tenant, Workspace and principal boundaries, Exact material, captures and approvals, Child Flow and resumed assignment ownership.

- ADRs 0301, 0302, 0305 and 0306. [RuntimeExecutionMaterialResolver.DeferredTools.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Infrastructure/Runtime/RuntimeExecutionMaterialResolver.DeferredTools.cs) matches owner, namespace, UID and generation. [RuntimeWorkerAssignmentService.Approvals.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Core/RuntimeWorkerAssignmentService.Approvals.cs) scopes input by Run, batch call and deciding principal.
- [ToolGovernanceAuditReader.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Infrastructure/Runtime/ToolGovernanceAuditReader.cs#L48-L80) checks logical and physical scope before reading captures. [RuntimeWorkerAssignmentService.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Core/RuntimeWorkerAssignmentService.cs#L219-L231) checks the exact parent assignment for owned work.

- `FreshRuntimeSchemaAllowsTheSameRunIdInDifferentWorkspaces`, `ExactToolSetReadsPreserveScopeAndRejectAnUnrelatedWorkspace`, `AdministrativeFlowToolsPersistLogicalScopeSeparatelyFromOperationalPlacement` passed. Same-name and same-ID resources stayed distinct. Instance and Tenant administration rejected out-of-scope Flow references with 403.
- `ApprovalGatesTheEffectAndKeepsTheOriginalDecisionBudget`, `CaptureIsReadByExactRunAndInvocationAndDeletedWithTheRun` rejected mismatched decisions and capture coordinates. Runtime and Flow captures followed their Run deletion.
- `DeferredCheckpointAndResultSurviveRestartUntilRunCompletes`, `OwnedFlowHonorsItsParentInvocation`, `DeferredKnowledgeResumesAfterAuthorityRestart` rejected a different Workspace for suspension, fenced child outcomes, and preserved the original assignment and digest on an independent worker.

Deterministic local identities and SQLite. PostgreSQL coverage carried forward from #1971 on unchanged store code. Run history is governed by scope and permission. Prompt and Tool capture reads have different documented owner rules.

### [#1975](https://github.com/gbaudrit/agentstration/issues/1975) · Review checkpoint and trace protection

**Passed.** Private continuation state, Diagnostic captures and Secret-bound inputs, Trace correlation and Console disclosure.

- ADRs 0059, 0168 and 0302–0303. [RuntimeDeferredPayloadProtector.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Infrastructure/Runtime/RuntimeDeferredPayloadProtector.cs) uses ASP.NET Data Protection scoped by execution scope, assignment and purpose. The authority separates checkpoint, call arguments and result. The authenticated worker receives material for its assignment. Acknowledgements omit content.
- [RuntimeToolCapturePolicy.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Core/RuntimeToolCapturePolicy.cs) and [RuntimeContracts.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Abstractions/RuntimeContracts.cs#L382-L406) default argument and response retention off with default limits of 16,384 and 65,536 characters. [ToolRelayExecutor.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Infrastructure/Flows/ToolRelayExecutor.cs#L119-L164) suppresses bound argument capture and marks sensitive calls. The executor logs correlation IDs and result codes.

- `DeferredKnowledgeResumesAfterAuthorityRestart`, `CancellingDeferredRunRemovesPayloadsAndRejectsLateToolResult`, `AbsoluteRunDeadlineExpiresQueuedActiveAndSuspendedRuns` checked restart, terminal cleanup and retained call identity. Explicit diagnostic captures have a separate lifetime through Run deletion.
- `ParameterChangesAndSecretRotationAreLiveAndProtectedWithoutRepublication`, `ResponseCaptureIsOptInBoundedAndSuppressedForSensitiveContent`, `PublishedDeferredFlowToolReleasesTheOnlyWorkerSlot` verified fixture references, bounded capture and per-Run overrides without reading real secrets.
- `PageRendersAttemptAndExplainsWhenArgumentsWereNotRetained`, `LosingTheAuditDuringContinuationClearsRetainedArgumentsAndCursor`, `CausalitySeparatesInvocationsWhenTheProviderReusesACallIdInTheSameTurn` checked absent retention, clearing on lost access and model correlation after #1985.

Checks cover default projections and designated sensitive inputs. An authorized opt-in capture can hold user content. Historical traces lacking model IDs may be unlinked. Deployment key custody, infrastructure transport and backup deletion were outside scope.

### [#1976](https://github.com/gbaudrit/agentstration/issues/1976) · Review deferred execution safety

**Passed.** Effect authorization, limits and ordered settlement, Deadlines, lease recovery and cancellation, Owned Flow lifecycle and #1986.

- ADRs 0301–0306 and proposed 0307. [RuntimeWorkerExecutionService.DeferredTools.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Core/RuntimeWorkerExecutionService.DeferredTools.cs#L13-L24) allows 1–32 calls, 65,536 UTF-8 bytes per argument object, 262,144 per batch and 1,048,576 per checkpoint. [RuntimeDeferredToolExecutor.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Core/RuntimeDeferredToolExecutor.cs#L54-L88) bounds result JSON to 1,048,576 characters. Lease grace only permits publication.
- [RuntimeDeferredTools.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Abstractions/RuntimeDeferredTools.cs#L48-L115) and [SqliteRuntimeWorkerAssignmentStore.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Storage.Sqlite/SqliteRuntimeWorkerAssignmentStore.cs#L494-L557) gate the current head, execution identity, deadline, decision, cancellation and conditional write. A verified expired attempt gets at most one retry within budget.

- `InvalidSuspensionsNeverWriteACheckpoint`, `IncompleteStreamedArgumentsRejectTheBatchBeforeAnyImmediateEffect`, `ApprovalGatesTheEffectAndKeepsTheOriginalDecisionBudget` passed, including denial and expiry without invocation. `CompetingDeferredExecutorsClaimOneEffectAndReadmitOnce`, `DeferredResultSurvivesAConcurrentSiblingApproval`, `ResultCommitFailureAfterAnEffectOnlyReplaysVerifiedWork` confirmed one winning claim and conditional replay.
- #1986 was rechecked with `ResolvingMaterialPastTheAttemptDeadlinePreventsTheProviderEffect`, `AuthorityAttemptCannotPublishSuccessAfterExpiryOrCancellation`, `LateDeferredProviderResponseCannotUseThePublicationGracePeriod`. No late success or response capture. Replay-safe work timed out. An ambiguous unverified effect remained uncertain.
- `OwnedFlowHonorsItsParentInvocation`, `CancelledSequentialWorkflowDiscardsTheCheckpointAndCannotResumeAfterRestart` verified cancellation, expiry and child completion precedence. The candidate uses creation for Run budgets and suspension or approval decision for Tool totals. The configured input timeout is capped by the Run deadline.

The observed clocks match #1558, #1564 and #1565. #2158 still requires maintainer reconciliation of proposed ADR-0307 with the earlier wording of ADR-0305 and ADR-0306. A changed decision requires renewed checks. No rollback guarantee for committed external effects. PostgreSQL evidence is from #1971.

### [#1977](https://github.com/gbaudrit/agentstration/issues/1977) · Review worker and provider boundaries

**Passed.** AWP worker eligibility and fencing, Checkpoint and result contracts, Relay, AEP, MCP, Snapshot and Flow boundaries.

- ADRs 0168 and 0301–0306. [AwpRuntimeWorkerEndpoints.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Runtime.Api/Api/AwpRuntimeWorkerEndpoints.cs#L683-L713) binds worker and session to authenticated AWP identity. The authority checks material compatibility, capacity, scope, attempt and fence. Direct 1.4 and supported sequential 1.5 checkpoints must match schema, digest, Turn and call order.
- [RuntimeWorkerOperationGateway.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Infrastructure/Runtime/RuntimeWorkerOperationGateway.cs#L275-L302) validates the published argument schema and requests replay evidence. [DeferredToolReplayVerifier.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Infrastructure/Runtime/DeferredToolReplayVerifier.cs) restricts replay to an exact internal structured Snapshot query with qualifying Relay bindings. [McpToolCatalog.cs](https://github.com/gbaudrit/agentstration/blob/b5c541be611536bc68998683a7769c0a0fedb617/src/Agentstration.Tools.Mcp/McpToolCatalog.cs#L454-L482) checks the governed invocation and schema.

- `ClaimRequiresCompatibleRuntimeAndExecutionMaterialVersions`, `LostSuspensionAcknowledgementCanBeReplayedAfterAuthorityRestart`, `SequentialWorkerResumesOnlyThePinnedParticipantAndItsOriginalCall` passed alongside reversed-result rejection in `MixedBatchResumesInOrderAndSuspendsAgain`.
- `DeferredToolRejectsUnknownArgumentsBeforePersistingOrInvokingTheBatch`, `ToolInvokerUsesExactExecutionPinsAndRejectsStaleMaterial`, `AepRegistrationResolutionFailsClosedForMissingDisabledOrMismatchedScope` checked input and provider ownership. `GovernedMcpInvocationDiscoversAndCallsARealStdioProcess`, `StreamableHttpToolCancelsTheProviderWhenItsCallerCancels` passed locally.
- `ReconciliationRequiresCurrentReplayEvidenceAndKeepsTheLogicalInvocation`, `DeferredKnowledgeResumesAfterAuthorityRestart`, `UnsupportedFlowShapesRefusePublishedDeferredToolsAtMaterialAdmission`, `SequentialWorkflowRestoresItsParticipantCheckpointAfterAuthorityRestart` covered pinned replay, compatible resumption and the #2114 test synchronization after HTTP 202. Child effect ownership also passed under #1976.

AEP and MCP fixtures check governed contracts and cancellation independently. No production transport, new live model run or third-party service was used. Full-history and non-sequential durable workflows remain excluded.

## Focused Release checks

The candidate was built with .NET SDK 10.0.300. Each module used the repository MSTest runner with the recorded filter. The table counts each test row once. The additional adoption check is reported separately.

| Agentstration module | Passed | Failed | Skipped |
|---|---:|---:|---:|
| `Tools` | 52 | 0 | 0 |
| `Runtime.ToolCalls` | 9 | 0 | 0 |
| `Tools.Mcp` | 5 | 0 | 0 |
| `Awp` | 4 | 0 | 0 |
| `Runtime` | 46 | 0 | 0 |
| `Infrastructure` | 11 | 0 | 0 |
| `Runtime.Integration` | 71 | 0 | 31 |
| `Api.Execution` | 5 | 0 | 0 |
| `Management.Api` | 6 | 0 | 0 |
| `Api` | 25 | 0 | 0 |
| `Api.DataSources` | 11 | 0 | 0 |
| `Console.Components` | 20 | 0 | 0 |
| **Total** | **265** | **0** | **31** |

### Reproduction

The additional adoption case uses the test host from `tests/ManagementApiTestFixtures/ModelManagementApiTestBase.cs`. Start with the visible version from `InheritedPublicationMetadataUsesParentDiscoveryAndDoesNotDiscloseDeniedParents`. Give the consuming Workspace only Discover on the Instance ToolSet. Save an Agent without a ToolSet, then request the visible version with the saved ETag through `AgentManagementService.PutAgentAsync`. Expect `resource_access_denied` and check that the original ETag and empty ToolSets are unchanged. The ordinary allowed adoption is covered by `RelayPublicationsRetainIndependentVersionsAndDoNotMutateConsumers`.

Run the following from the candidate root after a Release build with the repository’s deterministic local fixtures.

```bash
dotnet test --project tests/Agentstration.Tools.Tests --configuration Release --no-build --filter "FullyQualifiedName~ToolExecutionPolicyTests|FullyQualifiedName~ToolRelayTests|FullyQualifiedName~ToolDiscoveryTests" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Runtime.ToolCalls.Tests --configuration Release --no-build --filter "FullyQualifiedName~DeferredToolBatchTests" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Tools.Mcp.Tests --configuration Release --no-build --filter "FullyQualifiedName~McpToolCatalogTests" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Awp.Tests --configuration Release --no-build --filter "FullyQualifiedName~SequentialWorkerResumesOnlyThePinnedParticipantAndItsOriginalCall|FullyQualifiedName~LeaseSafetyUsesAuthorityTimeAndHasNoGraceAfterMargin|FullyQualifiedName~WorkerOptionsRejectClearTextUnlessExplicitlyAllowed|FullyQualifiedName~RootFlowMaterialCarriesExecutionScopeAndAgentNamespaceInV1" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Runtime.Tests --configuration Release --no-build --filter "FullyQualifiedName~DeferredToolAuthorityTests|FullyQualifiedName~ToolExecutionLifecycleTests" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Infrastructure.Tests --configuration Release --no-build --filter "FullyQualifiedName~GovernedToolExecutionTests|FullyQualifiedName~FlowToolExecutorTests" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Runtime.Integration.Tests --configuration Release --no-build --filter "FullyQualifiedName~RuntimeWorkerAssignmentTests|FullyQualifiedName~ToolGovernanceAuditReaderTests" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Api.Execution.Tests --configuration Release --no-build --filter "FullyQualifiedName~CreatePreparesTheAgentAtItsDefinitionScope|FullyQualifiedName~CreateRequiresAgentUseAccessAtTheExactExecutionScope|FullyQualifiedName~RuntimeRunScopeIsImmutable|FullyQualifiedName~FreshRuntimeSchemaAllowsTheSameRunIdInDifferentWorkspaces|FullyQualifiedName~AwpWorkerCanClaimAnInstanceScopedRuntimeRun" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Management.Api.Tests --configuration Release --no-build --filter "FullyQualifiedName~ToolSetApiTests" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Api.Tests --configuration Release --no-build --filter "FullyQualifiedName~ToolRelayApiTests|FullyQualifiedName~McpToolCatalogTests|FullyQualifiedName~AdministrativeFlowToolsPersistLogicalScopeSeparatelyFromOperationalPlacement|FullyQualifiedName~ToolDefinitionHistoryAndConsumersUseTheRequestedOwnerDespiteAWorkspaceHomonym|FullyQualifiedName~RejectedPolicyLeavesThePublishedVersionAndDraftAvailableForCorrection|FullyQualifiedName~ProtectedInputsAreRejectedBeforeDurableFlowSubmission|FullyQualifiedName~ToolGovernanceAuditEndpointTests" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Api.DataSources.Tests --configuration Release --no-build --filter "FullyQualifiedName~DeferredRunHistorySurvivesReopeningAndCancellationRequiresWriteAccess|FullyQualifiedName~DeferredKnowledgeResumesAfterAuthorityRestart|FullyQualifiedName~MixedApprovalSurvivesRestartAndResumesEachFlowCallOnceInOrder|FullyQualifiedName~DeferredToolRejectsUnknownArgumentsBeforePersistingOrInvokingTheBatch|FullyQualifiedName~PublishedDeferredFlowToolReleasesTheOnlyWorkerSlot|FullyQualifiedName~UnsupportedFlowShapesRefusePublishedDeferredToolsAtMaterialAdmission|FullyQualifiedName~SequentialWorkflowRestoresItsParticipantCheckpointAfterAuthorityRestart|FullyQualifiedName~CancelledSequentialWorkflowDiscardsTheCheckpointAndCannotResumeAfterRestart" --minimum-expected-tests 1 --output Detailed
dotnet test --project tests/Agentstration.Console.Components.Tests --configuration Release --no-build --filter "FullyQualifiedName~WaitingRunExposesCancellationAccordingToTheScopedPermission|FullyQualifiedName~CausalitySeparatesInvocationsWhenTheProviderReusesACallIdInTheSameTurn|FullyQualifiedName~ToolGovernanceAuditConsoleTests|FullyQualifiedName~OwnerReaderCanInspectToolDefinitionButCannotEditActivateOrDeleteIt|FullyQualifiedName~ToolPermissionChangesRetainTheDefinitionDraftThenPurgeItImmediatelyOnReadLoss|FullyQualifiedName~RelayPermissionChangesRetainInvalidBindingsThenPurgeThemImmediatelyOnReadLoss|FullyQualifiedName~ExecutionAndDefinitionWritesKeepIndependentPermissions|FullyQualifiedName~ToolResponsesLoadOnDemandAndTheModalShowsTheFullRetainedCapture" --minimum-expected-tests 1 --output Detailed
```
