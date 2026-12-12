# Routing the 470 host-free backend candidates

All 470 historical MSTest cases passed on the baseline and again at their final destination. Fast now runs **153 backend unit tests, 304 backend component tests and four server UX cases** from this group. **Nine cases stay in Integration**. All 470 had already run without a host start on the baseline. This migration changes ownership and the feedback suite that executes them. It removes zero observed host starts from this group. [Per-case CSV with both test locations and the behavior checked](./backend-host-free-cases.csv)

## Results by original project

The earlier audit had provisionally labeled 153 cases as unit tests and 317 as components. This table uses the dependencies checked during reassignment. Each parameterized case counts once. The UX column contains four checks of the HTML served during startup. The remaining columns describe backend behavior.

| Source project on `496f9cc0` | Cases | Unit | Component | Server UX | Integration |
| --- | ---: | ---: | ---: | ---: | ---: |
| `Agentstration.Api.Artifacts.Tests` | 1 | 1 | 0 | 0 | 0 |
| `Agentstration.Api.DataSources.Tests` | 3 | 3 | 0 | 0 | 0 |
| `Agentstration.Api.Execution.Tests` | 8 | 8 | 0 | 0 | 0 |
| `Agentstration.Api.Flows.Tests` | 36 | 18 | 18 | 0 | 0 |
| `Agentstration.Api.Resources.Tests` | 34 | 8 | 26 | 0 | 0 |
| `Agentstration.Api.Tests` | 3 | 0 | 3 | 0 | 0 |
| `Agentstration.Extensions.Crawl4AI.Tests` | 2 | 2 | 0 | 0 | 0 |
| `Agentstration.Extensions.Foundry.Tests` | 24 | 2 | 22 | 0 | 0 |
| `Agentstration.Extensions.Git.Tests` | 1 | 1 | 0 | 0 | 0 |
| `Agentstration.Extensions.LlamaCpp.Tests` | 5 | 0 | 5 | 0 | 0 |
| `Agentstration.Extensions.LocalAI.Tests` | 8 | 1 | 7 | 0 | 0 |
| `Agentstration.Extensions.Ollama.Tests` | 2 | 0 | 2 | 0 | 0 |
| `Agentstration.Extensions.OpenApi.Tests` | 40 | 5 | 35 | 0 | 0 |
| `Agentstration.Extensions.PostgreSql.Tests` | 10 | 9 | 1 | 0 | 0 |
| `Agentstration.Http.Diagnostics.Integration.Tests` | 1 | 0 | 0 | 0 | 1 |
| `Agentstration.Management.Aep.Automatic.Tests` | 5 | 5 | 0 | 0 | 0 |
| `Agentstration.Management.Api.Tests` | 7 | 3 | 3 | 0 | 1 |
| `Agentstration.Management.Bootstrap.Startup.Tests` | 11 | 0 | 11 | 0 | 0 |
| `Agentstration.Management.Bootstrap.Tests` | 1 | 1 | 0 | 0 | 0 |
| `Agentstration.Management.Models.Api.Tests` | 1 | 1 | 0 | 0 | 0 |
| `Agentstration.Management.Security.Tests` | 3 | 3 | 0 | 0 | 0 |
| `Agentstration.Management.Sources.Tests` | 14 | 0 | 13 | 0 | 1 |
| `Agentstration.Management.Storage.Tests` | 10 | 10 | 0 | 0 | 0 |
| `Agentstration.ModelProviders.Tests` | 35 | 19 | 16 | 0 | 0 |
| `Agentstration.ResourcePlanning.Tests` | 3 | 3 | 0 | 0 | 0 |
| `Agentstration.Runtime.Tests` | 148 | 24 | 121 | 0 | 3 |
| `Agentstration.Web.Tests` | 54 | 26 | 21 | 4 | 3 |
| **Total** | **470** | **153** | **304** | **4** | **9** |

## What stays in Integration

The startup probe observes successful application starts. Configuration binding, database engines, DNS, a cancelled host start and the behavior of a registered container can all be exercised without that event. Here are the nine cases whose guarantee uses a real boundary.

