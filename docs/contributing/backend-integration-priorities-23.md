# Targeted review of 23 priority backend integration cases

These are the 23 open priorities after the 20 ASC migrations. The selection covers 18 methods in seven projects at `29a14735`. All 23 passed in a targeted Release replay. The host probe recorded **seven builds and starts across six cases**. The other 17 cases had zero host starts. Sixteen of those 17 initialize real SQLite as part of setup. The remaining case verifies the registered OIDC selector through dependency injection. [Original 555-case inventory](backend-integration-review-555.md)

| Proposed action | Original cases |
| --- | ---: |
| Transfer the rule to Fast | **16** |
| Split the rule and protect the real boundary with an integration witness | **4** |
| Keep the current integration witness | **3** |

The 16 transfer candidates include one direct parser and validator test and 15 in-process component cases. The four split cases contain several assertions each. The number of Fast tests and remaining hosts depends on how the integration witnesses are reused. The two retained hosted cases are the audit endpoint and server-side AEP options. OIDC is the third retained case and starts zero hosts.

The two Sources cases have since moved to Fast. The original assessment below records the starting point. [Sources migration](#sources-migration)

## Case-by-case assessment

### Api.Flows (10 cases)

**Destination** `Agentstration.Flows.Tests`.

The three flags shown in the output-contract variants are direct input, caller-supplied output contract and an incompatible output already declared by the child, in that order.

| Case | Action | Observable contract | Next evidence |
| --- | --- | --- | --- |
| [`CompositionParametersKeepTheirSmallerLiteralBudget`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L80) | Component | The compiler rejects the literal parameter object containing a 65,536-character label. | Assert `flow_composition_parameters_invalid` at the composition entry point before child lookup. The existing generic payload-budget tests cover another limit. |
| [`CompositionRejectsCyclesInvalidParametersAndIncompatibleChildContracts`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L179) | Component | The real compiler distinguishes a wrong parameter type, a cycle back to the parent and an incompatible child contract. | Assert separate codes `flow_composition_value_invalid`, `flow_composition_cycle` and `flow_composition_contract_incompatible`. Parameterize the cases when the graph fixture makes the differences clear. |
| [`CompositionTranslatesOutsideScopeReferencesIntoValidationFailures`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L116) | Component | An explicitly referenced foreign workspace produces `flow_composition_child_unavailable`. | Use the real `FlowService` scope resolution. Supply exact Flow versions through the repository. Keep the existing route-level hierarchy and homonym tests. |
| [`InvalidTransformationContractsCreateNeitherResourceNorDraft`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowTransformationDraftTests.cs#L79) unknown type | Component | An unknown JSON Schema type rejects the transformation draft. | Use the real draft service and validators. Assert `flow_transformation_contract_invalid` and observe both no Flow creation and no draft write. |
| [`InvalidTransformationContractsCreateNeitherResourceNorDraft`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowTransformationDraftTests.cs#L79) empty oneOf | Component | An empty `oneOf` rejects the transformation draft. | Keep the same code and both no-write guarantees for this separate schema shape. |
| [`OnlyGovernedBoundaryCallsCanSupplyAnUndeclaredOperationOutputContract`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L39) (False,False,False) | Component | Indirect call without an output contract rejects the child. | Assert the real compiler emits `flow_composition_contract_incompatible`. |
| [`OnlyGovernedBoundaryCallsCanSupplyAnUndeclaredOperationOutputContract`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L39) (False,True,False) | Component | Giving an indirect call an output contract still rejects the child. | Use the same diagnostic. Treat the declaration and the direct-input flag as independent inputs. |
| [`OnlyGovernedBoundaryCallsCanSupplyAnUndeclaredOperationOutputContract`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L39) (True,False,False) | Component | Direct input alone does not supply the missing output contract. | Assert the same diagnostic with an empty literal-parameter object. |
| [`OnlyGovernedBoundaryCallsCanSupplyAnUndeclaredOperationOutputContract`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L39) (True,True,False) | Component | Direct input and an explicit compatible contract allow an otherwise undeclared output. | Assert the receipt retains the exact schema and the compiled `extensions` transformation has a schema. |
| [`OnlyGovernedBoundaryCallsCanSupplyAnUndeclaredOperationOutputContract`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L39) (True,True,True) | Component | An explicit incompatible child output still rejects the call even when the caller provides a compatible override. | Assert rejection with the child declaring an array and the caller supplying an object. |

### Api.DataSources (3 cases)

**Destination** `Agentstration.DataSources.Tests`, `Agentstration.Flows.Tests` for preview rules, and Infrastructure for the ASC schema/storage boundary.

| Case | Action | Observable contract | Next evidence |
| --- | --- | --- | --- |
| [`InvalidCompositionCannotInventParametersOverrideConnectionOrEscapeTheStorageEnvelope`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.cs#L620) | Split | An operation parameter is required, five disallowed prefixes fail, inline connection settings and a legacy profile fail, and the effective prefix cannot exceed the resolved Storage envelope. | Test `ValidateValue` and `Partition` directly for their own rules. Exercise the real management service for connection/profile guards. Keep real Storage-envelope enforcement and exact scoped resolution in integration. The storage exception is a separate assertion. |
| [`PreviewStopsBeforeAnArbitraryFlowAndKeepsItsInput`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.Samples.cs#L119) | Split | Replay rejects a non-transformation Flow with `preview_flow_unsupported`, returns a single value and makes no second sample acquisition. | Exercise the real `SourceSequenceService` with a pinned non-transformation graph and a ready sample. Compare the returned JSON with the original input and preserve the one-acquisition check at `SourceSampleService` or in its existing hosted witness. |
| [`IncompatibleDocumentSchemaIsRejectedBeforePhysicalAccess`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.DataSources.Tests/SchemaCollectionBindingTests.cs#L74) | Split | Reconciliation refuses the unsupported `pattern` schema with `storage_collection_schema_invalid`. The real binding fixture records zero configurations. | Test `AscDocumentSchemaDefinitionValidator` directly, including the diagnostic path. Test real reconciliation ordering against a recording mapping boundary, seeded storage type/version and ETag, then assert no configure request. Keep the protected binding and provider enforcement witnesses. |

### Api.Execution (2 cases)

**Destination** `Agentstration.Work.Tests` and `Agentstration.Runtime.Tests`.

| Case | Action | Observable contract | Next evidence |
| --- | --- | --- | --- |
| [`WorkIsRejectedBeforeQueueingWithoutAnExecutionScope`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Execution.Tests/WorkPlaneTests.cs#L948) | Component | Submitting without an authenticated execution scope returns `work_execution_scope_required` and the fake gateway has no request. | Construct the real `WorkItemService` with an empty collection of scope accessors. Use the existing repository and gateway ports. Assert no work is stored or queued. |
| [`UnsupportedRuntimeParameterIsRejectedBeforeRunCreation`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Execution.Tests/RuntimeRunTests.cs#L141) | Component | The parameter `model` is rejected with `runtime_parameter_unsupported`. | Call real `RuntimeRunService.CreateAsync` with valid surrounding input. The original asserts only the code. Add explicit observations that the run store and queue receive no write. |

### Api.Resources (2 cases)

**Destination** `Agentstration.Sources.Tests`.

| Case | Action | Observable contract | Next evidence |
| --- | --- | --- | --- |
| [`BindingConfigurationRejectsDuplicateUnknownWrongKindAndMissingSelectionsAsync`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Resources.Tests/SourceTests.cs#L616) | Component | Duplicate, unknown, wrong-kind and unresolved-provider selections yield four different errors. | Use the real source binding service with seeded scope, published version UID, ETag and provider resolution through existing ports. Keep the four codes distinct. Assert that rejection produces no configuration write. |
| [`ImportRejectsInvalidCompatibilityVersionsAndIntervalsAsync`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Resources.Tests/SourceTests.cs#L105) | Unit | The import rejects a malformed version, a channel without minimum compatibility and an exclusive maximum below the minimum. | Pass the original YAML variants through `SourceManifestReader.Read` and its real validator. Verify the three codes. The current Fast evaluator checks supported ranges after parsing. |

### Management.Storage (2 cases)

**Destination** `Agentstration.Infrastructure.Tests` for the Flow target adapter and Trigger management.

| Case | Action | Observable contract | Next evidence |
| --- | --- | --- | --- |
| [`TargetValidatorAllowsPackNamespaceWithinWorkspaceAndRejectsAnotherWorkspaceAsync`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Management.Storage.Tests/TriggerTests.cs#L99) | Component | A pack-namespaced Flow in the current workspace returns its exact version, UID and hash. A sibling workspace Flow is rejected. | Use the real `FlowTriggerTargetValidator` and `FlowService` with seeded versions in an `IFlowRepository` double. Preserve the visibility check and confirm the positive identity fields. |
| [`TriggerRejectsRawCredentialsButAllowsExplicitReferencesAsync`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Management.Storage.Tests/TriggerTests.cs#L78) | Component | Nested raw credentials are rejected. An explicit `credentialRef` remains unchanged on the accepted Trigger. | Exercise real `TriggerManagementService.CreateAsync`. Seed the operational context, use a recording resource store and keep the scheduler as a controlled boundary. Verify both the rejection and accepted value. |

### ModelProviders.Integration (2 cases)

**Destination** `Agentstration.ModelProviders.Tests` for the client orchestration. Keep the server witness in Integration.

| Case | Action | Observable contract | Next evidence |
| --- | --- | --- | --- |
| [`ProviderRejectsAParameterChangedToADisallowedValueBeforeInvocation`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.ModelProviders.Integration.Tests/AepVerticalTests.cs#L399) | Split | A scoped parameter resolves from an allowed value to a disallowed value. The real adapter throws a configuration error containing `bound_value_not_allowed`. The provider saw only the first invocation. | In the Fast model project, keep the real adapter, client and bound-value validator. Use an HTTP handler for the manifest and model response plus a stateful resolver with distinct values. Assert the exact lookup address and one functional request. An isolated allowed-values test alone misses rereading the parameter. |
| [`ServerRejectsInvalidOptionsBeforeInvokingProvider`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.ModelProviders.Integration.Tests/AepVerticalTests.cs#L73) | Keep | The AEP chat endpoint receives a valid pinned option-set identity with an unsupported option and returns `invalid_options`. The registered provider invocation count stays zero. | Keep this server-side witness. The standalone AEP schema tests cover validation rules, while client-side adapter tests cannot show when the actual server gates the provider. |

### Api (2 cases)

**Destination** Keep in `Agentstration.Api.Tests`.

| Case | Action | Observable contract | Next evidence |
| --- | --- | --- | --- |
| [`OidcApisPreferBearerButAcceptTheTrustedConsoleSession`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Tests/ApiAuthenticationRegistrationTests.cs#L20) | Keep | The registered OIDC policy chooses Bearer with no cookie, the trusted Console session with just a cookie and Bearer when both exist. | Keep the selector retrieved from the real options monitor after `AddAgentstrationApi`. This small DI test verifies the registration and selection together without starting the app. |
| [`EndpointRejectsUnknownDecisionBeforeReadingAuditStore`](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Tests/ToolGovernanceAuditEndpointTests.cs#L58) | Keep | The audit endpoint returns HTTP 400 for an unknown decision and the recording reader sees no query. | Keep the actual endpoint, binding and Problem Details mapping. The predicate is private and the current test already controls the only data dependency. The positive endpoint test checks successful binding, a different contract. |

## Integration witnesses and implementation order

- **Start with the three hosted DataSources cases and the client-side AEP case.** They account for five observed starts across four cases. For the preview, compare the input and operation call count with `RawSampleCallsOnlyTheOperationAndReplaysTheSameInputWithoutProductionHistory`. For the schema, retain the provider enforcement of `CollectionAdoptsExactParentSubschemaAndProviderEnforcesItWithoutRegistryLookups` and the concrete HTTP error mapping of `CollectionManagementAcceptsLocalSchemaDefinitionsAndReportsPreciseUnsupportedFields`. Verify separately that reconciliation stops before configuration. For the composition case the real envelope rejection still needs a witness through the Storage adapter. [Existing sample witness](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.Samples.cs#L20) · [Existing storage binding witness](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.DataSources.Tests/SchemaCollectionBindingTests.cs#L16) · [HTTP schema witness](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.DocumentSchemas.cs#L18)

- **Move Flows as one coherent batch.** The ten variants reuse graph construction and the real Flow services. Stub `IFlowRepository` on exact scope, namespace, name and version. Keep authored and resolved graphs real. Retain the published graph and exact-version readback, the real drafts publication path and HTTP scope isolation. The existing Fast `FlowCompositionValueTests` and `FlowGraphContractResolutionTests` cover value rules and schema selection, while these ten check the composition or draft pipeline. [Pinned composition witness](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L129) · [Draft publication witness](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowTransformationDraftTests.cs#L12) · [Scope witness](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Flows.Tests/FlowTests.ScopeVisibilityApi.cs#L22)

- **Move Work, Runtime, Sources and Triggers in small family commits.** Keep authenticated Work submission and Runtime dispatch through real API and stores. Keep real Source imports and stored bindings, including ETags and authorization. Keep persisted Trigger scheduling and real Flow visibility through SQLite. Moq is appropriate for exact repository queries and for rejecting writes or queue calls where those effects are part of the guarantee. Use a simple stateful fake for reusable stored versions or evolving parameter values. [Work API](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Execution.Tests/WorkPlaneTests.cs#L770) · [Runtime API](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Execution.Tests/RuntimeRunTests.cs#L329) · [Source binding](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Api.Resources.Tests/SourceTests.cs#L533) · [Trigger scheduling](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/tests/Agentstration.Management.Storage.Tests/TriggerTests.cs#L58)

## Constraints and acceptance evidence

- The DI selector, audit HTTP 400 and server-side AEP ordering tests retain their real boundaries. The actual implementations live in the identity registration module, the audit endpoint, and the registered AEP chat handler. [OIDC registration](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/src/Agentstration.Identity.Api/IdentityApiModule.cs#L114) · [Audit endpoint](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/src/Agentstration.Tools.Api/Api/ToolGovernanceAuditEndpoints.cs#L61) · [AEP chat handler](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/aep/src/Agentstration.Aep.AspNetCore/AepServer.cs#L546)

- Current discovery gives `Api.Resources.Tests` **79 cases for a CI minimum of 79**. Moving its two priority cases would require a routing and count adjustment or retaining equivalent hosted assertions there. The ten Flow transfers would leave 82 against 80. The two Execution transfers would leave 65 against 58. These counts apply to the analysis revision. [Current CI thresholds](https://github.com/gbaudrit/agentstration/blob/29a147356590c9158a571894f68c1c781f3d9b90/.github/workflows/ci.yml#L281)

- The replay selected all 23 exact MSTest cases by method, verified each displayed parameter row in TRX and used the .NET hosting diagnostic startup hook to count `HostBuilt` and `ApplicationStarted`. The tests ran from Release assemblies with the repository .NET SDK on Debian 13. This is a baseline and source review. No replacement case was implemented or measured.


## Sources migration

The two cases from `Agentstration.Api.Resources.Tests` now run in `Agentstration.Sources.Tests`. The current review backlog is **533 cases**, with **21 priorities** from this analysis still to resolve.

| Original case | Replacement | Guarantee |
| --- | --- | --- |
| `ImportRejectsInvalidCompatibilityVersionsAndIntervalsAsync` | `SourceManifestBehaviorTests.ReaderRejectsInvalidCompatibilityVersionsAndIntervals` | Three rows run the production YAML reader and validator. They assert the original diagnostic for a malformed version, a missing minimum version, and an invalid exclusive upper bound. |
| `BindingConfigurationRejectsDuplicateUnknownWrongKindAndMissingSelectionsAsync` | `SourceProviderManagementTests.BindingConfigurationRejectsDuplicateUnknownWrongKindAndMissingSelectionsAsync` | One component test runs real import, binding and resource reference resolution. Each of the four rejected selections returns the same code and leaves the stored bindings and ETag intact. |

The binding test uses the existing in-memory store. [Manifest tests](https://github.com/gbaudrit/agentstration/blob/6a6a7c4e6e4131d67267dbd810df893dcb11c825/tests/Agentstration.Sources.Tests/SourceManifestBehaviorTests.cs#L81) · [Binding test](https://github.com/gbaudrit/agentstration/blob/6a6a7c4e6e4131d67267dbd810df893dcb11c825/tests/Agentstration.Sources.Tests/SourceProviderManagementTests.cs#L189) Moq provides the external manifest retrieval and verification index boundaries using the repository's centrally pinned version. The test uses a strict double for remote manifest retrieval because the supplied YAML is local. The verification index returns the absence of an external observation.

The SQLite test `BindingSelectionIsExplicitReusableAndExcludedFromPublishedVersionsAsync` still checks stored selections, reuse across versions and ETag-based changes. `ImportedVersionsSurviveAStoreRestartAsync` still reopens the store. `SourceBindingApiRequiresPlatformAdministratorAsync` still verifies the actual HTTP authorization rule.

The Resources diagnostics minimum follows its complete discovered inventory from 79 to 77. The Sources assembly has 38 cases, including the four replacement MSTest rows. The four targeted Fast cases passed without network access and registered zero host builds or starts. Both functional lanes continue to run their existing project assignments.

## DataSources and AEP migration

The four cases below were replayed from `5300a6da` before migration. Four application starts came from the three DataSources cases and one came from the AEP client case. The four original cases become eleven Fast cases and one focused Integration case. Seventeen of the 21 priorities listed after the Sources migration remain open.

| Original behavior | Replacement evidence | Retained integration evidence |
| --- | --- | --- |
| Reject missing operation parameters, five invalid prefixes, inline connection configuration, a simultaneous legacy profile and an effective partition outside the Storage envelope. | `DatasetAdmissionTests` has eight direct cases against the real operation argument validator, partition rule and resource admission rules. | `DatasetCannotEscapeTheResolvedStorageEnvelope` still creates and resolves an exact Storage revision through the application. It verifies the real adapter's `storage_content_forbidden` diagnostic with status 403. |
| Reject a pinned non-transformation Flow, keep the captured preview input and reuse the original acquisition. | `SourceSequencePreviewTests.PreviewStopsBeforeAnArbitraryFlowAndKeepsItsInput` instantiates the real Flow service and replay engine. Moq provides the exact Flow resource and published version. The test checks the rejection, its position and equality of the original JSON. | `RawSampleCallsOnlyTheOperationAndReplaysTheSameInputWithoutProductionHistory` checks the HTTP sample and replay path, a single operation invocation and empty production acquisition history. Both preview outcomes consume the stored sample through the same `SourceSampleService.ReplayAsync` path. |
| Reconciliation rejects an unsupported `pattern` before physical configuration. | `StorageSchemaReconciliationTests.IncompatibleDocumentSchemaIsRejectedBeforePhysicalAccess` runs the real reconciler and ASC schema validator against a pinned Storage type and ETag. It verifies the full diagnostic path, and verifies that the service performs no mapping lookup, remote export inspection or Storage write. | `CollectionAdoptsExactParentSubschemaAndProviderEnforcesItWithoutRegistryLookups` still reaches the ASC binding and provider. `CollectionManagementAcceptsLocalSchemaDefinitionsAndReportsPreciseUnsupportedFields` still exercises the HTTP error mapping. |
| Re-resolve the exact scoped parameter, reject a newly disallowed value and send one functional AEP model request. | `Agentstration.ModelProviders.Tests.AepVerticalTests.ProviderRejectsAParameterChangedToADisallowedValueBeforeInvocation` runs the real adapter, client and bound-value validator with a mutable parameter resolver and an in-process HTTP handler. It checks both exact parameter resolutions, the allowed value on the first wire request and the absence of a second model invocation. | `ServerRejectsInvalidOptionsBeforeInvokingProvider` and `ProviderParametersStayIsolatedAcrossDiscoveryChatAndStreaming` retain the real AEP server boundary, provider gating and bound-value behavior. |

### Focused replay

Three Release runs per selected project used the same Debian 13 machine and repository .NET 10 SDK. Each run started a fresh MSTest process. The PostgreSQL opt-in was unset. Wall time includes runner startup, fixture and test execution. Restore and build are outside the timed interval. The .NET hosting diagnostic probe captured `HostBuilt` and `ApplicationStarted`. The table uses named test filters and sums the resulting project medians. Companion integration witnesses were selected separately from the benchmark so their repeated cost does not affect the comparison.

| Selected project and phase | Cases | Median wall time | Hosts built and started |
| --- | ---: | ---: | ---: |
| Before, DataSources API | 3 | 16.032 s | 4 |
| Before, ModelProviders Integration | 1 | 0.746 s | 1 |
| After, DataSources API | 1 | 8.713 s | 1 |
| After, DataSources Fast | 8 | 0.350 s | 0 |
| After, Flows Fast | 1 | 0.480 s | 0 |
| After, Infrastructure Fast | 1 | 0.522 s | 0 |
| After, ModelProviders Fast | 1 | 0.423 s | 0 |

All targeted replays passed. The sum of the medians fell from 16.778 s to 10.488 s, a gain of **6.290 s (37.5%)**. Four of five observed host starts were eliminated. The eleven Fast cases account for 1.775 s across four runners. The remaining host verifies the exact Storage envelope through the real integration.

## Flow composition and draft migration

Ten SQLite-backed cases from `Agentstration.Api.Flows.Tests` now run as twelve component cases in `Agentstration.Flows.Tests`. The two additional rows make the original combined parameter, cycle and input-contract test independently diagnosable. Seven historical priorities remain after this batch. The Work/Runtime and Trigger pairs are candidates for Fast. The OIDC selector, audit endpoint and server-side AEP options are integration witnesses.

| Original behavior | Replacement evidence | Retained integration evidence |
| --- | --- | --- |
| An undeclared operation output is rejected for indirect calls with or without a supplied contract, and for direct calls without a supplied contract. | `FlowCompositionTests.UndeclaredOperationOutputRequiresDirectInputAndAnExplicitContract` checks the same three combinations and the original diagnostic. | `CompositionPinsOrderedCallsAndLiteralParametersWithoutRemovingFixedSteps` covers the persisted template, active-version changes and exact-version readback. |
| Direct input with an explicit compatible contract compiles and carries the schema in the receipt. An array explicitly declared by the child still rejects the object contract. | `DirectOperationKeepsTheSuppliedContractInItsReceiptAndCompiledGraph` checks the exact JSON in the receipt and schema of the compiled boundary. `SuppliedContractCannotOverrideAnIncompatibleDeclaredOperationOutput` checks the original diagnostic. | The pinned composition witness checks the real publish and resolve path. The treatment of the declared and supplied schemas is local to the compiler. |
| The literal budget rejects the 65,536-character label. | `CompositionParametersKeepTheirSmallerLiteralBudget` checks the diagnostic with a strict repository. Resolving a child before rejecting the literal fails the test. | The pinned composition witness checks readback of accepted literal parameters. |
| A reference to a foreign workspace maps to `flow_composition_child_unavailable`. | `CompositionTranslatesOutsideScopeReferencesIntoValidationFailures` resolves the visible version, rejects the explicit foreign homonym and verifies that the foreign resource is never read. | `ExactFlowReadsOutsideTheWorkspaceHierarchyReturnNotFoundWithoutSubstitutingAHomonym` covers the real HTTP and hierarchy boundary in four workspace and namespace combinations. |
| A numeric label, a call back to the template and an incompatible child input have distinct diagnostics. | Two rows of `CompositionRejectsInvalidParametersOrAnIncompatibleChildInput` and `CompositionRejectsAChildCallBackToThePublishedTemplate` assert the original diagnostic of each behavior. | The pinned composition witness covers the same persisted template and child loading path for accepted inputs. |
| An empty `oneOf` and an unknown JSON Schema type reject a transformation without creating a Flow resource or draft. | `FlowTransformationDraftValidationTests.InvalidTransformationContractsCreateNeitherResourceNorDraft` checks both diagnostic rows and verifies that neither creation operation reaches the repository. | `TransformationDraftCreatesAndPublishesTheDirectContentContractInItsOwnerScope` and `TransformationDraftPreservesAndPublishesUnconstrainedAndDerivedContracts` check real draft creation and scoped publication. |

The compiler, Flow service, draft service, contract rules and hashing are production code. Each replacement case creates one Moq double at `IFlowRepository`. The lookup setups address exact scope, namespace, name and version. The budget test uses the strict behavior to detect a forbidden lookup. The other cases use loose behavior and assert outcomes, with explicit checks for forbidden reads and writes where relevant. These tests reuse the existing repository contract and centrally pinned Moq reference. No new fake or production refactoring was needed.

### Focused Flow replay

The before revision is `82cab819`. Each column is three fresh .NET 10 MSTest runs in Release on the same Debian 13 machine. The runner executes the filtered cases in one project per invocation with the same parallelism settings. Wall time includes runner startup, fixture and test execution. Restore and compilation are outside the timed interval. The host startup hook observed both construction and start events. SQLite use is determined from each case's fixture, which calls `SqliteFlowRepository.InitializeAsync` through the real Flow service before every original case.

| Metric | Before | After |
| --- | ---: | ---: |
| Integration cases in the focused selection | 10 | 0 |
| Component cases in the focused selection | 0 | 12 |
| Cases requiring a SQLite database | 10 | 0 |
| Hosts built and started | 0 | 0 |
| Wall time per replay | 1.907 s, 1.511 s, 1.473 s | 0.576 s, 0.603 s, 0.574 s |
| Median wall time | 1.511 s | 0.576 s |

All replays passed. The median fell by **0.935 s (61.9%)** for the selected cases. A shared suite process can amortize runner and provider initialization, so the focused reduction does not estimate overall CI savings. The twelve component cases also passed with four MSTest workers running in method-level parallel mode. The ten retained publication, resolution and HTTP scope witness cases passed separately. The complete Flows API module passed all 82 cases against its existing CI minimum of 80.

To reproduce, build the selected revision with the repository .NET SDK, then run each command three times from the repository root with a fresh process and time only the `dotnet` invocation.

```sh
dotnet tests/Agentstration.Api.Flows.Tests/bin/Release/net10.0/Agentstration.Api.Flows.Tests.dll \
  --filter 'FullyQualifiedName~OnlyGovernedBoundaryCallsCanSupplyAnUndeclaredOperationOutputContract|FullyQualifiedName~CompositionParametersKeepTheirSmallerLiteralBudget|FullyQualifiedName~CompositionTranslatesOutsideScopeReferencesIntoValidationFailures|FullyQualifiedName~CompositionRejectsCyclesInvalidParametersAndIncompatibleChildContracts|FullyQualifiedName~InvalidTransformationContractsCreateNeitherResourceNorDraft' \
  --minimum-expected-tests 10 --progress off

dotnet tests/Agentstration.Flows.Tests/bin/Release/net10.0/Agentstration.Flows.Tests.dll \
  --filter 'FullyQualifiedName~Flows.Tests.FlowCompositionTests|FullyQualifiedName~Flows.Tests.FlowTransformationDraftValidationTests' \
  --minimum-expected-tests 12 --progress off
```

## Work and Runtime admission migration

Two SQLite-backed cases moved from `Agentstration.Api.Execution.Tests` to the owning Fast projects. Each uses the production application service and two Moq doubles at the store and dispatch boundaries. Both tests verify the original diagnostic and make absence of persistence and dispatch explicit. The test projects use the centrally pinned Moq package. The Work test project references the existing Application project that owns `WorkItemService`.

| Original behavior | Replacement evidence | Retained integration evidence |
| --- | --- | --- |
| Reject Work submission without an authenticated execution scope, before queueing. | `WorkSubmissionTests.WorkIsRejectedBeforeQueueingWithoutAnExecutionScope` passes an empty collection of execution-scope accessors to the actual Work service. It checks `work_execution_scope_required`, no item creation and no request to the execution gateway. | `WorkApiValidatesCreatesGetsAndReportsUnavailableResult` exercises valid authenticated Work submission and readback through HTTP and the real store. |
| Reject the unsupported `model` parameter before Runtime Run creation. | `RuntimeRunAdmissionTests.UnsupportedRuntimeParameterIsRejectedBeforeRunCreation` supplies valid surrounding input to the real Runtime service. It checks `runtime_parameter_unsupported`, no run creation and no queue write. | `RuntimeApiDispatchesRunWithoutExecutingItInWebOrCreatingWorkItem` exercises real HTTP, persistence and dispatch. `CreateRequiresAgentUseAccessAtTheExactExecutionScope` verifies the separate authorization boundary. |

Three fresh Release MSTest processes per project ran on the same Debian 13 machine and .NET 10 SDK. The before revision is `ddb68011`. Each replay filters by the two method names above and verifies every selected row in TRX. Wall time includes runner startup, fixture and execution. Restore and compilation are excluded. There were zero host builds or starts in both selections. The SQLite count comes from the two original fixture initializations. The three retained witnesses also passed in a separate replay.

| Focused selection | Cases | SQLite cases | Wall times | Median |
| --- | ---: | ---: | --- | ---: |
| Before, Execution API | 2 | 2 | 1.732 s, 1.415 s, 1.418 s | 1.418 s |
| After, Work Fast | 1 | 0 | 0.369 s, 0.367 s, 0.356 s | 0.367 s |
| After, Runtime Fast | 1 | 0 | 0.437 s, 0.493 s, 0.401 s | 0.437 s |

The sum of the process medians fell from 1.418 s to 0.804 s, a **43.3%** reduction for those behaviors. Launching separate Fast runners includes a process startup cost for each family. Whole-suite CI timing depends on shared initialization and module scheduling.

## Trigger management and Flow target migration

Two SQLite-backed cases moved from `Agentstration.Management.Storage.Tests` to three component cases in `Agentstration.Infrastructure.Tests`. The real Trigger management service uses the real request-context adapter and Quartz schedule rules. Moq provides the resource store, scheduler projection and target-resolution boundary for static input validation. The separate target test exercises the real Trigger target validator, Flow service and scope hierarchy adapter against seeded scope and Flow storage responses.

| Original behavior | Replacement evidence | Retained integration evidence |
| --- | --- | --- |
| Reject an embedded credential in nested Trigger JSON and preserve an explicit reference when creating a Trigger. | `TriggerManagementTests.RawCredentialsInNestedTriggerInputAreRejectedBeforeStorageAndScheduling` checks the credential diagnostic and verifies that neither storage nor scheduler is called. `ExplicitCredentialReferenceIsPreservedWhenCreatingATrigger` checks the exact stored reference in the operational Workspace. | `TriggerCreateUpdateAndDisableUseEtagAndReconcileAsync` still persists and updates a Trigger through the real store and checks ETags and scheduler reconciliation. |
| Resolve a Flow in the installed Pack namespace in the current Workspace and reject an identically namespaced Flow from another Workspace. | `FlowTriggerTargetTests.TargetValidatorAllowsPackNamespaceWithinWorkspaceAndRejectsAnotherWorkspaceAsync` asserts the exact namespace, Workspace, version, UID and hash. It asserts the rejection diagnostic and verifies that no repository lookup enters the foreign Workspace. | `AncestorFlowRequiresDiscoverAndUseAndRejectsStaleIdentityAsync` still reads a real published Flow and exercises its bound identity. `ScheduledFiringUsesExactOperationalWorkspaceForHomonymousTriggersAsync` keeps the real scoped storage guarantee. `OccurrenceStoreIsIdempotentWorkspaceScopedAndSurvivesRestartAsync` and `ScheduledFiringSubmitsAtMostOneWorkForTheOccurrenceAsync` keep recovery and deduplication evidence. |

The same three-run Release protocol used for Work and Runtime compared the two original method filters on `ddb68011` with `FlowTriggerTargetTests|TriggerManagementTests` in the Fast Infrastructure project. All five retained Trigger witnesses passed separately.

| Focused selection | Cases | SQLite cases | Wall times | Median |
| --- | ---: | ---: | --- | ---: |
| Before, Management Storage | 2 | 2 | 1.580 s, 1.566 s, 1.738 s | 1.580 s |
| After, Infrastructure Fast | 3 | 0 | 0.549 s, 0.533 s, 0.618 s | 0.549 s |

The median fell by **1.031 s (65.3%)**. Combined with Work and Runtime, the sum of project medians fell from **2.998 s to 1.353 s (54.9%)**. Both Trigger selections recorded zero host builds or starts. All five new cases use Moq, with 2.4 dependencies mocked per case on average and a maximum of three. No stateful fake or production change was needed.

The original review of 23 priorities is resolved. Twenty cases were migrated or split, and three were intentionally retained. The retained cases verify the real OIDC registration, HTTP audit request handling and server-side AEP option gating.
