# Test lanes

Agentstration separates test execution by runtime cost and dependency type. The root `Agentstration.slnx` remains the complete build graph, while the checked-in test solutions provide explicit execution boundaries.

## Choosing a test level

Start with the input, action and observable result. Identify the defect that should make the test fail. Choose the lowest level that can expose that defect, in the test project owned by the affected family. Determine the level from the code invoked, including shared setup and individual data rows. The test solution selects what runs.

| Level | What it proves | Typical setup |
| --- | --- | --- |
| Unit | One rule or algorithm, such as accepting exactly N bytes and rejecting N + 1 across multiple reads | Invoke the production rule directly with an in-memory stream or data fixture. |
| Component | Production components cooperating in process, such as RSS mapping followed by materialization, a client's error handling, or a Razor component's response to user input | Instantiate the real services, client or UI component. Control external ports, the HTTP handler or bUnit clients respectively. |
| Integration | A contract across a real boundary, such as API authorization and status codes, production DI registrations, SQL translation, transactions or recovery after a worker restart | Exercise the actual pipeline, container, engine or persisted state that gives the result its meaning. SQLite in memory uses a real relational engine. A storage or DI integration can run without an application host. |
| Architecture | An established structural constraint, such as the Flow domain's permitted assembly references | Inspect the relevant references, source or metadata. |
| End to end | A complete user journey whose outcome depends on the running application and browser | Exercise the relevant Console or Workplace journey with Playwright and deterministic prerequisites. |

Unit and component tests run independently of order, without an application host, relational database, network call, or child process. Keep inputs and mutable state local to each test. A checked-in JSON or RSS fixture can supply realistic input. Use a controlled `TimeProvider` for deadlines and explicit synchronization for cancellation. When the fixture makes it hard to reach a rule directly, look for business logic coupled to transport or persistence. Extract a responsibility only when doing so improves the production design and preserves its public contracts.

### Family test project naming

Use the family name for ownership and the following suffixes when creating or splitting its test projects. `Fast` is the name of the execution lane.

| Project | Functional lane | Example |
| --- | --- | --- |
| `Agentstration.<Family>.Tests` | Fast | `Agentstration.DataSources.Tests` exercises input limits and mapping in process. |
| `Agentstration.<Family>.Integration.Tests` | Integration | `Agentstration.DataSources.Integration.Tests` verifies that an acquisition can resume and recover its persisted content after a restart. |

Create each project when the family has coverage at that level. For existing mixed projects, inspect the fixtures and data rows before assigning a lane. Register each project in exactly one of the two functional test solutions and update its coverage shard when moving cases. Prefer moving repeated business variations into the family's unit or component tests while retaining a real integration test for each distinct technical contract.

## Using Moq at a boundary

Use Moq when an existing interface lets the test control what an external dependency returns or observe an effect requested of it. Keep the code that decides the expected outcome real. Ask whether changing that production decision would still make the test fail.

| Boundary | What to control or observe | What to exercise |
| --- | --- | --- |
| External acquisition | Return an RSS payload, a provider error or a cancelled operation | Production reading, schema validation, transformation and failure handling |
| Repository or DataSpace storage | Supply a known resource, capture the destination and data, or verify that an invalid request causes no write | The lookup criteria, workspace or tenant identity and decision to write. Use the actual database for query translation, constraints and transactions. |
| Publication or event delivery | Capture the prepared batch or event, or verify that publication was never requested | The mapping, materialization, limit and decision to publish. Verify durable idempotence after a lost acknowledgement against real storage. |
| Remote service | Supply a response when testing the service's caller | When the HTTP client itself is under test, keep it real and use a controlled `HttpMessageHandler` to exercise request construction, response parsing and cancellation. |