| Case | Observable boundary |
| --- | --- |
| `AppHostDefaultsDisableEveryCategory` | Reads the actual deployed AppHost appsettings.json and binds diagnostic options; verifies disabled categories in deployable configuration. |
| `ToolRejectsUnknownArgumentsAndReportsUnavailableCatalog` | Real AssistantDocumentationCatalog reads Directory.Exists against a missing root and the MCP tool reports unavailable. This test also checks the unknown-argument diagnostic. |
| `ConnectionTimeDnsPolicyReportsDeniedInternalHost` | Real SocketsHttpHandler ConnectCallback calls the OS DNS resolver for localhost and rejects the resolved address before opening a socket. |
| `EnrollmentWaitsForAuthorityStartupAndStopsOnCancellation` | The real BackgroundService starts, retries enrollment against a handler, probes its credential-file path and stops on cancellation. |
| `FactoryClientPreservesAwpSignaturesWithHttpDiagnosticsEnabled` | The host builds real diagnostics and named HttpClientFactory registrations before the signed request reaches its handler. |
| `DependencyInjectionComposesLocallyRegisteredHooks` | The test builds and resolves a ServiceProvider with locally registered hooks, then invokes the composed pipeline. |
| `CancellationDuringBootstrapDoesNotPublishApplicationStarted` | Builds a Generic Host, starts it with cancellation and verifies its application lifetime never announces successful startup. |
| `ExternalTicketsUseTheSameAdmissionPolicyBeforeSessionIssuance (False)` | Builds the actual OIDC post-configuration service pipeline and invokes the registered ticket callback for both policy outcomes. |
| `ExternalTicketsUseTheSameAdmissionPolicyBeforeSessionIssuance (True)` | Builds the actual OIDC post-configuration service pipeline and invokes the registered ticket callback for both policy outcomes. |

## Where the moved behavior runs

- **Runtime and AWP.** The real orchestration, execution adapters and model/tool mapping run against controllable ports. Real SQLite reconstruction, worker enrollment and service registration stay in the integration assembly. The move also exposed one case outside this 470-case cohort. `MafToolAdapterHasNoProviderEscapeHatchAndAlwaysUsesPipeline` exercises two real adapter invocations, their stable tool-call ID, distinct invocation IDs and the absence of an escape hatch on the tool interface. It runs once in Runtime Fast with both structural assertions intact. This resolves one of the twelve separate architecture review decisions.

- **Models and autonomous extensions.** The family `.Tests` and `.Integration.Tests` projects are registered in separate functional lanes. The existing catalogue filters apply to both through a family solution. For Foundry, controlled transport errors are exercised offline and a separate integration case checks the actual configured deadline. The optional live Foundry, LocalAI and llama.cpp cases keep their opt-in requirements. PostgreSQL queries and JSONB conformance retain their real database profile.

- **Sources and Work.** Registry scheduling uses the production scheduler with a controlled `TimeProvider`. The test waits for transport entry, advances the scheduled deadline and checks the public error and recorded duration. Source ownership, manifests, flow graphs and work-state rules run without setting up a REST endpoint or a database. Hosted authorization and restart-through-SQLite remain in Integration.

