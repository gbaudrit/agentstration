# Integration test migration plan

This rollout starts with the repository instructions, then moves one family of tests at a time. Agents and reviewers use the same guidance for new behavior, regression tests and migrations. The examples below identify where to start and which existing checks protect each change. [Agent instructions](https://github.com/gbaudrit/agentstration/blob/main/AGENTS.md#tests) · [Choosing a test level](testing.md#choosing-a-test-level) · [Using Moq at a boundary](testing.md#using-moq-at-a-boundary) · [Migrating integration tests](testing.md#migrating-integration-tests)

The [report for batches 15–19](backend-hosted-test-migration-50.md) traces 50 hosted backend cases, their replacements and the remaining review work.

The [host-free backend reassignment](backend-host-free-routing.md) records the disposition of all 470 remaining host-free candidates. The [review of the 555 remaining integration candidates](backend-integration-review-555.md) includes the case inventory, proposed split priorities and retained integration witnesses.

## Audited baseline

The audit of `main` at `db4546b0` identified **1,337 backend integration cases**, including the standalone AEP SDK. One case is one discovered MSTest invocation, including each data row. The proposed destinations combine source analysis, observed host starts and targeted review. Confirm each case against the implementation revision before changing it.

| Audit decision | Backend cases | Work implied |
| --- | ---: | --- |
| Split the evidence across levels | 661 | For 12 cases, extract unit coverage. For 644, extract component coverage. For five, both levels contribute. Identify the distinct boundary assertions that each integration test still needs. |
| Candidate for full transfer | 37 | Two product cases started a host. The other 35 exercised outgoing HTTP diagnostics and built a host, with zero observed starts. |
| Transfer demonstrated on the DataSources POC branch | 2 | Reconcile the original RSS rows, their replacements and the retained provider tests against the migration revision. |
| Keep at integration level | 637 | The observed guarantee depends on a technical boundary, including checks that run only in a dedicated provider profile. |

Of the **818 backend cases with an observed host start**, 415 contained a potentially transferable guarantee. **413 of those 415** are candidates for a split. They may still need a host to exercise their integration assertions. Count actual starts again after each batch. The separate .NET frontend review identified 15 cases to split and 18 to retain. Browser journeys follow the UX validation workflow. [UX test instructions](https://github.com/gbaudrit/agentstration/blob/main/automation/playwright/AGENTS.md)

## Rollout by batch

| Stage | Scope and first cases | Evidence to close the stage |
| --- | --- | --- |
| **0. Adopt the instructions** | Use the repository rules and testing guide in agent tasks and reviews. Calibrate the choice of level against a pure size limit, a mapping with a publication boundary, and recovery after an actual host restart. | Reviewers can identify the observable failure, choose the level and name the integration check needed for recovery. |
| **1. Classify existing cases and apply the rules to new work** | Review the 197 backend unit tests, 333 backend component tests and 13 backend architecture checks already assigned to the Integration lane. Review the 43 integration cases identified in Fast. Preserve SDK ownership and existing provider profiles when improving selection. | Compare discovered case identities and data rows before and after each move. Run the affected selections and verify the actual dependencies of the cases in Fast. |
| **2. Pilot full transfers** | Start with the two RSS precedents. Then exercise the invalid raw sample and permissive RSS transformation as production components. Then review the 35 outgoing HTTP diagnostics variants for handler behavior, production registration and configuration binding. | Run the replacement cases alongside the checks for resource access, profile binding and handler registration. Record host builds and starts separately. |
| **3. Split mixed scenarios** | Start with the five ASC byte-range cases and retain an MCP transport check. Continue with DataSources, Flows, resources and other audited families. Review the database, authorization and recovery assertions with the owner of the boundary. | The migration record links each affected variant to its replacement assertions and any retained integration case. Record results from the provider profiles that exercise those boundaries. A batch can retain every integration case when each still supplies distinct evidence. |
| **4. Measure and expand** | For each completed family, count cases by level, host builds and starts, database use, skipped cases and covered behaviors. Measure the median local validation time over repeated runs with comparable scope, options and parallelism. | Use the results and any gaps to choose the next family. Evaluate changes to CI profiles after measuring completed batches. |

The two full-transfer candidates with observed starts illustrate the pilot. The invalid sample must remain inspectable as raw data and must produce the existing error when requested as a conformant preview. The RSS profile must preserve the expected item content when titles and GUIDs are missing. The component tests can exercise the sample service and the actual XML transformation. Retained integration cases cover workspace access and the deployed profile wiring respectively. [Invalid raw sample](https://github.com/gbaudrit/agentstration/blob/db4546b0/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.Samples.cs#L55) · [Permissive RSS profile](https://github.com/gbaudrit/agentstration/blob/db4546b0/tests/Agentstration.Api.Resources.Tests/TransformationSchemaTests.cs#L102)

## Example of partial coverage in the RSS pilot

| Original data row | Guarantee exercised by the replacement | Remaining integration evidence |
| --- | --- | --- |
| `RssRunsIntoDataSpaceWithoutTransformationCalls`, record count above the provider limit | `RecordLimitRefusesTheBatchBeforePreparingPublication` exercises the real ASC rejection, checks the limit diagnostic and verifies that publication preparation is never requested. | The retained logical-limit RSS rejection covers propagation through the acquisition path and the absence of publication. |

The POC removed the end-to-end PostgreSQL assertion for the HTTP response specific to the **record-count error code**. The replacement verifies that code at the ASC boundary. If the HTTP mapping for that particular code is a public guarantee, retain a transport assertion for it before removing the original row. Record this decision with the commands and results in the pull request. [POC behavior matrix](datasource-testing-poc.md#matrice-comportementale) · [Pull request validation](https://github.com/gbaudrit/agentstration/blob/main/.github/pull_request_template.md#validation)

## Backend tracking

The planning target is approximately **70% unit and component tests combined, 10% architecture checks and 20% integration tests**. Count each discovered backend variant once across the full backend inventory, with an explicit, consistent SDK scope. Track frontend, browser end-to-end and performance results separately. Use the trend across batches to investigate test design and execution cost. A change qualifies for merge when it demonstrates the behavior and its required boundaries.

## First migration batch — DataSources

The batch reviewed both full-transfer candidates against `main` at `db4546b0`. One hosted case moved to Fast. The second needed a split. The new `Agentstration.DataSources.Tests` project runs production code in process and belongs to the Fast solution. All three new cases run without a mock. Their inputs are local data and their assertions concern the actual validators, mapping and conformance decision.

| Original integration case | Fast replacement or extracted guarantee | Integration evidence and decision |
| --- | --- | --- |
| `TransformationSchemaTests.PermissiveRssProfileTransformsLargeImagesAndItemsWithoutGuidsOrTitles` | `RssTransformationProfileTests.PermissiveRssProfileTransformsLargeImagesAndItemsWithoutGuidsOrTitles` loads all three shipped manifests with the production YAML reader. The real XSD accepts the 256-pixel image. The real transformation returns two items, preserves their description or title and omits the missing fields and GUIDs. The output passes the function's JSON schema validation. | Removed the original after running both versions. `BootstrapDeclaresWithoutExposureThenExplicitApiExposureIsPinnedAndRetrySafe` retains registration, exact function resolution and invocation. `RealInputAndOutputContractsRejectBadContentAndCurrentSchemaRevocation` retains validation through the registered service. Both rows of `ExposedFunctionUsesHostSettingsAndPreservesTheLimitCause` retain host-configured limits. All five hosted cases, including the original, passed before removal. |
| `DataSourceDatasetTests.InvalidRawSampleIsInspectableButCannotBecomeAConformantPreview` | `SourceSampleResponseTests.InvalidTransportRetainsInspectableValueAndRefusesReplay` checks the invalid state, diagnostic, retained JSON after disposing the input document, and the conformance error. `ConformantTransportMakesTheCapturedValueAvailableForReplay` exercises the accepting branch. The worker calls the extracted response processing. Replay and preparation use the same conformance check. | Kept the original. It reads through the workspace-scoped sample store, checks rejection through the public replay method and asserts a single call to the operation. Creating the whole service in a unit fixture also pulls in operation resolution, authority and unrelated acquisition services. The original, `RawSampleCallsOnlyTheOperationAndReplaysTheSameInputWithoutProductionHistory`, and `SampleIdentityCannotCrossWorkspaceOrPrincipalAndDeletePreventsQueuedExecution` all passed together. |

### Measurements for the two candidates

| Scope | Before | After |
| --- | ---: | ---: |
| Hosted integration cases for the two candidates | 2 | 1 |
| In-process component cases for these guarantees | 0 | 3 |
| Observed application host starts for these cases | 2 | 1 |
| Complete batch, median wall time including the retained integration | 15.525 s | 9.184 s |
| RSS case, median wall time including process startup | 7.319 s | 0.466 s |
| Invalid sample, first local check of the rule | 8.237 s (hosted) | 0.326 s (component) |

The RSS measurement saves **6.853 s** per isolated run of that case. The sample component gives an earlier verdict while the hosted sample case still runs in Integration. These timings describe targeted local iteration. Each original case started `Agentstration.Web` in the instrumented baseline. After migration the probe observed one start in the retained sample case and zero builds or starts across all three component cases. The new cases also passed together with four MSTest workers configured for method-level parallelism.

Measurements used Linux x64 and .NET SDK 10.0.300, prebuilt Release assemblies, one method per process, one warm-up and three subsequent wall times. The RSS observations were 7.425, 7.319 and 7.146 s before, and 0.495, 0.466 and 0.453 s after. The sample observations were 8.306, 8.206 and 8.237 s before, and 0.305, 0.326 and 0.453 s after. The original methods ran on the audited `main` checkout. The replacements ran on the migration branch on the same machine. The original hosted fixtures had local networking available. The component cases passed under the default network restrictions. Build and restore times are excluded.

The complete batch used two consecutive processes on each revision. The baseline ran the two original integration cases. The migration ran the retained integration case followed by all three fast cases. With the full lanes idle, the three measured totals were 15.731, 15.525 and 15.383 s before, and 9.661, 9.184 and 9.036 s after. The median decreased by 6.341 s (40.8%) for this batch.

To reproduce a measurement, run the prebuilt test DLL directly and time the command. Repeat with the method under review in its original or replacement assembly. The following command validates the three fast cases together.

```sh
dotnet tests/Agentstration.DataSources.Tests/bin/Release/net10.0/Agentstration.DataSources.Tests.dll --minimum-expected-tests 3 --progress off
```

Two negative controls failed as expected. Narrowing the image width in the test output's XSD to `xs:unsignedByte` rejected 256. Ignoring transport validity when selecting the sample state returned `Ready` and failed the invalid sample case. Both changes were reverted, the production code rebuilt, and all three fast cases passed again.

The final Release build produced zero warnings and errors. The full Fast lane passed 3,534 cases. Integration passed 1,842 of 1,893 cases with zero failures. The 51 skipped cases require PostgreSQL or an opt-in live provider. All retained integration cases used as evidence for this batch ran successfully on their local profiles.

## Second migration batch — HTTP diagnostics

The original HTTP diagnostics project contained 57 cases. The 35 outgoing candidates each built an ASP.NET Core host to create a named HTTP client. None started it. Of those candidates, **31 cases across 11 methods moved to Fast**. Four cases across three methods retained the production registration or configuration that their assertions require. Each row below counts the original MSTest invocations, including parameterized variants.

| Original method | Cases | Destination | Guarantee |
| --- | ---: | --- | --- |
| `OutgoingHealthSupportsStandardTextWithoutEnablingArbitraryTextCapture` | 5 | Component | Capture standard health text for supported paths and omit arbitrary response text. |
| `CategoryBooleanControlsBothBodies` | 2 | Component | The category switch controls outgoing request and response capture. |
| `CategoriesSelectOnlyTheirOwnRoutes` | 7 | Component | Route classification selects the expected category for logs and emitted spans. |
| `OutgoingCapturePreservesBytesAndUsesCorrelatedResponseSpan` | 1 | Component | Preserve request and response bodies, correlate the response span and redact secrets. |
| `MetadataCanBeDisabledWithoutDisablingBodies` | 1 | Component | Request and response payloads remain observable when metadata logging is disabled. |
| `HeadersReadNeverConsumesResponseEarlyAndPartialDisposalOmitsBody` | 1 | Component | Reading headers consumes no body bytes, and early disposal omits the partial payload. |
| `StreamingToEndCapturesOnlyAfterConsumptionAndHonorsCancellation` | 1 | Component | Cancellation consumes no bytes, and completing the read captures the body. |
| `UnsupportedInvalidAndEncodedBodiesAreOmitted` | 5 | Component | Preserve the response while omitting malformed, encoded or unsupported content and redacting sensitive JSON. |
| `OversizedJsonIsOmittedWithoutLeakingUnredactedPrefix` | 2 | Component | Preserve the response, record truncation and omit the prefix for both ASCII and multibyte data. |
| `FiltersAndProtectedRoutesDoNotLeakPayloads` | 5 | Component | Match host and path filters, suppress sensitive payloads and retain only permitted metadata. |
| `TransportFailuresAreRecordedWithoutExceptionMessagesAndRethrown` | 1 | Component | Rethrow the original transport failure and log its type without its sensitive message. |
| `MasterSwitchControlsBothBodies` | 2 | Integration | The enabled and disabled settings govern payload and metadata logging on a named client created by the production factory. |
| `DisabledDiagnosticsLeaveTransportAndExistingActivityAlone` | 1 | Integration | Disabling registration preserves the original response and caller activity, with no diagnostic logs or spans. |
| `ExcludedPathsComeFromConfigurationWithoutImplicitArrayEntries` | 1 | Integration | Bind an explicitly configured exclusion to the production handler and keep the health route eligible for capture. |

The component project instantiates the real `HttpDiagnosticsHandler` with typed options, a recording logger and a stub `HttpMessageHandler`. The two stream scenarios use a counting stream, and trace assertions observe real .NET activities for the current case. The four retained outgoing cases exercise `AddAgentstrationHttpDiagnostics` through the named `IHttpClientFactory` client. The other **22 original integration cases** cover 10 incoming HTTP scenarios on TestServer, 11 invalid configuration cases and the AppHost settings file. The incoming scenarios include four hosts’ health defaults, middleware redaction and flushing before an endpoint finishes.

One additional integration case checks successful binding of explicit configuration values. It supplies settings to `Host.CreateEmptyApplicationBuilder`, calls `AddAgentstrationHttpDiagnostics` and resolves the bound `HttpDiagnosticsOptions` from the service provider. This checks how deployed configuration reaches the typed options used by the component cases. The check builds the DI provider only. Across both projects the inventory contains **58 cases**, with 31 in Fast and 27 in Integration (26 original plus one binding check).

Both projects are registered in the root build. `Agentstration.Http.Diagnostics.Tests` runs in Fast. `Agentstration.Http.Diagnostics.Integration.Tests` runs in Integration and Coverage B with the host settings fixtures. The 31 transfers remove the WebApplication builder and DI setup from the local handler checks. The incoming scenarios still need the same 10 host starts. This batch applies to a component with an existing transport boundary. Persisted state and worker recovery require separate evidence in their own families.

| Local measurement | Before (batch 1 head `0c5ec40f`) | After | Change |
| --- | ---: | ---: | ---: |
| Historical cases passing, matched by method name and data row from TRX | 57/57 | 57/57 | All matched |
| Additional configuration contract | 0 | 1 | +1 integration case |
| Host builds across the family | 45 | 14 | −31 |
| Host starts across the family | 10 | 10 | 0 |
| Median wall time for the 31 transferred cases | 0.524 s | 0.384 s | −0.140 s (27%) |
| Median wall time for the whole family, run sequentially | 0.770 s | 0.924 s | +0.154 s (20%) |

On Debian 13 x64 with .NET SDK 10.0.300, each timed selection used prebuilt Release DLLs, the default MSTest settings, one warm-up followed by four measured runs per assembly, and idle functional lanes. Each run started a fresh process. The warm-up recorded TRX and .NET hosting events. Subsequent wall times included process startup and excluded restore, build and instrumentation. The transferred cases recorded 31 builds and zero starts before, and zero of either after. The full family now starts two test processes and includes the extra binding check. The timings establish the cost for these local selections only.

For the local loop, run the Fast DLL directly. To replay the old selection, use the same command against the original project on `0c5ec40f` with an OR filter of `FullyQualifiedName~.<method>` for the eleven component methods in the table. To measure the complete family, omit the filter and run the original DLL once before, then the two DLLs in sequence after.

```sh
dotnet tests/Agentstration.Http.Diagnostics.Tests/bin/Release/net10.0/Agentstration.Http.Diagnostics.Tests.dll --minimum-expected-tests 31 --progress off
dotnet tests/Agentstration.Http.Diagnostics.Integration.Tests/bin/Release/net10.0/Agentstration.Http.Diagnostics.Integration.Tests.dll --minimum-expected-tests 27 --progress off
```

All 31 component cases also passed with four MSTest workers at method level. Misclassifying BFF routes as Other failed the BFF data row. Emitting metadata when disabled failed the metadata switch case. Both temporary changes were reverted before the final Release build. The only production project change grants the component test assembly access to the existing internal handler. The HTTP transport uses a native handler stub and adds no NuGet dependency.

## Third migration batch — ASC byte ranges

In the `fd280304` baseline, all five rows of `ByteRangesClipAtEofAndAllowEmptySelections` wrote the same six-byte object, read a range, then requested offset 7 and expected `invalid_range`. Each row started its own LocalStorage host. The Fast component test `BlobRangeReturnsTheSelectedBytes` now writes `abcdef` and calls the real ASC server's `asc_read_blob` tool in process, with the LocalStorage sample's `MemoryObjectProvider`, a fixed clock and an explicit store grant. It decodes the returned Base64 payload and checks its exact bytes alongside `Offset`, `SelectedOffset`, `SelectedLength`, `ByteLength` and `Final`.

| Original offset | Requested length | Expected bytes | Selected length | Rule |
| ---: | --- | --- | ---: | --- |
| 0 | omitted | `abcdef` | 6 | Read the entire object. |
| 2 | omitted | `cdef` | 4 | Read from the offset to the end. |
| 2 | 100 | `cdef` | 4 | Clip an oversized selection at the end of the object. |
| 6 | omitted | empty | 0 | An offset exactly at the end is valid. |
| 3 | 0 | empty | 0 | An explicit zero length selects no bytes at an interior offset. |

A sixth Fast case, `BlobRangeStartingBeyondEndOfObjectIsRejected`, exercises offset 7 once and verifies an error reply with code `invalid_range` and no data. One HTTP/MCP case, `McpBlobReadsPreserveByteRangesAndMapInvalidRange`, writes and reads through the typed `AscClient` on a real TestServer. From offset 2 it requests two bytes (`cd`), omits the length (`cdef`), then requests zero bytes (empty). These different wire values make a lost or defaulted length observable. Offset 7 must reach the client as an `AscException` with code `invalid_range`.

The other **45 historical cases** retain their existing behavioral assertions. Of these, **41** retain their genuine integration boundaries and **four** already ran without a host. In Fast, three Component cases cover the AEP/ASC identity contract, 20 canonical operation schema files and the protected structured binding round-trip. One Architecture case checks the SDK assembly dependencies. The whole family now contains **10 Fast and 42 Integration cases**. Both projects belong to the product build and the standalone `asc/Asc.slnx` SDK solution. The integrated project also belongs to Coverage B.

| Measurement | Before, `fd280304` | After | Change |
| --- | ---: | ---: | ---: |
| Hosts built / started for the range cases, including MCP | 5 / 5 | 1 / 1 | Four fewer builds and starts |
| Hosts built / started for the complete ASC family | 46 / 46 | 42 / 42 | Four fewer builds and starts |
| Fast / Integration cases in the ASC family | 0 / 50 | 10 / 42 | Four existing cases also changed lanes |
| Local range loop, original five rows versus six Fast cases | 0.858 s | 0.473 s | −0.385 s (45%) |
| All range guarantees including the MCP witness, sequential | 0.858 s | 1.197 s | +0.339 s (40%) |
| Whole ASC family, sequential | 8.995 s | 9.052 s | +0.057 s (0.6%) |

The replay used Debian 13 x64 and .NET SDK 10.0.300, prebuilt Release assemblies, default MSTest settings and idle functional lanes. One instrumented warm-up per assembly recorded TRX and .NET hosting events. Four subsequent wall times per selection included process startup and excluded restore, compilation and instrumentation. The original range runs took 0.977, 0.846, 0.840 and 0.869 s. The six Fast cases took 0.454, 0.470, 0.490 and 0.475 s and recorded zero host builds or starts. The retained MCP case took a median of 0.788 s on its own. Running the Fast module and the witness as consecutive processes took 1.186, 1.156, 1.217 and 1.207 s. Whole-family ranges overlapped substantially (8.733–9.189 s before and 8.958–9.131 s after). The observed benefit is a shorter local component loop. CI schedules these modules in separate lanes, so the sequential measurements cover a different workload.

Run the prebuilt DLLs from the repository root to reproduce the new selections. At `fd280304`, use the first path with the filter `FullyQualifiedName~.ByteRangesClipAtEofAndAllowEmptySelections` and an expected count of five. Drop the filters to replay the whole family.

```sh
dotnet asc/tests/Agentstration.Asc.Tests/bin/Release/net10.0/Agentstration.Asc.Tests.dll --filter 'FullyQualifiedName~AscByteRangeTests' --minimum-expected-tests 6 --progress off
dotnet asc/tests/Agentstration.Asc.Integration.Tests/bin/Release/net10.0/Agentstration.Asc.Integration.Tests.dll --filter 'FullyQualifiedName~.McpBlobReadsPreserveByteRangesAndMapInvalidRange' --minimum-expected-tests 1 --progress off
```

Before retiring the old data rows, the five original cases, six component cases and the new MCP case all passed. The six component cases also passed with four MSTest workers at method level. Two temporary regressions checked the separation of responsibilities. Rejecting an offset exactly at EOF caused only the `(6, omitted)` component row to fail. Dropping a positive range length in the client kept all six component cases green and failed the MCP case on the bounded read. Both changes were reverted before the final Release build.

Focused Cobertura runs compared distinct covered source lines, taking the union of the component and MCP results. The old and replacement selections reached the same 219 of 278 instrumentable lines in `AscTransfers.cs`, including 134 of 156 in `ExecuteAsync`, and all nine lines of `MemoryObjectProvider.OpenReadAsync`. In `AscClient.cs` the selections reached 118 of 157 lines before and 117 after. An instrumented replay of the retained `CompleteBlobRoundTripPreservesBytesAndExactReceipt` reached the remaining line, the SHA-256 check on a whole blob. These counts apply to the selected source files and cases. The byte assertions, error mapping and mutation results above establish which regressions each level detects.

## Fourth migration batch — DataSources JSON projection

The five rows of `DatasetWrapsSelectedJsonValuesBeforeObjectRecordStorage` each created a DataSource, ran an acquisition and read back an object record. The selected path and the optional filter varied. The instrumented baseline observed one build and one start of `Agentstration.Web` per row. The AWP test worker participates in each workflow. The host count includes only the five starts observed by the probe.

| Selected path | Filter active items | Expected value of the `selected` property in the single object record |
| --- | --- | --- |
| `/results/items` | No | The two objects in order, with IDs `a` and `b` and active flags `true` and `false`. |
| `/name` | No | The JSON string `"alerts"`. |
| `/results` | No | The object containing numeric `total: 2` and the complete two-item array. |
| `/results/total` | No | The JSON number `2`. |
| `/results/items` | Yes | An array containing only the active object with ID `a`. |

Each Fast row resolves version `1.0.0` of the production native functions through a real `NativeFunctionRegistry`. It runs `JsonSelectFunction`, conditionally applies `CollectionFilterFunction`, then projects the root into the `selected` property using the workflow's `JsonProjectContentFunction` with a real `NativeFunctionExecutionContext`. The real record normalizer and storage encoder produce the payload compared with the literal expected JSON. The wrapper also accepts four dependencies for artifact content, durable storage, identity and scope. They are unused on this value-only path and are passed as `null!`, following the existing `JsonProjectTests` pattern. All observable behavior in this path resides in real components. It requires no Moq setup or side-effect verification.

The integration witness `DatasetPersistsProjectedJsonShapesThroughThePublishedWorkflow` uses the real function registrations and scoped, versioned references in the DataSource definition. It verifies HTTP 201 for creation and 202 for acquisition, waits for the AWP execution to succeed, and checks the declared object output schema and orchestration version `2.0.0`. It then reads the content from the backing store using `DataSourceDatasetAcquisitionService.ReadAsync` and checks the entire record. The stored array, object, string and number use four different property names in this witness. The Fast rows preserve the original `selected` property and its exact values for each shape. The witness verifies the provider used by the fixture and the public workflow dispatch.

Run these focused selections against a Release build. For the historical five rows, use the integration command on the baseline revision with the method filter `FullyQualifiedName=Agentstration.Management.Tests.DataSourceDatasetTests.DatasetWrapsSelectedJsonValuesBeforeObjectRecordStorage` and minimum expected count 5.

```sh
dotnet test --project tests/Agentstration.DataSources.Tests --configuration Release --no-build --filter 'FullyQualifiedName=Agentstration.DataSources.Tests.DatasetJsonProjectionTests.SelectedValuesBecomeOneObjectRecord' --minimum-expected-tests 5
dotnet test --project tests/Agentstration.Api.DataSources.Tests --configuration Release --no-build --filter 'FullyQualifiedName=Agentstration.Management.Tests.DataSourceDatasetTests.DatasetPersistsProjectedJsonShapesThroughThePublishedWorkflow' --minimum-expected-tests 1
```

| Local measurement for this batch | Before (`233561a6`) | After | Change |
| --- | ---: | ---: | ---: |
| Component / integration cases | 0 / 5 | 5 / 1 | Five component variants and one shared integration witness |
| Web hosts built / started | 5 / 5 | 1 / 1 | Four fewer builds and starts |
| Median time to check all projection variants | 24.734 s | 0.315 s | −98.7% |
| Median time including storage readback and HTTP | 24.734 s | 10.613 s | −14.121 s (57.1%) |

The benchmark used Debian 13 x64, .NET SDK 10.0.300 and prebuilt Release assemblies. Each selection ran once with a host probe and TRX recording, then four times without instrumentation, with default MSTest settings and idle functional lanes. Timed runs invoked `dotnet <test DLL> --filter 'FullyQualifiedName~.<method>' --minimum-expected-tests <count> --progress off` in a fresh process. For the complete replacement, each observation includes two consecutive processes (component then integration). Compilation and restore are excluded.

The four baseline times were 24.642, 24.762, 24.705 and 25.523 s. The component-only times were 0.319, 0.311, 0.301 and 0.333 s, with zero observed host builds or starts. Including the integration witness gave 10.697, 10.600, 10.414 and 10.625 s. All five original rows, the five replacements and the shared storage witness passed before the old rows were retired. The component cases also passed with four MSTest workers configured for method-level parallelism. CI runs other modules concurrently, so these timings describe the local projection workload.

Two temporary regressions checked the split. Refusing ordinary string and numeric roots in `JsonProjectContentFunction.ProjectAsync` failed the `/name` and `/results/total` component rows while the other three rows passed. Truncating the last byte returned by `DataSourceDatasetAcquisitionService.ReadAsync` left all five component cases green and caused the integration witness to fail when parsing the stored record. The original source bytes were restored and all six cases passed again.

The focused Cobertura comparison counted distinct source lines in `JsonSelectFunction.cs`, `CollectionFilterFunction.cs`, `JsonProjectFunction.cs`, `JsonProjectContentFunction.cs`, `NativeFunctions.cs`, `JsonRecordProjection.cs` and `StorageRecordSets.cs`. The original selection covered 108 of 206 instrumentable lines. The component selection covered 77. The combined selection covered all 108 original lines plus three lines that handle array indices in JSON Pointer. The five component cases reached the same nine lines of the wrapper's `ProjectAsync` value path as the original cases. In `StorageRecordSets.cs` the components reached the encoder, and the retained integration witness reached all 29 lines exercised by the original selection. These counts apply to the seven files only. The per-row assertions and the two mutation results distinguish the guarantees at each level.

## Fifth migration batch — DataSources publication failures

The three original data rows of `PublicationReportsSafeCauseAndRetriesOnlyWithinItsConfiguredBudget` started a worker and an application host each. Against parent `b428c3e0`, all three passed. Each checked HTTP acceptance, the final failed acquisition, the code and diagnostic returned by the API, the persisted attempt count, the number of storage preparations and the absence of a publication.

| Original storage outcome | Fast rule in `PublicationStorageFailureTests` | Integration evidence |
| --- | --- | --- |
| Public layout error, 422, one attempt | `PublicLayoutRejectionStopsImmediatelyWithItsProviderDiagnostic` checks the exact code, public message and immediate stop on attempt one with a budget of three. | The private 422 row checks the single real attempt and persisted failure. The public 503 row checks that a public provider message survives execution and readback. The layout row was removed after its baseline passed. |
| Public busy error, 503, three attempts | `TemporaryPublicFailureCanRetryUntilTheConfiguredBudgetIsExhausted` checks the decision before and at the budget. A second row covers 504. | The original 503 row still counts three preparations at the gateway and reads the final attempt, code and diagnostic through the API. |
| Private error, 422, one attempt | `PrivateFailureExposesOnlyItsSafeTerminalDiagnostic` checks the generic message for an unknown provider code and the catalog message for a known timeout. | The original private row still checks masking in both the error and progress, one preparation and no publication. |

The retry loop previously decided retry eligibility and disclosure inside its exception handlers. Its internal `PublicationStorageFailure` decision now contains these rules. The production loop still owns progress writes, delay and retries. The five unit cases require no mock. The two retained hosted cases run the worker and inject a failing storage gateway at the existing boundary. Retry after a lost acknowledgement and recovery use their existing integration fixtures.

| Local selection | Baseline | After |
| --- | ---: | ---: |
| Fast / hosted cases | 0 / 3 | 5 / 2 |
| Host builds / starts | 3 / 3 | 2 / 2 |
| Median time including integration | 18.912 s | 15.637 s |
| Median time for the five unit cases alone | — | 0.349 s |

Making a public 422 retryable failed only the new layout unit case. Both surviving hosted rows passed under that mutation. After restoration all five unit cases and both integration rows passed. The three existing recovery rows (prepare, seal and register) passed too.

For batches five through seven the baseline is commit `b428c3e0`. Measurements used prebuilt Release assemblies on Debian 13 x64 with .NET SDK 10.0.300. Each selection ran once with a host-event startup probe and TRX to count cases, builds and starts, then four times without instrumentation. Medians include process startup. Fast and hosted assemblies ran in consecutive processes with default MSTest parallelism. A combined median uses the per-repetition sum. It need not equal the sum of the two medians. These timings describe the selected local validation loop. Full suites also include unrelated modules and skipped provider profiles.

To reproduce the selections from the repository root, prefix the filters below with the relevant test DLL path, or run these two commands consecutively. In the baseline only the second command applies, with a minimum of three.

```bash
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll --filter 'FullyQualifiedName~PublicationStorageFailureTests' --minimum-expected-tests 5 --progress off
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll --filter 'FullyQualifiedName~PublicationReportsSafeCauseAndRetriesOnlyWithinItsConfiguredBudget' --minimum-expected-tests 2 --progress off
```

## Sixth migration batch — Flow draft, run and publication

The original `DraftApiValidatesInputRunsImmutableSnapshotPublishesAndRoundTripsYaml` built and started one application host. Its requests exercise several different HTTP contracts on a single draft. The retained case still needs that host. Five new Fast cases allow an author to validate the following behaviors independently.

| Guarantee | Fast coverage in `Agentstration.Flows.Tests` | Retained hosted coverage |
| --- | --- | --- |
| Core node kinds and routing template YAML | `CoreWorkflowNodeKindsRemainDistinct` and `AgentRoutingTemplateExportsItsEntryStepAndRouterAsYaml` exercise the model, real template and serializer. | GET requests YAML and PUT sends the response body back. Replacing with that source must preserve the graph hash. A stale ETag must return 412. |
| Invalid input and dispatch | `MissingPromptRejectsTheDraftRunBeforePersistenceAndDispatch` checks the failure code and path and forbids a write or enqueue. | Creating the run over HTTP still returns 422 with the public contract boundary. |
| Accepted run uses the draft snapshot | `AcceptedDraftRunCarriesItsRevisionGraphAndCaptureOptions` checks revision, graph/hash, input, independent capture flags and the queued run identity. | POST returns 202. After publishing and recreating the draft, a GET of the old run must return its original snapshot and revision. |
| Immutable agent generations and published hash | `PublishingRoutingFlowStoresThePinnedGraphAndItsHash` checks distinct agent generations, the fallback and the hash of the graph passed to storage. The original draft graph retains its hash. | The actual resolver must supply positive generations in the workspace scope. The API still lists the draft, publishes it, reads back the current graph and can recreate a new revision. |

The enum unit case and the template/serializer component use no mocks. Each of the three service component cases uses three independent Moq doubles. Run creation uses the repository, queue and cancellation registry. Publication uses the repository, agent reference resolver and schema binding resolver. Real services perform input validation, template rendering, reference pinning and hashing. The hosted list check now inspects the JSON response directly for the forbidden `draftRevision` property.

| Local selection | Baseline | After |
| --- | ---: | ---: |
| Fast / hosted cases | 0 / 1 | 5 / 1 |
| Host builds / starts | 1 / 1 | 1 / 1 |
| Median time including integration | 8.037 s | 8.842 s |
| Median time for the five Fast cases alone | — | 0.551 s |

The full selection took about 0.8 s longer locally. The fast loop is available for changes to draft validation or publication. The hosted case still checks the YAML body, the draft state in the 202 response, and the distinction between the mutable draft hash and the published hash on the wire. Rehashing the original graph instead of the pinned graph made the publication component test fail. It passed again after restoration. All five Fast cases passed with four MSTest workers.

```bash
dotnet tests/Agentstration.Flows.Tests/bin/Release/net10.0/Agentstration.Flows.Tests.dll --minimum-expected-tests 5 --progress off
dotnet tests/Agentstration.Api.Flows.Tests/bin/Release/net10.0/Agentstration.Api.Flows.Tests.dll --filter 'FullyQualifiedName~DraftApiValidatesInputRunsImmutableSnapshotPublishesAndRoundTripsYaml' --minimum-expected-tests 1 --progress off
```

## Seventh migration batch — Extension registration and exposed function limits

The registration case identified in the plan belongs to `Agentstration.Management.Api.Tests`. The two exposed-function limit rows belong to `Agentstration.Api.Resources.Tests`. They exercise different production modules and have separate measurements.

### Extension registration

The original `ExtensionRegistrationRequiresCredentialAndAuthenticationModeTogether` issued two tenant-scoped POSTs and asserted HTTP 422 for both. It did not examine the error detail or create a secret. The comparison includes its sibling `ExtensionRegistrationRejectsUnsafeAndDuplicateEndpoints`, since both now contribute to one HTTP contract test.

| Behavior | Fast coverage in `ExtensionRegistrationCredentialTests` | Hosted coverage |
| --- | --- | --- |
| Credential supplied with authentication mode None or absent with StaticBearer | `CredentialErrorsRejectRegistrationWithoutWriting` checks the precise error for each pairing and forbids writing a registration. A third row distinguishes a correctly paired reference to a missing secret. | `ExtensionRegistrationCreateMapsInvalidDefinitionsToUnprocessableEntity` sends both original invalid pairs in the same tenant. It checks status, Problem Details media type, title and the two distinct details. |
| Valid pairs and scoped reference resolution | `ValidCredentialPairIsRegisteredInTheSelectedTenant` accepts None with no credential and StaticBearer with a visible tenant secret. It calls the real registration service, scope operations, authorization services and reference resolver. | The two rows of `PrivateInstanceTransportCredentialWorksFromBusinessScopesWithoutBeingShared` exercise resolution of a real instance secret from business scopes and reject an unavailable credential. |
| Endpoint trust and duplicate definitions | These guarantees stay in the API fixture. | The same test POSTs a URI with user information, a remote insecure URI, one accepted endpoint (201) and its duplicate (422). |

The five new component cases use Moq for the resource store, storage scope resolver and identity store. Each case has its own doubles. The store supplies the secret lookup and records or rejects writes. The real tenant context and permission/scope services decide where the registration belongs. The previously independent API cases exercised the same tenant-scoped route. Their requests now share a single host, and failure messages identify the request.

A mutation allowed a credential without StaticBearer on enabled registrations. The historical status-only test still passed when the subsequent secret lookup returned a different validation error. Exactly one component row failed on the wrong cause. The other four passed. After restoring the rule, all five passed. The consolidated hosted case and the historical pairing case passed together before the latter was retired.

### Resources function input limits

Both rows of `ExposedFunctionUsesHostSettingsAndPreservesTheLimitCause` remain in Integration. One sets `Agentstration:XmlContent:MaximumDocumentBytes` and verifies the propagated XML limit under `$.value`. The other sets `Agentstration:FunctionContent:MaximumValueBytes` and verifies the serialized JSON limit at the root. Both resolve the registered, versioned function and check the limit unit, actual byte count, configured maximum and safe public diagnostic.

The existing Fast case `XmlDocumentLimitCountsUtf8BytesAndTheXsdProviderKeepsItsNumericCause` exercises the XML input boundary. The new unit case `FunctionInputBudgetCountsTheEscapedJsonObjectAtTheExactBoundary` exercises the production input guard on a JSON value containing a non-ASCII character and a newline. It accepts exactly the encoded size and rejects a budget one byte smaller. It needs no mock. Changing the guard from `>` to `>=` failed the new unit case while both integrations still passed. All targeted tests passed again with the original guard.

### Measurements and Moq review

| Local selection | Fast / hosted before → after | Host builds / starts before → after | Median before | Median after, including integration | Fast only |
| --- | --- | --- | ---: | ---: | ---: |
| Extension registration, both original API cases | 0 / 2 → 5 / 1 | 2 / 2 → 1 / 1 | 10.603 s | 7.356 s | 0.416 s |
| Resources, the two hosted function limit rows | 0 / 2 → 1 / 2 | 2 / 2 → 2 / 2 | 11.730 s | 11.387 s | 0.383 s |

The registration comparison includes the existing unsafe/duplicate endpoint case on both sides. The isolated credential-pair test had taken a median of 6.877 s by itself. The Resources timing includes only the added JSON case and the two hosted rows. The pre-existing Fast XML test stays outside both timed selections. Both Resources integrations still start a host. The 0.343 s variation in the combined Resources median is within the spread of the measured runs.

Across batches five through seven, 16 new Fast cases cover seven unit behaviors and nine component cases. Eight use Moq and eight use no mock. The eight Moq cases each instantiate three doubles, giving a mean of 1.5 over all 16 cases and a maximum of three. No new stateful fake was needed. The run cancellation registry and the identity store satisfy existing service constructors. The checks for rejected requests verify the absence of persistence or dispatch at the existing interfaces. The two new test projects consume the repository's existing Moq 4.21.0 (BSD-3-Clause), which resolves Castle.Core 5.2.1 (Apache-2.0) on net10.0. NuGet reported no known vulnerabilities in either restored project, including transitives. Production packages and global CI definitions are unchanged.

Run the old Management API methods together for the registration baseline. The commands below run the replacements and retained integration cases.

```bash
dotnet tests/Agentstration.Extensions.Tests/bin/Release/net10.0/Agentstration.Extensions.Tests.dll --minimum-expected-tests 5 --progress off
dotnet tests/Agentstration.Management.Api.Tests/bin/Release/net10.0/Agentstration.Management.Api.Tests.dll --filter 'FullyQualifiedName~ExtensionRegistrationCreateMapsInvalidDefinitionsToUnprocessableEntity' --minimum-expected-tests 1 --progress off
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll --filter 'FullyQualifiedName~FunctionInputBudgetCountsTheEscapedJsonObjectAtTheExactBoundary' --minimum-expected-tests 1 --progress off
dotnet tests/Agentstration.Api.Resources.Tests/bin/Release/net10.0/Agentstration.Api.Resources.Tests.dll --filter 'FullyQualifiedName~ExposedFunctionUsesHostSettingsAndPreservesTheLimitCause' --minimum-expected-tests 2 --progress off
```

### Choosing the next family

These four selections went from eight host starts to six. Repeated attempts behind the same gateway and several invalid requests on the same tenant-scoped endpoint provided the two opportunities to retire a host. The single Flow journey and the two independently configured Resources journeys retained their starts. For the next family, group the audit rows by the actual HTTP, provider or persistence guarantee. Prioritize a group when the same boundary is already observed and only deterministic input or output varies. Keep the complete local time alongside the Fast time, especially when an additional executable is needed to run the replacement.

### Complete local functional suites

| Same required solution and parallelism | Before batches 5–7 | After batches 5–7 |
| --- | ---: | ---: |
| Fast, 4 modules | 3,580 passed in 54.300 s | 3,596 passed in 46.801 s |
| Integration, 2 modules | 1,800 passed + 51 skipped in 12 min 46.100 s | 1,798 passed + 51 skipped in 12 min 56.556 s |
| Sum of the two lane durations | 13 min 40.400 s | 13 min 43.357 s |

Both runs had zero failures. The 51 skipped case labels matched exactly and require PostgreSQL or an opt-in provider. The full-suite durations are single observations. They do not establish an overall CI speedup. The repeated local measurements above show which behavior changes an agent can validate quickly. This batch compares behavioral assertions and four targeted mutations. A comparable global line-coverage measurement was not collected.

## Eighth migration batch — DataSources schema evidence after artifact expansion

The seven original rows of `SharedResponseSchemaAndSelectedArrayKeepDistinctEvidenceThroughNativeExplosion` passed on `e6d8bd8d`. Each built and started an application host and ran an AWP worker. They shared a DataSource that selected two records from an envelope under a published schema. Two settings varied. The first determined whether the acquisition validated the final array against a published sub-schema. The second determined which item schema Knowledge used to expand the acquired records into artifacts.

### Behavior matrix

| Adopt final array schema | Knowledge item mode | Decision and observable evidence |
| --- | --- | --- |
| No | None | Retain. After consuming input carrying published record evidence, the active snapshot must have two artifacts with no published schema identity on either collection or record. The no-schema component case also checks both decoded records. |
| No | Inline | Remove this crossing. The inline component case validates both records and proves that neither inherits a published identity. The retained adopted/inline row exercises the same projection, rejects a subsequent incompatible schema and reads the previous active snapshot. The non-adopted acquisition receipt is still read by four retained cases. |
| Yes | Inline | Retain. Re-read the acquisition's array receipt and the selected record contract, including path and parent hash. Verify the inline output and active-snapshot preservation after failure. |
| No | Shared | Retain. Freeze the shared item reference on the input composition, publish an incompatible version and remove the catalog entry before execution. The stored snapshot retains the pinned UID, version, path and parent hash. The shared component case distinguishes the source schema from the projection's chosen schema. |
| Yes | Shared | Remove this crossing. The adopted/inline row keeps the adopted acquisition receipt check. The non-adopted/shared row keeps execution with the frozen reference and actual snapshot readback. The shared component case verifies that each output record carries the selected identity and both hashes. |
| No | Post-aggregate shared | Retain. The projection-level transformation has its own composition receipt to freeze and execute after the catalog changes. |
| No | Published Flow | Retain. An actual published Flow must carry the item binding in its graph and execute it through the worker after the catalog changes. |

The two retired crossings have a common input to Knowledge. When a `JsonRecordProjection` already exists, DataSource publication validates the final output and preserves the record contract produced by `json.explode`. The native Knowledge adapter reads the records and calls `DataSourceDatasetContent.Artifacts`, which encodes them with that contract. The item binding for `artifact.explode` is selected independently. The two acquisition modes remain exercised with actual publication and receipt readback. [Historical cases](https://github.com/gbaudrit/agentstration/blob/e6d8bd8d/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.SchemaFunctions.cs#L21) · [Publication preparation](https://github.com/gbaudrit/agentstration/blob/e6d8bd8d/src/Agentstration.DataSources/DataSourceDatasetAcquisitionService.Publication.cs#L82) · [Consumed manifest](https://github.com/gbaudrit/agentstration/blob/e6d8bd8d/src/Agentstration.DataSources.Contracts/DataSourceDatasetContent.cs#L10)

### Component coverage

`ArtifactExplosionSchemaTests` runs the real JSON selector and artifact expansion functions with frozen schema snapshots, a real request/execution context, the production consumed-manifest encoder and record normalization. Its fixture gives the acquired record schema and the selected Knowledge schema different names, UIDs and versions but the same JSON definition. Checking only the data shape would miss a leaked identity. The three rows of `ManifestItemsCarryOnlyTheSelectedSchemaEvidence` verify both decoded records, their source artifact ID and digest, and the absence or exact identity of the selected record evidence. `IncompatibleInlineItemSchemaRejectsTheManifest` checks the public error code for an integer schema applied to object records. The failed projection's effect on the active snapshot remains covered in integration.

These four component cases belong to the existing Fast infrastructure test assembly alongside `JsonExplodeTests`. The inline-content path does not open staged or durable storage. The test passes null for unused artifact-reader dependencies, following the existing value-path tests. It adds no mocks, fakes, production dependencies or public API. The new fixture adds code in exchange for an independently runnable behavior check. Two hosted data rows were removed.

### Validation

| Local selection | Baseline | After |
| --- | ---: | ---: |
| Fast / hosted cases | 0 / 7 | 4 / 5 |
| Host builds / starts | 7 / 7 | 5 / 5 |
| Median time including integration | 39.862 s | 32.866 s |
| Median time for the four component cases alone | — | 0.475 s |

The comparison used prebuilt Release assemblies on Debian 13 x64 with .NET SDK 10.0.300. Each selection ran once with a host-event startup probe and TRX, then four times without instrumentation, using default MSTest settings. The after measurement ran the Fast and hosted executables in sequence and includes the startup of both processes. The four Fast cases also passed with four MSTest workers at method level. To reproduce the timed selections, run only the second command on the baseline with a minimum of seven, and run both commands on the migrated branch.

```bash
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll --filter 'FullyQualifiedName~ArtifactExplosionSchemaTests' --minimum-expected-tests 4 --progress off
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll --filter 'FullyQualifiedName~SharedResponseSchemaAndSelectedArrayKeepDistinctEvidenceThroughNativeExplosion' --minimum-expected-tests 5 --progress off
```

Using the selected schema hash for the parent hash in `ArtifactExplodeFunction.ItemContract` failed only the shared component case. Clearing the published record's schema evidence just before building the Knowledge snapshot passed all four component cases and failed the shared, post-aggregate and published-Flow rows on readback. The no-schema and inline integrations stayed green. Mutations used private copies and were restored before the final timings.

Focused Cobertura runs cover `ArtifactExplodeFunction.cs`, `JsonExplodeFunction.cs`, `JsonRecordProjection.cs`, `DataSourceDatasetContent.cs`, `DataSourceDatasetAcquisitionService.Artifacts.cs`, `KnowledgeProjectionService.cs` and `KnowledgeOutputPublisher.cs`. The original seven rows reached 767 of 1,240 instrumentable lines. The five retained rows still reached all 767. The union with the component cases reached 770. The table above measures this particular behavior group, and the mutations distinguish the defects each level can detect.

| Complete local lane | Baseline | After |
| --- | --- | --- |
| Fast, 4 modules | 3,596 passed in 46s 801ms | 3,600 passed in 46s 472ms |
| Integration, 2 modules | 1,798 passed, 51 skipped in 12m 56s 556ms | 1,796 passed, 51 skipped in 12m 27s 911ms |

The complete DataSources API module took 5 min 39.811 s on the baseline and 5 min 37.160 s on this run. Both complete suites had zero failures and the same skipped PostgreSQL and optional provider cases. Each full-module and full-lane duration is a single observation.

## Ninth migration batch — Refresh policy for two Knowledge inputs

The baseline is `57aca0fb` for batches 9–12. The local measurements use Debian 13 x64, .NET SDK 10.0.300 and prebuilt Release test modules. Each focused selection ran in a new process once with TRX and the host-event probe, followed by four uninstrumented runs. The tables report median wall time including test-process startup and excluding compilation. When a selection spans modules the times are measured end to end by running the modules sequentially. Full functional lane times are single observations.

The original integration set started one host and AWP worker for each combination of a refresh flag and a maximum age. The real projection resolves freshness separately for each input before it executes the input's optional transformation. Both inputs already took part in the same snapshot. The revised test uses one refresh policy per binding and verifies the source UID and acquisition ID of **each**. The second projection over the default binding still exercises reuse without an explicit age.

| Maximum age | Alpha, refresh enabled, transformed | Beta, refresh disabled |
| --- | --- | --- |
| Zero | A new acquisition of alpha | The original beta acquisition |
| One hour | The original alpha acquisition | The original beta acquisition |

The two retained rows of `NativeKnowledgeProjectsTwoInputsThroughAwpIntoAnIndependentRetainedStorage` still start the worker, read the active snapshot, verify the transformed bytes, verify the producer and publication receipt for both catalog entries, retry the same request and read back the independent retained storage after another publication. The two new rows in `FreshnessUsesSuccessfulCompletionAndIncludesTheExactBoundary` use a fixed clock for a successful acquisition one second inside the one-hour window. The existing suite checks the exact boundary, expiry, no age and zero age. The unit tests call the production freshness rule directly. [Hosted assertions](https://github.com/gbaudrit/agentstration/blob/85346a04d4bd06b7f7731761e8a8a6d588b4a495/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.cs) · [Unit cases](https://github.com/gbaudrit/agentstration/blob/85346a04d4bd06b7f7731761e8a8a6d588b4a495/tests/Agentstration.Infrastructure.Tests/KnowledgeFreshnessTests.cs)

| Selection | Before | After |
| --- | ---: | ---: |
| Fast / hosted cases | 11 / 4 | 13 / 2 |
| Host builds / starts | 4 / 4 | 2 / 2 |
| Fast freshness class | 0.339 s | 0.336 s |
| Combined median | 36.208 s | 26.430 s |

Two temporary mutations separated the two responsibilities. Changing the inclusive freshness boundary to exclusive failed the two unit cases at exactly 60 seconds. Applying the first binding's refresh flag to both inputs left all 13 unit cases green and failed the hosted zero-age row on beta's acquisition ID. The one-hour row passed. The private mutated sources and binaries were restored before the timing runs.

Reproduce with the MSTest `FullyQualifiedName~KnowledgeFreshnessTests` filter in `Agentstration.Infrastructure.Tests` and `FullyQualifiedName~NativeKnowledgeProjectsTwoInputsThroughAwpIntoAnIndependentRetainedStorage` in `Agentstration.Api.DataSources.Tests`.

## Tenth migration batch — Flow graphs, contracts and tool execution

All 34 cases previously ran in the Integration solution through `Agentstration.Application.Tests`. The real validators, contract resolvers, graph serializer and tool executor can all be called in process. Their class names, test methods, data rows, assertions and existing doubles remain the same. The fixture namespaces now belong to their destination modules. Before/after TRX inventories matched on every test name and set of arguments, including multiplicity. There were zero host builds or starts on either side.

| Class | Cases | Behavior and destination |
| --- | ---: | --- |
| `ArtifactProcessingGraphTests` | 11 | Processing-region topology, valid and invalid connections, cycles, serialization and byte budgets in Flows |
| `FlowDataContractTests` | 6 | Inherited output contracts and the expected shape passed to a child agent in Flows |
| `FlowGraphContractResolutionTests` | 3 | Resolve schemas and output contracts from the graph in Flows |
| `FlowOutputReferenceTests` | 3 | Accept legal output mappings and report a missing referenced step in Flows |
| `FlowToolStepTests` | 5 | Tool step serialization, validation and diagnostics in Flows |
| `FlowToolExecutorTests` | 6 | Managed tool invocation identities, scope, pinned routes, validation and result handling in Infrastructure |

The Fast selection contains 10 unit and 24 component cases. The real managed executor uses the existing per-test memory store and recording pipeline. This batch introduces no mock, fake, project reference or production change. The remaining Application tests exercise real SQLite and application persistence. [Flow graph cases](https://github.com/gbaudrit/agentstration/blob/dad4183ffb0dd6fbda781c9b52951617107f2970/tests/Agentstration.Flows.Tests/ArtifactProcessingGraphTests.cs) · [Managed executor cases](https://github.com/gbaudrit/agentstration/blob/dad4183ffb0dd6fbda781c9b52951617107f2970/tests/Agentstration.Infrastructure.Tests/FlowToolExecutorTests.cs)

| Focused test group, by class filter | Before, Integration | After, Fast |
| --- | ---: | ---: |
| Five graph and contract classes, 28 cases | 0.571 s | 0.470 s |
| Tool executor class, 6 cases | 0.411 s | 0.413 s |

Each row times one filtered test process. These were already host-free cases. The benefit is their availability in the Fast lane on every graph or contract change. The new project distribution requires two executables to run both groups on their own.

## Eleventh migration batch — Native transformation functions and XML mapping

Ten cases in the Resources API test module already exercised the production functions directly. The original and replacement TRX results matched by name and arguments. Neither selection built or started a host. The Fast module reads the deployed YAML mapping from its test output. The path fixture contains two item titles so that an ambiguous path remains distinct from a missing one.

| Original behavior | Fast replacement | Coverage retained in Integration |
| --- | --- | --- |
| JSON Pointer escaping, invalid paths, semantic deduplication, filtering and projection | `NativeFunctionsUseExactJsonPointersAndSemanticDeduplication` | Bootstrap creates dependent functions and the stored version resolves to the registered native implementation. |
| Native function input/output contracts and duplicate registry IDs | `EveryRegisteredPureFunctionHasExecutableSupportedContracts` | Real registration, immutable versions and resolution under DI remain exercised. |
| Generic XML mapping, optional values, dates, cancellation, limits and invalid declarations | `GenericMappingHasNoFeedSpecificRulesAndRejectsLimitsAndInvalidConversions` | API exposure/version pinning and schema revocation are checked across the real resource boundary. |
| Missing, ambiguous and unsupported XML paths | Seven rows of `MappingRejectsUnsupportedMissingAndAmbiguousPaths` assert the expected error codes. | The same four hosted witnesses also passed in the original module. |

The ten cases now run in `Agentstration.Infrastructure.Tests` alongside the existing native function fixtures. Nine are tagged Unit and one Component. They use no mocks or new fakes. The two original API classes now contain only the four hosted witnesses described above. Use the class filter `FullyQualifiedName~NativeFunctionBehaviorTests|FullyQualifiedName~XmlMappingTests` in the Fast module. The baseline uses the four method names in the table in `Agentstration.Api.Resources.Tests`. Median time was 0.526 s before and 0.443 s after. [Native functions](https://github.com/gbaudrit/agentstration/blob/53b62fa344e8a848bb3e55744f92e28a09a1cf17/tests/Agentstration.Infrastructure.Tests/NativeFunctionBehaviorTests.cs) · [XML mapping](https://github.com/gbaudrit/agentstration/blob/53b62fa344e8a848bb3e55744f92e28a09a1cf17/tests/Agentstration.Infrastructure.Tests/XmlMappingTests.cs)

## Twelfth migration batch — XML content adoption and guided replay

The two original rows adopted either `application/xml` or `application/rss+xml`. Both started an application host and AWP worker, published an XSD, JSON schema and XML mapping, replayed two items into records, and repeated schema adoption and provider discovery. The media type is significant when adopting an operation and when validating its response envelope. The sequence analysis and replay receive the frozen schema and the same content bytes in both cases.

| Original guarantee | Where a regression is detected now |
| --- | --- |
| Accept both media types for the published XSD at `/content` | One hosted case adopts XML and RSS in succession. It resolves the original operation and both pinned revisions after rediscovery, and checks the exact XML MIME, pointer, schema format and versioned reference. |
| Validate and map the two input items | Two offline component rows use the production operation-content validator, schema registry, XSD handler and native XML mapper. They check the two ordered item IDs, the XSD failure for a missing ID, and the exact code and path for a mismatched media type. |
| Freeze schema evidence, propagate item provenance and retain a previous revision after publishing a new version | The hosted RSS journey runs the complete sequence against the real catalog and checks the replay records, receipt and rediscovered version. The XML revision is also read from that catalog. |

The full guided sequence now runs once for RSS. The original XML integration passed the same schema to the sequence and the same mapping consumed the `content` field. The non-hosted component calls the mapper directly and checks the XML-specific validation results. No mock or fake is needed. [Component cases](https://github.com/gbaudrit/agentstration/blob/58530ee2066dec1cccbcfdd876b43e41890ddc6e/tests/Agentstration.Infrastructure.Tests/OperationContentValidationTests.cs) · [Retained integration](https://github.com/gbaudrit/agentstration/blob/58530ee2066dec1cccbcfdd876b43e41890ddc6e/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.GuidedContracts.cs)

| Selection | Before | After |
| --- | ---: | ---: |
| Fast / hosted cases | 0 / 2 | 2 / 1 |
| Host builds / starts | 2 / 2 | 1 / 1 |
| Median with integration | 14.052 s | 10.259 s |
| Median Fast only | — | 0.378 s |

Filter by `GuidedXmlSequenceDerivesExactItemEvidenceAndUsesTheExistingEngines` in the DataSources API module on both revisions. On the migrated revision also run `AdoptedXmlMediaTypeValidatesAndMapsOnlyTheMatchingEnvelope` in the Fast Infrastructure module.

A temporary mutation accepted XML and RSS media types interchangeably. Both new component rows failed when the expected mismatch diagnostic disappeared. All three pre-existing XSD-only rows still passed. The private mutated source and binaries were restored.

### Complete local functional suites after batches 9–12

| Functional lane | Before, `57aca0fb` | After |
| --- | ---: | ---: |
| Fast, 4 modules | 3,600 passed in 46s 472ms | 3,648 passed in 50s 333ms |
| Integration, 2 modules | 1,796 passed, 51 skipped in 12m 27s 911ms | 1,749 passed, 51 skipped in 12m 18s 590ms |

Of the 50 original Integration rows in these four batches, 44 already ran without a host. They now run in Fast with all their original cases and assertions. Six originally needed hosts. Three hosted rows remain and four new unit/component rows cover freshness and XML envelopes. In total, Fast gained 21 unit and 27 component cases. Across the two hosted selections, six observed starts became three. Discovery confirmed all 44 relocated rows are absent from their origin and present once at their destination. The 59 focused Fast cases (including 11 existing freshness cases) also passed using four MSTest workers at method level.

The complete DataSources API module took 5 min 37.160 s before and 5 min 23.643 s after. The Resources API module took 1 min 36.026 s before and 1 min 32.800 s after. Each of these module times is a single observation.

The complete lanes passed with the same 51 PostgreSQL or optional provider skips. Their durations include other families and depend on machine load. No comparable global line-coverage sample was collected for these batches. No new Moq setup, stateful fake, dependency, production API, CI configuration or pipeline threshold was needed.

To repeat full validation after a Release build:

```bash
dotnet test --solution Agentstration.Tests.Fast.slnx -c Release --no-build --minimum-expected-tests 777 --max-parallel-test-modules 4
dotnet test --solution Agentstration.Tests.Integration.slnx -c Release --no-build --minimum-expected-tests 954 --max-parallel-test-modules 2
```

## Thirteenth migration batch — Protected provider failures during structured acquisition

The three baseline rows in `StructuredAcquisitionUsesProviderDiagnosticsAcrossProtectedBinding` each started Agentstration and a second ASP.NET Core host exposing the protected PostgreSQL document provider. A worker acquired and published the data. A default run without a database started Agentstration and then skipped all three cases. The before/after timings below used a disposable PostgreSQL 17.12 server on loopback. All selected rows passed with the provider enabled.

| Historical outcome | Fast evidence | Real boundary after migration |
| --- | --- | --- |
| Unavailable, 503 | The decoder preserves `sample.busy` and the public diagnostic. Production translation preserves status 503 and the classifier permits retry. | The API accepts the acquisition. The worker persists `WaitingForProvider`, the code and the write deadline. Clearing the fault recovers the same acquisition and publishes its record to the selected DataSpace. |
| Timeout, 504 | The same component checks `sample.deadline`, the exact 504, public diagnostic and retry decision. | Before starting the recovery case, the test injects a timeout and calls the real provider validation service against the adopted DataSpace. The protected endpoint and client must carry the 504 code and public message. The 503 case supplies the common observable worker recovery. |
| Rejected, 422 | `sample.layout` stays public and terminal. A separate unit test checks that a private, non-transient DataSpace error retains its acquisition exception type, code and message. | A real acquisition fails after one attempt with the original code and diagnostic, and has no manifest, publication or structured receipt. |

Three existing Fast cases now feed an actual Problem Details HTTP response through the product decoder, both production error translations and the publication classifier. One unit case was added. Extracting the two error translations from their catch blocks separates provider diagnostics from orchestration. The existing Infrastructure test assembly received internal access to the DataSources translation. The production API, transport contracts and retry policy are unchanged. The component uses a local `HttpResponseMessage`. It does not need Moq, a fake repository, a network connection or PostgreSQL. [Fast tests](https://github.com/gbaudrit/agentstration/blob/23aee4e0fd51e7bfdcfac60ac58a46beb9fccd5b/tests/Agentstration.Infrastructure.Tests/StorageBindingFailureTests.cs) · [Retained worker and PostgreSQL witnesses](https://github.com/gbaudrit/agentstration/blob/23aee4e0fd51e7bfdcfac60ac58a46beb9fccd5b/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.StorageFailures.cs)

Changing the translation of a public provider timeout to 422 failed only the Fast timeout row and the hosted row that calls the real protected endpoint. The terminal 422 witness stayed green. The mutations used private copies and were removed before timing.

| Local selection | Baseline | After |
| --- | ---: | ---: |
| Fast / hosted cases | 3 / 3 | 4 / 2 |
| Application host starts / provider host starts | 3 / 3 | 2 / 2 |
| Median with PostgreSQL witnesses | 24.371 s | 18.767 s |
| Median for the Fast cases | 0.359 s | 0.348 s |

Reproduce from a Release build using an explicitly disposable PostgreSQL database and `AGENTSTRATION_TEST_ASC_POSTGRES` for the API module only. Check the passed and skipped counters. On `080c9b40`, run `ProtectedBindingPreservesAnExplicitPublicDiagnostic` in Infrastructure.Tests and the same hosted method with three rows. On this revision, run the selections below.

```bash
dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll --filter 'FullyQualifiedName~ProtectedBindingClassifiesStructuredPublicationFailures|FullyQualifiedName~PrivateNonTransientPublicationFailureRemainsAnAcquisitionError' --minimum-expected-tests 4 --progress off
dotnet tests/Agentstration.Api.DataSources.Tests/bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll --filter 'FullyQualifiedName~StructuredAcquisitionUsesProviderDiagnosticsAcrossProtectedBinding' --minimum-expected-tests 2 --progress off
```

## Fourteenth migration batch — Utilities rules and MCP contracts

| Historical cases | Fast evidence | Integration evidence |
| --- | --- | --- |
| Six rows for SHA-256, JSON compaction and uppercase, with both values of `dryRun` | Six direct calls assert the published SHA-256 vector, exact compact JSON and invariant uppercase result. | Three MCP cases each send both flags to the named tool. Each response must succeed and match the corresponding local implementation. Catalogue discovery still verifies that each tool advertises `dryRun`. |
| Four invalid definitions or dialects passed to both schema operations | Four rows compare the complete issues from both operations and check the exact issue code and path for a non-object definition, non-string type, unknown type and unsupported dialect. | One session calls both tools with a non-object definition and an unsupported dialect and compares the serialized diagnostics. Separate integration cases still check valid definitions, invalid instances and MCP tool errors. |
| Turkish culture casing | The existing unit test now runs in the Fast project. | The culture is restored by the fixture. The wire cases continue to verify the result of `text_upper`. |

AEP/MCP manifest and catalogue agreement, protected discovery, version identity and packaging remain hosted. The test solution referenced by the Utilities image catalogue contains both family projects. The image job runs all 20 tests. Fast runs the 11 unit cases. Integration and coverage shard B run the nine hosted cases. The extension classifier recognizes ownership of both directories, checks the exact two project paths and rejects unrelated projects. No global workflow or package reference version changed. No new mock or fake was needed. [Unit tests](https://github.com/gbaudrit/agentstration/blob/5483daccb09bbb342a4eb9bf390393ca396aa53a/tests/Agentstration.Extensions.Utilities.Tests/UtilityToolsTests.cs) · [MCP contracts](https://github.com/gbaudrit/agentstration/blob/5483daccb09bbb342a4eb9bf390393ca396aa53a/tests/Agentstration.Extensions.Utilities.Integration.Tests/UtilitiesExtensionTests.cs) · [Image test solution](https://github.com/gbaudrit/agentstration/blob/5483daccb09bbb342a4eb9bf390393ca396aa53a/tests/Agentstration.Extensions.Utilities.slnx)

A mutation accepted unknown string values for the schema type keyword. The Fast row for `unknown` failed. The remaining ten unit cases and the hosted definition/dialect witness passed. The original implementation was restored before the measurements.

| Utilities selection | Baseline | After |
| --- | ---: | ---: |
| Ten original target rows, Fast / hosted cases | 0 / 10 | 10 / 4 |
| Observed host starts for those rows | 10 | 4 |
| Median for their complete validation | 0.941 s | 1.282 s |
| Median for their Fast cases | — | 0.345 s |
| Entire family, Fast / hosted cases | 1 / 15 in the Integration module | 11 / 9 in separate modules |
| Entire family, sequential process wall time | 1.315 s | 1.566 s |

The whole-family comparison includes protected discovery and the previously host-free culture case. The after timings include the startup of two executables. The complete Utilities selection was slower locally despite six fewer host starts. The separate Fast process gives an earlier verdict for changes to the deterministic rules. To replay the focused measurements, use the same prebuilt Release configuration on both revisions. Use the first command on the baseline and the next two sequentially on the migrated revision.

```bash
dotnet tests/Agentstration.Extensions.Utilities.Tests/bin/Release/net10.0/Agentstration.Extensions.Utilities.Tests.dll --filter 'FullyQualifiedName~HashUsesTheKnownSha256VectorThroughMcp|FullyQualifiedName~JsonCompactionPreservesNestedValuesThroughMcp|FullyQualifiedName~UppercaseReturnsItsResultThroughMcp|FullyQualifiedName~InvalidDefinitionsAndDialectsReturnTheSameIssueForBothOperations' --minimum-expected-tests 10 --progress off
dotnet tests/Agentstration.Extensions.Utilities.Tests/bin/Release/net10.0/Agentstration.Extensions.Utilities.Tests.dll --filter 'FullyQualifiedName~HashMatchesTheKnownSha256Vector|FullyQualifiedName~JsonCompactionPreservesNestedValues|FullyQualifiedName~UppercaseReturnsInvariantText|FullyQualifiedName~InvalidSchemaProducesTheSameIssueForDefinitionAndInstance' --minimum-expected-tests 10 --progress off
dotnet tests/Agentstration.Extensions.Utilities.Integration.Tests/bin/Release/net10.0/Agentstration.Extensions.Utilities.Integration.Tests.dll --filter 'FullyQualifiedName~AgentToolsBindDryRunOverMcp|FullyQualifiedName~InvalidSchemaArgumentsReturnTheSameStructuredIssueOverMcp' --minimum-expected-tests 4 --progress off
```

The image job runs the following autonomous catalogue selection.

```bash
dotnet test --project tests/Agentstration.Extensions.Utilities.slnx --configuration Release --filter 'FullyQualifiedName~Agentstration.Extensions.Utilities.' --minimum-expected-tests 1
```

### Validation for batches 13 and 14

The two lots touch 15 Fast cases, including the relocated culture case. All 15 use real implementations and zero mocked dependencies, for a mean and maximum of zero per case. They introduce zero stateful fakes. Real HTTP response objects supply inputs to the provider decoder. No external repository or provider is called on these paths.

Measurements used Debian 13 x64 and .NET SDK 10.0.300. Each focused selection used prebuilt Release binaries, one instrumented TRX warm-up for test identities and host lifecycle events, then four independent uninstrumented runs with default MSTest settings. The times include discovery, test-process startup and fixture setup. They exclude compilation and PostgreSQL startup. The repeated local loops and single whole-solution observations have different precision.

| Local lane | Before, `080c9b40` | After |
| --- | ---: | ---: |
| Fast, 4 modules | 3,648 passed in 50s 333ms | 3,660 passed in 48s 682ms |
| Integration, 2 modules, optional provider profile disabled | 1,749 passed, 51 skipped in 12m 18s 590ms | 1,742 passed, 50 skipped in 13m 31s 146ms |

The complete Integration lane took longer in this single run. The repeated focused comparisons support a local DataSources saving and faster feedback for Utilities rule changes. The overall effect on CI duration remains unmeasured.

The only removed default-profile skip was the retired PostgreSQL timeout row. Both retained PostgreSQL witnesses passed with the disposable database. The separate structured-document profile passed 46/46 provider cases and 8/8 DataSources conformance cases. Matching the default-profile skips by test module and case name against the PostgreSQL TRX results verifies that all 40 database-dependent variants passed separately. Those include 18 provider cases, 13 DataSources API cases, 7 RSS cases and 2 database migration/recovery cases. The 10 remaining optional cases require configured Foundry, llama.cpp or LocalAI endpoints. The 15 related Fast storage-failure tests and 11 Utilities unit cases passed with four MSTest workers. The image catalogue ran both family assemblies. Architecture isolation, coverage inventory, extension path selection and Python packaging contracts passed. No comparable global line-coverage measurement was collected.

Following the same backend review scope as the post-batch-12 inventory, this work addressed seven of its 586 potential split cases across three protected provider failures and four invalid schema rows. That leaves 579 cases for split review. The six historical MCP tool rows were marked to retain in the original audit. Their wire checks now share three hosts. Moving the existing culture case leaves 479 independently runnable cases to review for reassignment. Twelve architecture cases remain to be routed. These three counts refer to historical MSTest variants, including individual data rows. They measure outstanding review work. Review each candidate against its real boundary before estimating removable host starts.

The next DataSources candidate, `DiscoveryPromotesExplicitTargetsAndRediscoveryMakesThemStale`, has six historical rows crossing three resource scopes and two recovery paths. Investigate which direct tests can reproduce target staleness after rediscovery. Retain integration evidence for repeat discovery with the same idempotency key, scope-specific storage, worker recovery and the HTTP 422 returned for a stale target. [Candidate cases](https://github.com/gbaudrit/agentstration/blob/5483daccb09bbb342a4eb9bf390393ca396aa53a/tests/Agentstration.Api.Resources.Tests/DataSourceApiTests.cs#L766)