In `RecordLimitRefusesTheBatchBeforePreparingPublication`, two RSS items exceed the limit of one. The production XML transformation, EDM conversion, CSDL materialization and ASC server produce `structured_ingestion_records_limit`. The test also verifies that `IAscDocumentPublisher` received no preparation request. Returning the limit error from a mocked materializer would bypass the rule this test protects. [RSS component test](https://github.com/gbaudrit/agentstration/blob/6a544d7c/tests/Agentstration.Infrastructure.Tests/RssStructuredIngestionTests.cs#L57)

- Use a fresh mock for each test. Prefer explicit `MockBehavior.Loose` and configure the responses the scenario consumes. Use `Strict` when an unexpected call would itself violate the contract.
- Match meaningful arguments such as workspace, destination and publication ID. Check cancellation propagation when the contract requires it. Use a broad matcher when the value is irrelevant, including when a rejected request must forbid writes to **any** destination.
- Assert results, errors and produced data first. Use `Verify` for a contractual effect, including `Times.Never()` for a forbidden effect. Capture a complex argument for assertions. Verify call order only when the protocol requires that order.
- Use a value or stub for fixed input and a small fake for reusable state. Keep business logic out of callbacks. Avoid partial or recursive mocks, blanket interaction checks, and new interfaces whose sole purpose is mocking. Use a real relational provider for database guarantees.
- Keep Moq in test projects and pin its stable version centrally. When introducing or upgrading it, check target-framework compatibility, transitive packages, licenses, known vulnerabilities and unnecessary external communications.

## Migrating integration tests

1. Read the assertions, setup, helper calls and data rows. For each observable guarantee, decide whether to move an already autonomous case, transfer the whole case, split the business assertions from a boundary check, or retain the integration. Identify the regression each retained integration can detect.
2. Exercise deterministic variations at unit or component level. Keep an integration test for each distinct affected contract, including transport error mapping, workspace isolation at the entry point, provider-specific behavior and durable recovery where relevant. A single representative case can cover shared wiring. Distinct HTTP error codes or provider behaviors may require separate cases.
3. Before deleting a case or data row, run the replacement and the retained boundary tests. Record the evidence under **Validation** in the PR. Group rows only when they have the same guarantee, replacement, boundary and result. Keep the original when a required profile was skipped, failed or remains unverified. Line coverage alone cannot establish equivalence.

| Original test or data row | Observable guarantee | Replacement test | Retained boundary test and profile, if applicable | Commands and results, including skips |
| --- | --- | --- | --- | --- |
| Name the original case and its inputs | State the expected value, error or forbidden effect | Name the unit or component test | Name the integration and its distinct guarantee, or explain why the guarantee is fully exercised in process | Record what actually ran |

Run the affected project first, then the required Fast and Integration lanes before handoff. Run any specialized profile needed to establish an affected boundary guarantee. When claiming a speed or infrastructure improvement, compare the same scope, parameters and parallelism across repeated runs. Count host constructions separately from starts. Track the backend and frontend independently. Test mix is a planning measure. Review each migration on the guarantees and results above. [Integration test migration plan](plan-transformation-tests-integration.md)

## Fast lane

Fast tests do not start an ASP.NET Core host, open a relational database, spawn a child process, or contact a remote provider. They cover architecture rules, component behavior, mapping, validation, and in-process command behavior.

```powershell
dotnet test --solution Agentstration.Tests.Fast.slnx --configuration Release --no-build --minimum-expected-tests 4144 --max-parallel-test-modules 4
```

## Integration lane

Integration tests exercise a real boundary such as `WebApplicationFactory`, SQLite, Git, persistent Identity, or runtime reconstruction. This lane remains deterministic and offline by default. Tests marked `Integration` for a live model provider are opt-in and report inconclusive unless their documented environment variables are supplied.

```powershell
dotnet test --solution Agentstration.Tests.Integration.slnx --configuration Release --no-build --minimum-expected-tests 954 --max-parallel-test-modules 2
```

Run both fast and integration solutions for complete required functional validation. Their union is the functional test inventory represented by the root solution.

The seven API integration test assemblies cover Flows, Execution, Resources, DataSources, DataSources.Rss, Artifacts and the remaining API routes. They share test-root fixtures, run in separate processes and participate in Integration and coverage. See [the resource-family split](ci-memory-1181.md) for the initial distribution.

On the Knowledge and Memory branch, the [hosted measurements at 73365d53](https://github.com/gbaudrit/agentstration/actions/runs/51447997879) exceeded three process budgets. Projection and transformation cases now share the process that already covers RSS materialization. The nine Data Source Bootstrap cases stay with DataSources. Its 104 discovered cases include 28 provider-dependent rows. The remaining 76 execute in the default profile and count toward the existing minimum of 75. Microsoft.Testing.Platform excludes skipped rows when enforcing this minimum. Startup completion scenarios run with the other Bootstrap scenarios. Phased enrollment runs with automatic enrollment. All six modules retain their existing filters, limits and coverage shards.

| Modules (Agentstration prefix and Tests suffix omitted) | Cases before | Cases after | Coverage | Failure threshold per process (MiB) |
| --- | ---: | ---: | --- | ---: |
| Api.DataSources and Api.DataSources.Rss | 137 + 11 | 104 + 44 | A | 2432 |
| Management.Bootstrap.Startup and Management.Bootstrap.Scenarios | 25 + 6 | 22 + 9 | A | 700 |
| Management.Aep and Management.Aep.Automatic | 43 + 6 | 39 + 10 | B | 1024 |

For each pair, run both Release test executables with `--list-tests --progress off` before and after the move. Compare the multiset of discovered names, including each parameter row and its multiplicity. This comparison preserved all 228 cases. The execution and peak measurements are recorded in [PR #1614](https://github.com/gbaudrit/agentstration/pull/1614).

For [#2661](https://github.com/gbaudrit/agentstration/issues/2661), the [hosted run](https://github.com/gbaudrit/agentstration/actions/runs/51778196083/job/160075183885) and [retry](https://github.com/gbaudrit/agentstration/actions/runs/51778196083/job/160086604302) showed working-set failures despite passing tests. The [first redistribution](https://github.com/gbaudrit/agentstration/actions/runs/51812977737/job/160185432664) at [6fe0b7f6](https://github.com/gbaudrit/agentstration/commit/6fe0b7f6b5f50fdd7956372869f6309ab0343d55) kept all 140 cases but Scenarios and Progress reached 744.8 and 724.3 MiB. In the [next hosted run](https://github.com/gbaudrit/agentstration/actions/runs/51817853568/job/160200317468), Progress still peaked at 708.5 MiB. Composition now owns all four transferred plan cases alongside the profile and extension configuration cases. Progress retains its seven original cases. The table compares the original distribution at [7a248369](https://github.com/gbaudrit/agentstration/commit/7a248369ed667f5535ef0a4d3280968539e88d09) with the eight Integration processes. The hosted minimum for each process matches its full case count. The API-only host, per-test state, worker limits and coverage shards stay unchanged.

| Management modules in order | Before | After | Coverage | Warning / failure per process (MiB) |
| --- | ---: | ---: | --- | ---: |
| Bootstrap, Bootstrap.Startup, Bootstrap.Scenarios | 37 + 22 + 9 | 31 + 17 + 9 | A | 500 / 700 |
| Bootstrap.Plans, Bootstrap.Progress, Bootstrap.Composition.Integration | 16 + 7 + 0 | 12 + 7 + 15 | A | 500 / 700 |
| Aep, Aep.Automatic | 39 + 10 | 34 + 15 | B | 832 / 1024 |

The Composition and Plans processes exceeded their 700 MiB working-set budgets while their tests passed. PlanLifecycle now runs six plan composition and progress cases from Composition and three Workspace destination cases from Plans. Composition, PlanLifecycle and Plans discover 12, 9 and 12 cases. All three run in Integration, coverage shard A and the same hosted diagnostic group. Their minimum executed counts are 10, 6 and 12, preserving the existing combined floor of 28. Each process keeps one worker and the 500 MiB warning and 700 MiB failure limits. [PR #2106](https://github.com/gbaudrit/agentstration/pull/2106)

For [#2112](https://github.com/gbaudrit/agentstration/issues/2112), the [hosted Execution process](https://github.com/gbaudrit/agentstration/actions/runs/51549720575/job/159333652599) passed 99 tests but reached 2498.8 MiB against a 2432 MiB ceiling. The three collection and eleven Agent constraint cases now run in the Flows process using the shared API test Worker. Comparing the discovered names and row multiplicities as above preserves all 182 cases (Execution and Flows, 99 + 83 to 85 + 97). Both modules remain in Integration and coverage shard B, with sequential diagnostics and unchanged 2048/2432 MiB budgets. [PR #1658](https://github.com/gbaudrit/agentstration/pull/1658) records the measurements.

The #1044 reconciliation moves the 12 ToolDefinition and 5 relay API cases into the existing `Agentstration.Api.Tests` assembly, retaining the existing per-assembly host/Worker fixture pattern and preserving test namespaces and method names. Each assembly owns its fixture sources; the opt-in host instrumentation remains owned by the test root. Before redistribution, all 133 Management API cases passed, but [the retained CI diagnostic](https://github.com/gbaudrit/agentstration/actions/runs/42512171729/job/128828401591) measured 2831.1 MiB against its unchanged 2560 MiB ceiling. At that baseline, redistribution preserved all 1099 Integration cases (40 API and 116 Management API). Subsequent #1079 moved five Storage execution cases into Management Storage and added one StorageType administration case, leaving 112 Management API cases. Keep the existing process/worker limits and memory ceilings, and retain new diagnostic measurements before claiming a memory improvement.

By PR #1273, Management API had grown to 164 cases and again exceeded the same ceiling despite all tests passing. Its [CI investigation](ci-memory-1273.md) moves the 40 Model/Profile/Provider cases to `Agentstration.Management.Models.Api.Tests`, leaving 124 in Management API. Both compile the test-root `ManagementApiTestFixtures`, retain private per-test state and one class worker, and run separately with unchanged 1920/2560 MiB limits. The original split required 124 + 40 cases. Management API now runs in partition B and Model API runs in partition A.

At `2788f8ec`, all 118 Management API tests passed twice, with peak working sets of 2583.9 and 2585.8 MiB against the 2560 MiB limit. The 20 Tool, ToolSet and Runtime Profile cases now run in `Agentstration.Tools.Integration.Tests`. The remaining 98 run in `Agentstration.Management.Api.Tests`. Both projects stay in Integration and coverage partition B. They use the same API-only host fixtures, private per-test state and one class worker per process. The `management-api` diagnostics job runs them sequentially and requires all 98 + 20 cases, up from a minimum of 117. Each process retains the 1920 MiB warning and 2560 MiB failure thresholds.

On the Declarative Resource Provisioning branch at `ee9084d0`, all 108 Management API cases passed in both attempts, with peak working sets of 2581.1 and 2607.2 MiB. The 28 Connected Service cases now run in `Agentstration.ConnectedServices.Integration.Tests`, with 80 cases in Management API. Both projects use the shared API-only host and worker, remain in Integration and coverage partition B, and run in separate processes with one class worker each and the existing 1920/2560 MiB thresholds. The diagnostic requires all 80 + 28 cases. [First attempt](https://github.com/gbaudrit/agentstration/actions/runs/53012245526/job/164151962421) · [Retry](https://github.com/gbaudrit/agentstration/actions/runs/53012245526/job/164170825502)

The System Explorer synchronization onto main after #1511 adds 32 API cases to the 133-case Management process. [The hosted diagnostic](https://github.com/gbaudrit/agentstration/actions/runs/48422584846/job/148730874087) measured 3045.2 MiB against its unchanged 2560 MiB ceiling and reported one failed test; that test result remains separate from the memory observation. The Explorer, System, deployment, reconciliation and operations cases now run in `Agentstration.SystemGraph.Api.Tests`, preserving their source, names, data rows and assertions. Management API retains its complete inventory and its existing minimum of 124 cases (the local post-split run executed 133). Separating stream transport assertions from independent limit/direction validation adds one isolated test: the new process requires all 33, without removing any assertion. The stream retains its 20-second budget; empty-root validation uses an explicit empty namespace instead of traversing unrelated bootstrap metadata. Both keep one class worker and the existing 1920/2560 MiB limits, share only the test-root host/Worker fixtures, and participate in Integration, coverage shard A and sequential hosted diagnostics. This bounds process workloads; it does not claim a product memory fix. Post-split measurements and complete validation are recorded in PR #1205.

### Local Storage link rejection on Windows

`LocalStorageContentTests.LinksAtStorageDirectoryAndContentFileAreRejected` creates real directory and file symbolic links before checking that Storage rejects them. The Windows test session must have permission to create those links. A privilege failure during setup is an environment limitation, not a successful Storage validation: report it explicitly and run the case in an environment with that capability. Keep the rejection assertions enabled; do not replace this check with a passing stub or silently skip it.

### SQLite connection pooling regression

`SqliteConnectionPoolTests` in `Agentstration.Management.Storage.Tests` exercises concurrent pooled opens with active readers. Sixteen dedicated workers check that live logical connections retain distinct native handles and independent query results across 500 alternating cold and warm waves. The test uses its own temporary database, has a bounded execution time, and clears only that database's pool between cold waves and during cleanup. Its test output records the loaded managed driver and native SQLite versions.

The central `Microsoft.Data.Sqlite.Core` pin includes the upstream pooled-connection ownership correction from 10.0.13 independently of the EF Core version. Keep the SQLitePCLRaw bundle compatible with the driver. For a focused check after the Release build:

```powershell
dotnet test --project tests/Agentstration.Management.Storage.Tests --configuration Release --no-build --filter FullyQualifiedName~SqliteConnectionPoolTests --minimum-expected-tests 1
```

## Functional coverage

CI collects managed-code coverage from the required Fast and Integration inventory on two partitioned runners while the uninstrumented functional lanes remain in `build-and-test`. The raw shard reports are merged into one consolidated result after both runners complete. Performance workloads, live-provider scenarios, test assemblies, generated sources, and files outside product `src` directories are excluded. Coverage is initially report-only: collection or report-generation failures fail CI, but the measured percentage does not.

After restoring dependencies and building the root solution, reproduce the CI report locally with:

```powershell
dotnet tool restore
./scripts/ci/run-functional-coverage.ps1 -Configuration Release -NoBuild
```

The script merges every module result into `artifacts/coverage/report/Cobertura.xml`, writes the line and branch totals to `artifacts/coverage/report/summary.md`, and generates the browsable report at `artifacts/coverage/report/index.html`. The same summary appears in the GitHub Actions run, and the complete raw and consolidated output is retained as the `functional-code-coverage` artifact.

The Fast and Integration jobs each have a 30-minute budget. Coverage shard A also collects the Fast lane and has 45 minutes. Coverage shard B has 30 minutes, matching Integration-B. The [instrumented run on `d56b962f`](https://github.com/gbaudrit/agentstration/actions/runs/52566178837/job/162651141017) reached the former 20-minute limit with 19 of 21 modules complete and the Tools and Web modules still running. The [same suite without coverage](https://github.com/gbaudrit/agentstration/actions/runs/52566178837/job/162651141137) passed. The job budget change preserves module inventories, parallelism and minimum test counts.

## Performance lane

Performance workloads live in a dedicated project and are never discovered by the fast or integration lanes:

```powershell
$env:AGENTSTRATION_STORAGE_BENCHMARK_PROVIDER = "Sqlite"
$env:AGENTSTRATION_STORAGE_BENCHMARK_REPORT = "artifacts/storage-benchmark-sqlite.json"
dotnet test --solution Agentstration.Tests.Performance.slnx --configuration Release --no-build --filter TestCategory=Benchmark --minimum-expected-tests 1 --max-parallel-test-modules 1
```

The report records workload parameters, provider, elapsed time, runtime and OS metadata, throughput, median, p95, errors, conflicts, and retries. SQLite remains the local default; set `AGENTSTRATION_TEST_POSTGRES` for an opt-in PostgreSQL run. Pull requests execute only a bounded contention smoke for relevant storage paths. Full workloads run from the scheduled or manual `Storage performance` workflow and publish their JSON reports. Latency and throughput gates remain disabled until representative baselines have been collected; zero storage errors is always required.

## CI concurrency and memory diagnostics

The [first Integration run](https://github.com/gbaudrit/agentstration/actions/runs/51830061428/job/160240621419) and [retry](https://github.com/gbaudrit/agentstration/actions/runs/51830061428/job/160252553110) on `07bd1f98` reached the 30-minute job limit after 31 and 40 of 41 modules finished. CI now runs the same uninstrumented Integration tests on two runners. Both jobs use the shared Linux build and retain the 30-minute limit. Each runner can run two modules concurrently, so up to four Integration modules can run across the two machines.

- `functional-tests-Integration-A` uses `Agentstration.Tests.CoverageA.slnx` with a minimum of 563 tests.
- `functional-tests-Integration-B` uses `Agentstration.Tests.CoverageB.slnx` with a minimum of 904 tests.

The minimum counts include skipped cases. The reference run on `07bd1f98` recorded 518 passes and 45 skips in A, and 857 passes and 47 skips in B. Compare both outcomes when requalifying [#2664](https://github.com/gbaudrit/agentstration/issues/2664). The two solutions supply project lists only. The classification step verifies that they partition `Agentstration.Tests.Integration.slnx` exactly and have no overlap with Fast. The required `build-and-test` check waits for Fast and both Integration jobs. The local and release commands still use the full Integration solution. Coverage collection runs separately.

The fast, integration, and performance lanes cap concurrent test modules per runner at 4, 2, and 1 respectively. Host-heavy API and Management modules also use one class worker per assembly. The hosted diagnostics matrix runs Management API, Data Sources API, and the remaining modules on three separate runners. Each job consumes the shared Release build and runs in parallel with functional coverage. The `scripts/ci/run-hosted-module-diagnostics.ps1` runner uses `scripts/ci/run-test-module-with-diagnostics.ps1` to execute each module in a separate process. It attempts every selected module before reporting a group failure. The diagnostic artifact excludes test output and payloads.

Each JSON report records total/passed/failed test counts, TRX availability, process exit code, duration, process peak working set, process peak private memory, aggregate peak working set for active `dotnet` processes, collector runtime and OS, and GitHub source revision/run/attempt. `failureReasons` distinguishes `working-set-budget-exceeded`, `test-process-exit`, `test-failures`, `test-count-below-minimum`, and missing/invalid test reports. Reasons can coexist. A successful test exit with only a working-set failure establishes a budget breach; it does not establish an OOM kill or a managed-memory leak. Aggregate `dotnet` working set is contextual and is not the per-module budget metric. Local runs may omit GitHub provenance. Run `./scripts/ci/test-hosted-module-diagnostics.ps1` to verify classification, unchanged budget enforcement, payload exclusion and collection after a failure.

The [CI memory investigation for PR #1181](ci-memory-1181.md) retains the evidence and its limits. All three resource-family modules enforce the original 2432 MiB failure ceiling. The split bounds the workload retained in each process; it does not establish or repair a product memory leak.

Data Sources diagnostics on the Linux runner warn at 2048 MiB and fail at
3072 MiB. The [first #2713 run](https://github.com/gbaudrit/agentstration/actions/runs/51920600055/job/160529562476)
and [its retry](https://github.com/gbaudrit/agentstration/actions/runs/51920600055/job/160538820560)
completed 79 tests without failures and peaked at 2503.4 and 2462.1 MiB.
Both exceeded the former 2432 MiB ceiling. The 3072 MiB ceiling keeps about
570 MiB of headroom above the larger measurement. The warning still exposes
memory growth. Exit codes, missing reports and test failures remain separate
failure signals. A working-set warning alone does not establish an OOM.

All Bootstrap processes retain the original 500/700 MiB warning and failure limits. The [PR #1224 investigation](ci-memory-1224.md) records the cumulative working-set breach and the unchanged 60-case inventory. All Bootstrap modules remain in Integration and coverage shard A with unchanged module concurrency.

The Management budgets below use Release runs on Windows 11 10.0.26200 with .NET 10.0.10/10.0.11, collected during #298. `Agentstration.Management.Api.Tests` was recalibrated during #745 from 108-test Release runs: 1784.1 MiB peak working set on Ubuntu 24.04.5 with .NET 10.0.12 and 1757.6 MiB on Windows 11 10.0.26200 with .NET 10.0.11. `Agentstration.Management.Security.Tests` was recalibrated from 59-test runs in the same change: 1193.7 MiB on Ubuntu and 1127.6 MiB on Windows. The consolidated `Agentstration.Api.Tests` baseline was collected on the same Windows build with .NET 10.0.11 during #142: 191 tests in 200 seconds, 1503.7 MiB peak working set, 1176.6 MiB peak private memory, and 1621.2 MiB aggregate `dotnet` working set. A warning is evidence to review the Linux and Windows trend; a failure caps regression relative to the retained baseline. Adjust these values only after retaining representative artifacts from both runner families.

The minimums in this historical table reflect the corresponding baseline. See the [hosted module definitions](../../.github/workflows/ci.yml) for currently enforced counts and the [Integration lane](#integration-lane) for the Knowledge and Memory redistribution.

| Module | Baseline peak (MiB) | Warning (MiB) | Failure (MiB) | Minimum tests |
| --- | ---: | ---: | ---: | ---: |
| `Agentstration.Api.Tests` | Pending after split | 2048 | 2432 | 40 |
| `Agentstration.Api.Flows.Tests` | Pending after split | 2048 | 2432 | 80 |
| `Agentstration.Api.Execution.Tests` | Pending after split | 2048 | 2432 | 58 |
| `Agentstration.Api.Resources.Tests` | Pending after resource-family split | 2048 | 2432 | 77 |
| `Agentstration.Api.DataSources.Tests` | Pending after resource-family split | 2048 | 2432 | 82 |
| `Agentstration.Api.Artifacts.Tests` | Pending after resource-family split | 2048 | 2432 | 38 |
| `Agentstration.Management.Api.Tests` | 1784.1 before redistribution | 1920 | 2560 | 98 |
| `Agentstration.Tools.Integration.Tests` | Pending CI baseline after split | 1920 | 2560 | 20 |
| `Agentstration.Knowledge.Integration.Tests` | Pending CI baseline after split | 1920 | 2560 | 4 |
| `Agentstration.Stores.Integration.Tests` | Pending CI baseline after split | 1920 | 2560 | 9 |
| `Agentstration.SystemGraph.Api.Tests` | Pending CI baseline after Explorer split | 1920 | 2560 | 34 |
| `Agentstration.Management.Models.Api.Tests` | Pending CI baseline after split | 1920 | 2560 | 39 |
| `Agentstration.Management.Bootstrap.Tests` | 355.3 | 500 | 700 | 35 |
| `Agentstration.Management.Bootstrap.Startup.Tests` | Pending | 500 | 700 | 17 |
| `Agentstration.Management.Bootstrap.Scenarios.Tests` | 616.2 | 500 | 700 | 9 |
| `Agentstration.Management.Bootstrap.ProviderCatalogue.Integration.Tests` | 558.8 | 500 | 700 | 6 |
| `Agentstration.Management.Bootstrap.Plans.Tests` | Pending CI baseline after split | 500 | 700 | 12 |
| `Agentstration.Management.Bootstrap.History.Integration.Tests` | Pending | 500 | 700 | 8 |
| `Agentstration.Management.Bootstrap.Composition.Integration.Tests` | Pending | 500 | 700 | 10 |
| `Agentstration.Management.Bootstrap.PlanLifecycle.Integration.Tests` | Pending | 500 | 700 | 6 |
| `Agentstration.Management.Bootstrap.Progress.Tests` | Pending | 500 | 700 | 7 |
| `Agentstration.Management.Security.Tests` | 1193.7 | 1280 | 1664 | 64 |
| `Agentstration.Management.Aep.Tests` | Pending CI baseline after redistribution | 832 | 1024 | 32 |
| `Agentstration.Management.Aep.Automatic.Tests` | Pending CI baseline after redistribution | 832 | 1024 | 20 |

The Management API module passed all 130 tests and peaked at 2676.7 MiB on the hosted diagnostics runner. The Knowledge module covers definitions, instances, and portable Packs. The Stores module covers Storage and Store contracts. At that point, all 130 cases (117 + 4 + 9) ran in Integration and coverage shard A. Hosted diagnostics ran the three modules sequentially with the same per-process budgets. [PR #1614](https://github.com/gbaudrit/agentstration/pull/1614) and [hosted diagnostics](https://github.com/gbaudrit/agentstration/actions/runs/49482636111/job/152333418433)

The [first Bootstrapping qualification run](https://github.com/gbaudrit/agentstration/actions/runs/51556606841/job/159355166924) passed all 129 cases in Bootstrap, Bootstrap.Startup, Bootstrap.Plans and Aep but exceeded the memory limits in all four processes. After the redistribution for [#2661](https://github.com/gbaudrit/agentstration/issues/2661), the eight application history cases run in a separate Integration process on coverage shard A. The seven Bootstrap and two Aep processes cover 154 cases in total. Each process retains its family limits.

The provider cutover moved six OpenAPI and Crawl4AI cases to the provider catalogue process. The nine remaining scenarios and the six provider catalogue cases passed below 700 MiB per process. The same run passed all 34 AEP lifecycle cases and measured 1034.4 MiB against a 1024 MiB limit. The two Hindsight startup cases now run in the automatic enrollment module with the same shared fixtures. The two AEP processes retain the same memory limits. [Provider cutover diagnostics](https://github.com/gbaudrit/agentstration/actions/runs/53287527412/job/165029088824)

The six API modules inherit the consolidated module's current CI warning/failure limits of 2048/2432 MiB. These are retained ceilings, not measured baselines for the new assemblies. In main run `41710631042`, the consolidated module passed all 235 tests but exceeded its failure ceiling at 2464.2 MiB; the preceding run measured 2417.3 MiB. Retain measurements of the split modules before recalibrating their budgets or claiming a memory or duration improvement.

The AEP budget was recalibrated during #916 after the hosted enrollment and bundle reconciliation coverage grew from the original 11-test baseline to 29 tests. All 29 tests passed in both retained runs: [Linux report](/test-diagnostics/aep-linux-2026-11-02.json) (Ubuntu 26.04.1, .NET 10.0.14) peaked at 763.4 MiB, and [Windows report](/test-diagnostics/aep-windows-2026-11-02.json) (Windows 10.0.26300, .NET 10.0.11) peaked at 691.7 MiB. The Linux report retains the original failed status because it exceeded the former 700 MiB cap despite a successful test exit. The Windows baseline was collected without memory thresholds. The revised warning/failure limits are 832/1024 MiB, and the minimum expected count is raised to 29 so missing scenarios cannot silently pass diagnostics. Only the AEP budget changes; the per-assembly worker limit remains one.

## Project classification

| Test project | Lane | Boundary or rationale |
| --- | --- | --- |
| `Agentstration.ArchitectureTests` | Fast | Assembly dependency rules |
| `Agentstration.Asc.Tests` | Fast | In-process ASC byte-range transfers, UTF-8 boundaries, malformed MCP replies over in-memory streams, SDK dependency constraints and AEP/ASC serialization |
| `Agentstration.Awp.Tests` | Fast | AWP contracts and in-process artifact processing by the real worker executor with a fixed clock and an in-memory HTTP transport |
| `Agentstration.Console.Client.Tests` | Fast | HTTP and SignalR mappings, pagination, errors, retries, and credential forwarding without an authoritative server |
| `Agentstration.Console.Components.Tests` | Fast | Console Razor behavior, presentation state, permissions, localization, and static assets with mocked clients |
| `Agentstration.ResourceManagement.Tests` | Fast | Resource access policies and descendant-use rules with in-memory ports |
| `Agentstration.Storage.Tests` | Fast | Storage type/version, explicit export mappings, protected resolution, drift, authorization and concurrency with deterministic in-memory ports |
| `Agentstration.Schemas.Tests` | Fast | Schema format selection and capability validation |
| `Agentstration.DataSources.Tests` | Fast | Discovery and acquisition input contracts, target freshness, raw sample conformance, RSS transformation with shipped schemas and mapping, and JSON projection |
| `Agentstration.Flows.Tests` | Fast | Draft validation and publication, graph and artifact processing rules, output contracts, tool steps, snapshots and dispatch |
| `Agentstration.Extensions.Tests` | Fast | Credential pairing, tenant-scoped reference resolution and registration through a controlled resource store |
| `Agentstration.Http.Diagnostics.Tests` | Fast | Outgoing capture, redaction and streaming through the production handler with an in-process HTTP transport stub |
| `Agentstration.Secrets.Tests` | Fast | Secret capability authorization, expiry and single-use redemption with fakes |
| `Agentstration.Infrastructure.Tests` | Fast | Infrastructure adapters for HTTP, Flow tool execution and DataSource publication, Knowledge freshness and publication limits, AEP bundle inventory, native JSON/XML transformations and artifact schema evidence |
| `Agentstration.Tools.Tests` | Fast | Pure tool validation and in-memory use cases |
| `Agentstration.Tools.SourceRegistry.Tests` | Fast | In-process CLI and manifest validation |
| `Agentstration.Web.Components.Tests` | Fast | bUnit component behavior |
| `Agentstration.Web.FlowDesigner.Tests` | Fast | bUnit and graph projection behavior |
| `Agentstration.Workplace.Components.Tests` | Fast | bUnit component behavior |
| `Agentstration.Http.Diagnostics.Integration.Tests` | Integration | Outgoing handler registration and configuration binding, deployed host settings, and incoming ASP.NET Core middleware |
| `Agentstration.Asc.Integration.Tests` | Integration | Authenticated HTTP/MCP transfers, typed client error mapping, wire-format witnesses, provider and structured-document conformance, and transfer recovery |
| `Agentstration.Application.Tests` | Integration | Application use cases and their SQLite-backed contracts without the executable host |
| `Agentstration.Management.Storage.Tests` | Integration | SQLite control-plane, Identity persistence, secrets, audit, and trigger storage |
| `Agentstration.Management.Sources.Tests` | Integration | Source provider, registry transport, and Pack composition behavior without the executable host |
| `Agentstration.Api.Tests` | Integration | Cross-cutting authentication registration, OpenAPI, MCP catalog, Tool audit, and ToolDefinition/relay publication and adoption transport behavior |
| `Agentstration.Api.Flows.Tests` | Integration | Flow authoring, persistence, execution, recovery, scope isolation, and hosted Flow APIs |
| `Agentstration.Api.Execution.Tests` | Integration | Hosted Work, Workplace, Runtime Run, SignalR, and AWP worker execution boundaries |
| `Agentstration.Api.Resources.Tests` | Integration | Sources, Source Registry, Packs, and Data Source API transport behavior |
| `Agentstration.Api.DataSources.Tests` | Integration | Data Source acquisition, Knowledge Snapshots and structured Storage |
| `Agentstration.Api.Artifacts.Tests` | Integration | Artifact APIs, processing and storage-backed content |
| `Agentstration.Management.Api.Tests` | Integration | Hosted Management API tests using the API-only test profile |
| `Agentstration.SystemGraph.Api.Tests` | Integration | Authorized Explorer, System, deployment, reconciliation and operations API tests using the API-only profile |
| `Agentstration.Tools.Integration.Tests` | Integration | Hosted Tool, ToolSet, agent revision and Runtime Profile contracts using the API-only test profile |
| `Agentstration.Management.Models.Api.Tests` | Integration | Hosted Model/Profile/Provider API and exact-read tests using the same API-only test profile |
| `Agentstration.Management.Bootstrap.Tests` | Integration | Bootstrap framework, catalog and startup contracts using the API-only test profile |
| `Agentstration.Management.Bootstrap.Scenarios.Tests` | Integration | Startup completion and versioned Assistant/documentation profiles |
| `Agentstration.Management.Bootstrap.ProviderCatalogue.Integration.Tests` | Integration | OpenAPI and Crawl4AI native provisioning, startup selections and retained publication references |
| `Agentstration.Management.Bootstrap.Composition.Integration.Tests` | Integration | Enrollment policies, additional settings, extension selectors and configuration |
| `Agentstration.Management.Bootstrap.PlanLifecycle.Integration.Tests` | Integration | Catalog drift, target order and collisions, cancellation, Workspace isolation and deferred validation, and Workspace destination preview |
| `Agentstration.Management.Bootstrap.Startup.Tests` | Integration | Instance initialization, profile discovery and connected service startup |
| `Agentstration.Management.Bootstrap.Plans.Tests` | Integration | Multi-target plans, Pack origin, future targets and producer bindings |
| `Agentstration.Management.Bootstrap.History.Integration.Tests` | Integration | Scoped application history over HTTP, database reopen, version pinning and resource attribution |
| `Agentstration.Management.Bootstrap.Progress.Tests` | Integration | Durable application progress and recovery |
| `Agentstration.Management.Security.Tests` | Integration | Identity, authorization, local-account, and interactive Security boundaries |
| `Agentstration.Management.Aep.Tests` | Integration | AEP enrollment lifecycle using the API-only test profile and host-free SQLite checks for governed bundle inventory |
| `Agentstration.Management.Aep.Automatic.Tests` | Integration | Automatic and phased enrollment, shared keys, storage contributions and Hindsight startup |
| `Agentstration.ModelProviders.Tests` / `Agentstration.ModelProviders.Integration.Tests` | Fast / Integration | Provider resolution and protocol rules / AEP, registered clients and two-hop inference |
| `Agentstration.Runtime.Tests` / `Agentstration.Runtime.Integration.Tests` | Fast / Integration | Orchestration and execution rules / SQLite reconstruction, worker lifecycle and service registration |
| Split autonomous extension families | Fast / Integration | Foundry, LocalAI, LlamaCpp, Ollama, Git, Utilities, Crawl4AI, OpenApi and PostgreSql use `Agentstration.Extensions.<Family>.Tests` for direct contracts and `Agentstration.Extensions.<Family>.Integration.Tests` for boundaries such as a hosted manifest, a subprocess or an opt-in provider. [Image test inventory](extension-test-isolation.md) |
| `Agentstration.ResourcePlanning.Tests` / `Agentstration.ResourcePlanning.Integration.Tests` | Fast / Integration | Plan and composition rules / persistence and SQLite-backed workflows |
| `Agentstration.Sources.Tests`, `Agentstration.Work.Tests` | Fast | Source manifest and binding validation, registry synchronization / work state and access rules |
| `Agentstration.Agents.Tests`, `Agentstration.Identity.Tests` | Fast | Agent definition, manifest and compilation / scoped request context |
| `Agentstration.Tools.Mcp.Tests`, `Agentstration.Web.Hosting.Tests` | Fast | MCP tool catalogue decisions / startup admission and middleware using in-process contexts |
| `Agentstration.Web.Ux.Tests` | Fast, ServerUx | HTML served by the startup waiting page. Run this project independently for the server UX suite. |
| `Agentstration.Extensions.OpenDal.Tests` | Integration | Official native OpenDAL filesystem/S3/Azure operators, real ASC/MCP, isolation, progressive transfer and restart |
| `Agentstration.Web.Tests` | Integration | Combined standalone composition, startup, storage profiles, workers, and lifecycle |
| `Agentstration.Performance.Tests` | Performance, opt-in | SQLite/PostgreSQL relational storage concurrency workloads and machine-readable reports |
| `Agentstration.Workplace.Web.Tests` | Integration | Workplace HTTP host |

The autonomous AEP SDK keeps its own `aep/Aep.slnx` validation because it can be built and released independently from the product solution.

## CI inventory and execution safeguards

Run `./scripts/ci/test-ci-contracts.ps1` to check coverage partition completeness and path-selection regressions. The classifier also runs these checks before selecting jobs. Rename detection is disabled when gathering changed paths so both the removed and added paths contribute to validation selection. Storage/application families, including Resource Planning and Security, and every PostgreSQL project select PostgreSQL checks; Console Web, Client and Components select Browser UX on pull requests and main pushes. The required `build-and-test` check keeps its existing name and documentation-only success path.

### Branch CI during merge conflicts

A push to a branch other than `main` checks whether GitHub reports a merge
conflict for an open, same-repository PR targeting `main` at the exact pushed
commit. The check retries briefly while GitHub computes mergeability. A confirmed
conflict runs the Release build and the Fast and Integration lanes on that commit.
The normal change classifier uses the PR's common ancestor with `main` to select
the additional checks and determine which files require formatting validation.
For mergeable PRs, pushes without a matching PR, and unknown mergeability, the
workflow stops after the conflict check.

GitHub shows this run as **CI fallback** with a `branch-build-and-test` result.
The required `build-and-test` check on the PR still validates GitHub's test merge.
GitHub loads the push workflow from the pushed commit, so the branch must contain
the workflow with fallback support.

### Catalogue-driven extension selection

`scripts/ci/classify-changes.ps1` combines product, server/Worker and AEP extension
selection. The single extension selector and its contracts live under
`scripts/ci/extensions/`. Both contract suites run during the existing
`classify-changes` job; no new publication or test pipeline is introduced.

Only implemented `deploy/images/extensions/*.json` entries grant extension
ownership. The selector derives source and test directories, the independent
version file and recipe from `project`, `testProject`, `versionFile` and
`dockerfile`. Adding a catalogue therefore needs no provider-specific expression
in the central classifier. Uncatalogued extensions retain product checks.

| Changed inputs | Selected OCI validation | Product functional/coverage/diagnostic lanes |
| --- | --- | --- |
| One implemented extension's source, dedicated tests, version or catalogue | That extension | Skipped |
| Explicitly owned files in a shared test project (`ci.testPaths`) | Declared owners and explicit shared dependencies | Skipped unless another input requires product checks |
| Several implemented extensions, with optional documentation | Those extensions | Skipped |
| `scripts/ci/extensions/**` | All implemented AEP extensions | Skipped |
| Generic AEP enrollment smoke/Compose | All implemented AEP extensions | Skipped |
| AEP protocol, client or Microsoft.Extensions.AI adapter used by the Worker | All implemented AEP extensions, Worker and server | Retained with AEP checks |
| ASC abstractions | OpenDAL, PostgreSQL and server | Retained |
| Worker and server libraries, including JSON Schema to EDM | Worker and server | Retained |
| Root `LICENSE` or `NOTICE` copied into the images | All implemented images | Skipped |
| Common image builder, unknown packaging helper, generic recipe or OCI workflow | All affected image families, including server/Worker | Skipped unless a product input is also changed |
| Shared .NET/build settings, central `scripts/ci/**` outside `extensions/`, or the main CI workflow | All implemented images | Retained |
| Mixed product/extension changes, shared test fixtures or declared shared dependencies | Dependent images | Retained |
| Unknown/removed catalogue or unknown source | Remaining affected images | Retained; malformed catalogues fail classification |
| Manual CI dispatch | All implemented images | Retained |

The `dotnet` result controls the full build, Windows lifecycle, Fast/Integration,
both coverage shards/publication and both hosted-diagnostic groups. `storage` and
`container` are independently derived from product-owned inputs: the autonomous
PostgreSQL document extension does not select the server's PostgreSQL profile.
Extension selector edits select AEP images without pulling in unrelated
server/Worker images. Changes to the central selector itself deliberately retain
the complete transverse checks.

The existing `build-and-test` gate waits for the selected OCI matrix and rejects
failed, cancelled or unexpectedly skipped validation. Test inventories, coverage
partitioning/collectors, memory budgets, publication credentials and module
concurrency are unchanged. Rename detection remains disabled, so removed and
added paths both contribute. Run `./scripts/ci/extensions/test-classify-changes.ps1`
for the focused contracts or `./scripts/ci/test-ci-contracts.ps1` for the complete
selection/inventory/result-gate contracts. Temporary catalogues exercise the
pending extensions without committing an unimplemented image entry.

Resource Plan UX excludes autonomous `src/extensions/**` sources from its broad
`src/**` trigger, while mixed product changes still trigger it. Editing that
specialized workflow runs its own Playwright validation, without also selecting
unrelated product CI. Browser UX keeps its explicit Utilities source dependency
because its executable journeys use that extension. CodeQL, Dependency Review
and PR metadata remain independent; documentation builds still run when the
relevant documentation changes. These workflows are not disabled by extension
classification. No live model, registry credential or Azure dependency is added.

Coverage emits one assembly-named TRX per module. Collection and publication check each required module's TRX coverage attachment against its actual Cobertura file; missing, reused, malformed or unexpected reports fail publication; byte-identical TRX attachment copies are consolidated once. Fast and Integration remain authoritative inventories; Coverage A/B must partition Integration exactly. Performance and live-provider execution remain optional.

Linux validation compiles `Agentstration.slnx` once in `build-linux`, plus the autonomous AEP solution when selected. Fast, Integration-A and Integration-B then run in parallel on separate runners. AEP, both coverage shards, all three hosted diagnostic groups, and selected PostgreSQL checks also consume that build with `--no-build`. Consumers start when compilation and artifact publication finish. Windows lifecycle and container builds remain independent. The required `build-and-test` check aggregates the build and selected functional/AEP and extension-image results, fails on failed or unexpectedly skipped dependencies, and retains documentation-only success.

The run-scoped Linux artifact contains tracked projects' `bin` and `obj` directories in a Zstandard-compressed tar archive, preserving executable modes, hidden generated files and timestamps. Its context manifest binds it to the checkout revision, exact SDK, OS, architecture, checkout path and NuGet package path; consumers reject mismatches before extraction. GitHub-hosted Linux runners must use matching checkout/package paths because generated static-web-asset files can contain absolute paths. Each consumer still restores and audits packages so a partial NuGet cache cannot silently omit dependencies. The build archive is retained for three days; rerun the producer too if it expires. Archive size and packaging duration appear in the build job summary. Compare artifact transfer costs, total runner minutes and complete elapsed time before claiming a speedup.

AEP tests remain in coverage shard B based on retained collection timings (A/B: 600/321 seconds in run 41668461593). Hosted diagnostics retain isolated Management API and other-module runners, all uninstrumented memory budgets and one worker per assembly. Build reuse changes neither test inventories nor coverage-report completeness checks.

Compare candidate workflow runs with the retained baseline runs 41668461593, 41646766981 and 41498304716 (17m30, 20m and 17m40 elapsed respectively). Retain source SHA, runner/runtime, job and step durations, test totals, coverage, diagnostic memory, complete elapsed time and total runner minutes. These historical runs use different revisions; they establish costs, not a controlled percentage improvement. Candidate measurements are required before claiming a speedup.

Browser UX runs Desktop Chromium in two Playwright shards on separate runners; Mobile Chromium and locale contracts each use one runner. Every runner retains one Playwright worker and isolated product hosts/data. The required `browser-ux` check waits for all four matrix jobs to succeed, and evidence artifacts include the project and shard index. Each runner restores the NuGet package cache using the same key and OS fallback as the main build job; `dotnet restore` and NuGet auditing still run on cache hits. The npm cache remains keyed by the browser workspace's lockfile. Compare complete elapsed time and total runner minutes against Browser UX runs 41733014469 and 41734413136 before claiming a measured speedup; the latter includes a mobile rerun tracked in #997.

## Extension-owned test projects

See the [extension isolation inventory](extension-test-isolation.md) for source
movements, retained consumer scenarios, dependency boundaries, lane/shard mapping
and project/filter handoff to packaging PRs. Run one extension independently, for
example:

```powershell
dotnet test --solution tests/Agentstration.Extensions.Ollama.slnx --configuration Release --minimum-expected-tests 5
```

The architecture suite traverses dedicated test project references and rejects a
direct or transitive dependency on another extension executable. The existing CI
inventory contract rejects missing or duplicate coverage projects. A shared Ollama
inference fixture is compiled by its extension tests and the product two-hop tests;
changes to it retain product validation.

The Utilities image validates both family projects using the test solution in its catalogue. Eleven Fast cases exercise the tools directly. Nine hosted cases exercise the AEP manifest, protected discovery, MCP catalogue, calls and error responses. The hosted module belongs to coverage shard B. The product's `McpToolCatalogTests` in `Agentstration.Api.Tests` also use the Utilities host to verify governance, credentials, schema resolution and invocation through the product pipeline.

## Management fixture boundaries and profiling

The required inventory contains 1,731 cases: Fast contains 777 and Integration 954 (including 12 optional cases without live-provider or PostgreSQL configuration). Twenty-four boundary-free cases moved from Management API/Security into ResourceManagement, Schemas, Secrets and Infrastructure test projects. Their existing test names are retained. Coverage follows these inventories automatically and expects 33 module reports after splitting the API integration assembly.

Flow recovery regressions cover terminal history, multiple active pages, equal update times, exact Instance/Tenant/Workspace keys, active leases, and input expiry while earlier runs become terminal. SQLite query checks require bounded, status-filtered key reads without loading payloads. The PostgreSQL CI lane also runs `FlowRecoveryRepairsLegacyStatusesAndDrainsChangingPages`: it creates a disposable database, upgrades stale status metadata without changing payloads, ETags or update times, and drains pages while visited runs are updated and deleted. Its test connection therefore needs permission to create and drop that disposable database; the default offline lane skips it when `AGENTSTRATION_TEST_POSTGRES` is absent.

Management API retains real HTTP, MCP transport, hosted provisioning and AWP execution tests. Eleven service-only cases instead use `ManagementServiceFixture`: the production application registrations with hosted services disabled, private non-pooled SQLite stores and deterministic bootstrap. Five Storage execution/provisioning cases use a module-owned preparation helper in Management Storage, alongside the existing content/persistence tests. Each test creates its own provider and private non-pooled SQLite databases, without an ASP.NET Core server, background scheduler or Worker, and disposes only its own provider/files. The tests retain real persistence, scope authorization, provisioning and the real artifact backend; all sixteen cases remain in the required Integration and coverage inventories. No host, mutable database or cross-project source compilation is shared.

`SecurityApiTests.Factory` defaults to the existing API-only composition. Tests rendering login/bootstrap/logout, account/PAT/profile, organization or audit pages explicitly request `fullHost: true` and keep their cookie/antiforgery checks. The role/PAT matrix asserts exact statuses and endpoint-specific Problem Details or response properties. Artifact leases are successfully read before expiry, denied exactly at the controlled deadline and denied independently after revocation, without wall-clock sleeps.

Set `AGENTSTRATION_TEST_HOST_METRICS` to a private output directory to collect one JSONL record per completed Management API/Security host. CI includes these files with hosted diagnostics. Records contain startup duration (the factory's `CreateHost` call), active duration (ready until stopping), shutdown-signal duration (stopping until stopped), process peak memory, runtime and OS. The shutdown signal excludes subsequent provider/file disposal; the complete module duration includes test execution and disposal. No requests, credentials or resource contents are retained. Service fixtures do not emit HTTP-host records. Keep the existing one-worker and memory limits when comparing runs; separate host-count reduction from relocation of already host-free tests.

The local comparison for #981 used Debian 13 x64, SDK 10.0.300, test runtime .NET 10.0.8, one class worker and one module at a time. The baseline is `cdb9999` with the same opt-in instrumentation before fixture changes. The candidate preserves all 215 logical test names; 24 deliberately change test assembly when moved to Fast. No concurrent build or functional suite ran during either measurement.

| Module | Tests before → after | HTTP hosts before → after | Module duration before → after | Peak working set before → after |
| --- | ---: | ---: | ---: | ---: |
| Management API | 141 → 127 | 116 → 105 | 380.656 → 358.062 s | 2471.7 → 2329.0 MiB |
| Management Security | 74 → 64 | 37 → 37 | 148.336 → 143.611 s | 1516.2 → 1298.4 MiB |

API host startup summed to 262.246 → 234.186 s; Security startup summed to 62.068 → 59.402 s. These are single-run observations, not a speed guarantee. The diagnostic wrapper's runtime field describes PowerShell; the host records identify the actual test runtime. Full disposal is included in module elapsed time but is not isolated by the host shutdown signal. Both modules remain above their warning thresholds and below unchanged failure limits. Pure-test relocation removes no host starts by itself.

Negative controls deliberately changed an authorized Model Provider operation to return an unexpected 404, and disabled valid Artifact lease recognition. The matrix and pre-expiry read each failed, then passed after restoring the source and rebuilding. Neither mutation is part of the change.

## Structured document provider lane

The default deterministic suites run the memory-backed structured-document cases.
Set `AGENTSTRATION_TEST_ASC_POSTGRES` to an explicitly disposable local database to
run matching PostgreSQL cases; never target production content. The
`structured-documents.yml` workflow runs contracts plus V2/V3 against PostgreSQL 17.
See [Structured documents](../reference/structured-documents.md) for commands and
known bounded semantics. The separate reusable browser journey #1158 must wait
for explicit maintainer UX approval and implementation merge.

The AppHost uses the official Aspire CLI bundle 17.0.2. Install
that version and put `aspire` on PATH before building the complete solution. Linux
x64 CI uses `scripts/ci/install-aspire-cli-linux.sh` with a pinned archive SHA-512;
Windows/macOS installations can use the same version's official release asset.
The Web executable and isolated protocol tests do not require the AppHost to run.