- **Web, MCP and UX.** The waiting page has an independently runnable `Agentstration.Web.Ux.Tests` project, tagged `ServerUx` and `Component`. Backend startup and admission have a separate Hosting project. For MCP discovery, Moq controls the existing secret and resource-store ports. A local handler returns HTTP 401 so the real resolver and client produce the failure. The server integration still checks that actual paired credentials reach the peer. [MCP example](https://github.com/gbaudrit/agentstration/blob/7f98e63d1e2ccbcfd36d5468d96846f32ec71c1d/tests/Agentstration.Tools.Mcp.Tests/McpToolCatalogTests.cs#L49)

The product changes are limited to friend assembly declarations for the relocated tests in the Web and MAF worker projects. The test projects reuse the repository's existing packages. The MCP tests use a fresh Moq double for each persistence or secret port they need. The test of a 401 response exercises the real discovery client with a local HTTP handler.

## Conservation and validation

The starting revision was `496f9cc026e88d4d7775fd4497d5f9dc905b84a3`. The input is the original 480 reassignment candidates, less one Utilities case and nine AWP executor cases already moved. We executed the 470 selected display names in the 27 original Release assemblies, with TRX reporting and a .NET hosting diagnostic listener. We repeated the checks in the 31 destination assemblies, including a sandboxed run of all 461 Fast cases without network permission or database configuration. All 470 original names and data-row arguments passed in both runs. The CSV includes the original audit identifier and the baseline and final TRX identifiers, which can change with the assembly or class.

We independently compared the **entire discovery inventory of the 27 source projects** to the resulting 54 source and destination projects. All **1,571 original names and parameter sets**, including the other 1,101 outside the requested list, occurred at their expected owner. Five homonymous display names were matched within their project families. Of the 476 additional cases discovered in the broader target set, 475 already existed outside these 27 projects and one is the extracted real Foundry deadline check.

The Fast lane gained 462 cases in total, including the additional Runtime adapter check. The new Fast minimum of **4,144** accounts for all 3,683 previously passing Fast cases plus the 461 reassigned here. The five hosted module minimums below are the ones where the old minimum exceeded the remaining discovery count. The remaining hosted minimums and memory thresholds keep their existing values. The dedicated real PostgreSQL job requires all 46 cases across both family projects.

| CI module | Previous minimum | Current minimum |
| --- | ---: | ---: |
| Api.Resources | 111 | 79 |
| Api.Artifacts | 39 | 38 |
| Management.Models.Api | 40 | 39 |
| Management.Bootstrap.Startup | 27 | 22 |
| Management.Aep.Automatic | 11 | 6 |

**Release validation**

| Whole local lane | Baseline | After |
| --- | ---: | ---: |
| Fast, four modules in parallel | 3,683 passed in 49s 224ms | 4,145 passed in 53s 364ms |
| Integration, two modules in parallel | 1,717 passed, 50 skipped in 12m 23s 746ms | 1,256 passed, 50 skipped in 12m 14s 109ms |

The table uses consecutive full-suite runs on Debian 13. Integration ran first, then Fast. Both ran after the build, formatting and database-profile checks completed. A separate successful Integration run concurrent with the build and other checks took 16m 52s 366ms. These wall-clock observations include process startup and all other test families. The 470 selected cases already started zero hosts before reassignment. No new line-coverage percentage was collected. The 470 targeted cases passed with their recorded categories. The 461 Fast cases built and started zero hosts.

All 40 PostgreSQL variants skipped by default passed with PostgreSQL 17.12. This included the hosted DataSources profiles, JSONB provider, RSS and Web persistence. The 10 remaining optional cases require live model endpoints. The Release build completed without errors or warnings. The scoped image catalogue tests and the CI classification and coverage-inventory checks also passed.

## Reproduce

Use the repository-pinned .NET SDK 10.0.300 and a Release build. Run the server UX module on its own or execute the entire Fast lane. The PostgreSQL family command runs the complete family. Set `AGENTSTRATION_TEST_ASC_POSTGRES` to a disposable database for the optional relational cases.

```bash
dotnet build Agentstration.slnx -c Release
dotnet test --project tests/Agentstration.Web.Ux.Tests -c Release --no-build --minimum-expected-tests 4
dotnet test --solution Agentstration.Tests.Fast.slnx -c Release --no-build --minimum-expected-tests 4144 --max-parallel-test-modules 4
dotnet test --solution Agentstration.Tests.Integration.slnx -c Release --no-build --minimum-expected-tests 954 --max-parallel-test-modules 2
dotnet test --solution tests/Agentstration.Extensions.PostgreSql.slnx -c Release --no-build --minimum-expected-tests 46
```

## Remaining review

The 470 host-free candidates are accounted for. The historical review now has **555 potential integration splits and 11 architecture decisions** (566 total). A case on the split list still needs an assessment of what its real boundary guarantees. [Migration plan](plan-transformation-tests-integration.md)
