# Review of the 555 remaining backend integration candidates

All **555 historical cases** were found in the Integration lane on `3e769301`. They cover **474 test methods in 33 projects** and represent **42.5% of the 1,306 cases discovered in the full Integration lane**. One parameterized data row counts as one case. [Per-case inventory and evidence](./backend-integration-review-555.csv)

The seven cases resolved in the protected provider and Utilities batches and the 24 split candidates addressed in the subsequent 50-case wave account for the difference between the earlier 586 and these 555. The completed 470-case host-free routing and the 11 remaining architecture decisions are tracked separately. [Migration plan](plan-transformation-tests-integration.md) · [Host-free routing](backend-host-free-routing.md)

The ASC batch and subsequent Sources migration resolve 22 of these decisions. The historical queue now contains **533 split candidates**, including **21 priority cases** from the original list of 43. The project and per-case tables record the baseline snapshot. [ASC batch results](#asc-batch-malformed-mcp-replies-and-utf-8) · [Detailed review of the remaining 23 priorities](backend-integration-priorities-23.md)

## Proposed disposition

| Disposition | Cases | What to verify before changing the test |
| --- | ---: | --- |
| Extract first | 43 | The case exposes a specific decision, diagnostic or normalization that a Fast test can exercise. Add the lower-level evidence and identify a real boundary witness. |
| Compare parameter variants | 18 | Inspect each row for distinct transport, provider, scope or storage behavior. Consolidate only shared setup or repeated evidence. |
| Keep as an integration witness | 89 | A technical contract dominates the scenario. It needs the current integration evidence even if it later gains complementary Fast cases. |
| Inspect the fixture before splitting | 405 | The initial audit suggests a possible rule. Trace the fixture, current assertions and existing Fast coverage before choosing a destination. |

The first group has 40 component proposals, 1 unit proposal and 2 proposals involving both. They count historical cases reviewed. The replacement count and host savings depend on the retained witnesses. The inventory includes per-case historical assertions and actions, cited current source, and the integration guarantee to preserve. Suggestions in the fourth group retain their historical audit wording where the exact split still needs a source review.

## Host and execution evidence

The historical audit reported 215 cases with zero successful host starts, 331 with one and 9 with two. That is 349 host starts across 340 cases. The counts include protocol and provider hosts. A real SQLite store, OS file semantics, registered services or an attempted startup can be exercised without a successful host start.

The current Release replay passed **547/555** with the default profile and skipped **8** database-dependent cases. The disposable PostgreSQL 17.12 replay passed **8/8** of those. The default profile recorded **349 successful starts** across **340 cases** and **350 host builds**. See the CSV for the individual outcomes, host names and timings.

The largest cumulative default-profile TRX durations for passing cases were as follows.

| Project | Sum of case durations | Starts including skips |
| --- | ---: | ---: |
| `Agentstration.Api.DataSources.Tests` | 157.5 s | 60 |
| `Agentstration.Management.Api.Tests` | 83.1 s | 50 |
| `Agentstration.Api.Resources.Tests` | 47.5 s | 23 |
| `Agentstration.Management.Models.Api.Tests` | 41.7 s | 20 |
| `Agentstration.Api.Tests` | 41.1 s | 21 |
| `Agentstration.Management.Bootstrap.Plans.Tests` | 32.6 s | 14 |

Durations are per-case TRX values from the default, instrumented profile. The historical and current runs include different background workloads. These durations can rank a candidate within the audit. They provide no estimate of migration savings or future CI duration. A run that skips a PostgreSQL case may already have started the product host.

## Review by project

Project names below omit the common `Agentstration.` prefix and final `.Tests` suffix. **Starts** counts historical starts. **First**, **Compare**, **Keep** and **Trace** correspond to the four dispositions above.

| Current project | Cases | Starts | First | Compare | Keep | Trace | Review direction |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| `Api.Flows` | 63 | 10 | 10 | 4 | 2 | 47 | Start with graph composition diagnostics, literal budgets and undeclared output contracts. Preserve route scope and namespaces, query count, revision conflicts and persisted run state. |
| `Management.Api` | 54 | 50 | 0 | 0 | 0 | 54 | Review by resource contract. Exact namespace and ownership, ETags, Problem Details, Use grants and storage mappings need hosted witnesses. Move reusable validation branches where the owning service can be called directly. |
| `Api.DataSources` | 53 | 60 | 3 | 3 | 1 | 46 | Separate schema and preview guards from the orchestrator. Preserve worker dispatch, durable snapshots and historical query continuation. |
| `Api.Resources` | 43 | 23 | 2 | 2 | 3 | 36 | Start with source-binding validation and import diagnostics. Keep exact resource identity, link traversal protection, ETags and stored rollback or replay. |
| `Management.Storage` | 35 | 0 | 2 | 0 | 22 | 11 | Keep schema startup, native link checks and scoped SQL. Extract trigger target and credential-reference rules before considering other methods. |
| `Asc.Integration` | 33 | 33 | 20 | 0 | 4 | 9 | Start with controlled MCP peer replies and UTF-8 transfer limits. Keep real discovery, transport, transfers and idempotency witnesses. |
| `ModelProviders.Integration` | 26 | 22 | 2 | 4 | 5 | 15 | Move option rejection and mapping matrices behind the real clients, using handlers. Keep the actual streaming deadline, both-hop cancellation, and Worker-to-Ollama wiring. |
| `Api.Execution` | 22 | 9 | 2 | 2 | 2 | 16 | Start with rejection before queueing or run creation. Preserve scope-keyed storage and actual AWP routing. Compare shared-profile artifact modes against the existing worker component tests. |
| `Api` | 22 | 21 | 2 | 0 | 5 | 15 | Keep actual route and authentication registrations. Evaluate transport-independent selection and diagnostic parsing using production logic and controlled boundaries. |
| `Management.Models.Api` | 20 | 20 | 0 | 3 | 0 | 17 | Separate compatibility and option checks from provider discovery. Preserve exact model selection and replay in the staged Bootstrap scenarios and keep actual endpoint and grant wiring. |
| `Management.Security` | 20 | 10 | 0 | 0 | 2 | 18 | Keep real enforcement over HTTP, MCP and SignalR. Extract eligibility and expiry decisions if a component can preserve exact scope and denial semantics. |
| `Runtime.Integration` | 20 | 0 | 0 | 0 | 6 | 14 | Extract deterministic payload and lease decisions from the real service where possible. Keep multi-writer, persisted heartbeat, terminal race, scope and audit deletion guarantees on SQLite. |
| `Management.Bootstrap.Plans` | 14 | 14 | 0 | 0 | 0 | 14 | Exercise plan compilation and state transitions directly where possible. Keep replay, cross-resource integration and persisted application progress. |
| `Web` | 14 | 8 | 0 | 0 | 14 | 0 | Keep actual startup notifications, listen-host filtering, endpoint registration and DI graph validation in Integration. |
| `Extensions.Crawl4AI.Integration` | 12 | 2 | 0 | 0 | 0 | 12 | Separate crawl traversal and corpus limits with a controlled HTTP handler. Preserve actual extension discovery and destination enforcement appropriate to the existing fixtures. |
| `Extensions.PostgreSql.Integration` | 12 | 12 | 0 | 0 | 6 | 6 | Selected rows largely use the memory profile of a real MCP server. Compare paired PostgreSQL rows outside the candidate list before consolidating the memory checks. Keep query translation and atomicity on the real engine. |
| `Management.Bootstrap` | 12 | 3 | 0 | 0 | 0 | 12 | Separate validation of resources and definitions from persistent plans and runtime startup. Keep resource handler composition and write-time precedence. |
| `Management.Aep` | 11 | 10 | 0 | 0 | 4 | 7 | Keep authenticated pairing and concurrent claim uniqueness. Look for decision matrices for deadline, policy and contribution visibility. |
| `ResourcePlanning.Integration` | 11 | 0 | 0 | 0 | 2 | 9 | Exercise plan calculations with existing ports. Keep SQLite reload, stale writes and retry after partial durable application. |
| `Api.Artifacts` | 10 | 10 | 0 | 0 | 0 | 10 | Separate artifact policy and mapping variations from real stream/write and scoped route behavior. |
| `Extensions.OpenDal` | 8 | 3 | 0 | 0 | 3 | 5 | Keep native filesystem and symlink protection, streamed buffer guarantees and MCP contracts. Investigate validation before native I/O. |
| `Management.Bootstrap.Startup` | 7 | 5 | 0 | 0 | 0 | 7 | Keep expiry takeover/fencing with persistence and real startup order. Look for pure validation of initializer kinds and references. |
| `Extensions.OpenApi.Integration` | 6 | 6 | 0 | 0 | 1 | 5 | Keep real protected grant exchange and manifest/selector contracts. Extract rejection and ceilings in the real operation validator or adapter where appropriate. |
| `Api.DataSources.Rss` | 5 | 4 | 0 | 0 | 0 | 5 | Keep the shipped profile from RSS to materialized records. Compare exact assertions with existing Fast tests of mapping or profile validation. |
| `Extensions.Git.Integration` | 4 | 1 | 0 | 0 | 1 | 3 | Keep the Git process and archive boundaries. Evaluate independent size accounting and cancellation decisions separately. |
| `Extensions.Utilities.Integration` | 4 | 4 | 0 | 0 | 2 | 2 | Keep catalogue/manifests and wire-visible error or schema data. Compare parser cases with the Fast Utilities tests already present. |
| `Management.Bootstrap.Progress` | 4 | 4 | 0 | 0 | 0 | 4 | Keep readback in application history. Look for table-driven classification of invalid resource details and selection rules. |
| `Application` | 3 | 0 | 0 | 0 | 0 | 3 | Check whether store semantics or only the requested projection explain the fixture. Preserve SQLite where a second execution reads persisted state. |
| `Extensions.Ollama.Integration` | 2 | 2 | 0 | 0 | 1 | 1 | Preserve the actual streaming deadline and hosted manifest. Review mapping and option errors at the client boundary. |
| `Management.Sources` | 2 | 0 | 0 | 0 | 1 | 1 | Preserve atomic file replacement and persisted revision snapshots. |
| `Extensions.Foundry.Integration` | 1 | 1 | 0 | 0 | 1 | 0 | Keep the actual manifest and route composition. |
| `Management.Aep.Automatic` | 1 | 1 | 0 | 0 | 0 | 1 | Check the policy resolution separately while keeping one real startup/bootstrap registration witness. |
| `Management.Bootstrap.Scenarios` | 1 | 1 | 0 | 0 | 1 | 0 | Keep the offline documentation acquisition, publication and retrieval journey. Compare constituent rule coverage before shortening the scenario. |

## Suggested implementation order

1. **ASC client and Unicode — 20 cases.** The 17 malformed-peer variants exercise the production client through a host whose responses the test edits. A controlled MCP peer can provide the exact malformed description, digest, offset, target or receipt. The other three priority variants exercise text boundaries. Keep a working handshake, complete transfer, and wire rejection witnesses. [Malformed-peer cases](https://github.com/gbaudrit/agentstration/blob/3e769301ac6262ecbcff5062d7e44161cbfb27bc/asc/tests/Agentstration.Asc.Integration.Tests/AscMalformedPeerTests.cs#L29)
2. **Flow composition and DataSources — 13 cases.** Start with literal budgets, contract compatibility, scope validation and schema rejection before physical access. Preserve the exact error code and absence of created resources, drafts or storage calls when those are the claims. Keep current route and binding witnesses. [Flow composition](https://github.com/gbaudrit/agentstration/blob/3e769301ac6262ecbcff5062d7e44161cbfb27bc/tests/Agentstration.Api.Flows.Tests/FlowCompositionTests.cs#L81) · [Schema before storage](https://github.com/gbaudrit/agentstration/blob/3e769301ac6262ecbcff5062d7e44161cbfb27bc/tests/Agentstration.Api.DataSources.Tests/SchemaCollectionBindingTests.cs#L75)
3. **Targeted guards in other families — 10 cases.** Cover model-option rejection, selectors for API authentication, work admission, audit filter parsing and exact source/trigger validation. Use the existing ports to record a rejected effect. Use Moq for repository, queue, provider or grant dependencies when their observable response or absence matters. Keep real validation and mapping. [Work admission](https://github.com/gbaudrit/agentstration/blob/3e769301ac6262ecbcff5062d7e44161cbfb27bc/tests/Agentstration.Api.Execution.Tests/WorkPlaneTests.cs#L949) · [Audit filter](https://github.com/gbaudrit/agentstration/blob/3e769301ac6262ecbcff5062d7e44161cbfb27bc/tests/Agentstration.Api.Tests/ToolGovernanceAuditEndpointTests.cs#L59)

Review the 18 grouped cases alongside those batches if they exercise the same service. For concurrent worker claims, scoped persistence and actual app composition, review Fast opportunities separately from the retained integration witnesses. [SQLite worker claim](https://github.com/gbaudrit/agentstration/blob/3e769301ac6262ecbcff5062d7e44161cbfb27bc/tests/Agentstration.Runtime.Integration.Tests/RuntimeWorkerAssignmentTests.cs#L44) · [Application registration](https://github.com/gbaudrit/agentstration/blob/3e769301ac6262ecbcff5062d7e44161cbfb27bc/tests/Agentstration.Web.Tests/StandaloneRegistrationContractTests.cs#L40)

## Reproduction and limits

Discovery used the prebuilt Release assemblies and the repository-pinned .NET SDK 10.0.300 on Debian 13. For the replay, select the distinct methods listed in each project using MSTest `FullyQualifiedName` filters. Match the discovered and recorded cases by project, method and exact displayed data row, since a method filter can select additional variants. The host startup hook subscribes to `Microsoft.Extensions.Hosting.HostBuilt` and the `IHostApplicationLifetime.ApplicationStarted` callback. Its events are attributed to the enclosing TRX interval. Two module processes ran concurrently. Database-dependent replays use `AGENTSTRATION_TEST_ASC_POSTGRES` pointed at a disposable database.

```bash
dotnet build Agentstration.slnx -c Release
dotnet asc/tests/Agentstration.Asc.Integration.Tests/bin/Release/net10.0/Agentstration.Asc.Integration.Tests.dll --list-tests --progress off
dotnet asc/tests/Agentstration.Asc.Integration.Tests/bin/Release/net10.0/Agentstration.Asc.Integration.Tests.dll --filter 'FullyQualifiedName~ClientRefusesIncompatibleOrMalformedPeerDescriptions|FullyQualifiedName~CorruptTransferEvidenceCannotBecomeAValidResult' --report-trx --minimum-expected-tests 17 --progress off
```

This is a triage of the current inventory. Coverage equivalence requires running the new assertions and the retained real boundary witnesses before simplifying existing cases. Existing family project ownership, coverage routing and CI minima apply to any subsequent migration. [Repository test guidance](testing.md#family-test-project-naming)

## ASC batch — Malformed MCP replies and UTF-8

All 20 cases now run in `Agentstration.Asc.Tests`. The real ASC client, ASC server and MCP SDK exchange messages over two in-memory pipes. The existing memory storage provider supplies a separate store per case. A fixed clock gives the transfer a stable deadline. The peer sends the real production reply and changes only the field required by the scenario. The two retained cases traverse the authenticated HTTP endpoint. [Fast cases](https://github.com/gbaudrit/agentstration/blob/dc6f4fc63de1accec331f0922493c91a7983a0f9/asc/tests/Agentstration.Asc.Tests/AscMalformedPeerTests.cs) · [HTTP receipt](https://github.com/gbaudrit/agentstration/blob/dc6f4fc63de1accec331f0922493c91a7983a0f9/asc/tests/Agentstration.Asc.Integration.Tests/AscMalformedReplyHttpTests.cs) · [HTTP UTF-8](https://github.com/gbaudrit/agentstration/blob/dc6f4fc63de1accec331f0922493c91a7983a0f9/asc/tests/Agentstration.Asc.Integration.Tests/AscLargeTransferTests.cs#L42)

| Original scenarios | Cases | Fast evidence | HTTP integration evidence |
| --- | ---: | --- | --- |
| Unsupported version, schema mismatch and missing mapping | 3 | Same exact ASC codes for each incompatibility | The existing catalogue and blob round-trip tests negotiate the real MCP connection and discover its mappings. |
| Missing data, wrong type, extra field, unsupported retention, wrong request ID, mis-cased request ID, null transfer capabilities and contradictory envelope | 8 | Same ASC code for each change to the production description | Normal authenticated discovery continues through the HTTP endpoint. |
| Wrong read digest, offset or final flag, wrong write digest or target, missing write receipt | 6 | All six variants throw `invalid_result`. For read failures, a successful write supplies the actual object reference. | `McpHttpClientRejectsCorruptWriteReceipt` checks that the real endpoint carries the corrupted target through to the client, which rejects it. The existing blob round trip verifies a valid receipt and exact bytes. |
| Range begins or ends inside a two-byte character and raw invalid UTF-8 | 3 | Both original `éx` slices and the original `0xFF` payload return `invalid_text`. | `McpTextReadMapsInvalidUtf8ToInvalidText` checks that the actual HTTP/MCP endpoint carries the server diagnostic to the client. |

| Selected profile | Cases | Host starts | Median wall time |
| --- | ---: | ---: | ---: |
| Original Integration selection | 20 | 20 | 1.199 s |
| Fast selection | 20 | 0 | 0.834 s |
| Fast and retained HTTP selections, two processes | 22 | 2 | 1.544 s |

The Fast selection returns a verdict about 30% sooner. Running Fast and the HTTP witnesses sequentially takes about 29% longer for this small selection and starts 18 fewer hosts. The measurement used prebuilt Release binaries, one instrumented TRX run per selection and four uninstrumented wall-clock repetitions. It includes process startup and excludes compilation. Full ASC assemblies passed **30 Fast and 24 Integration cases**. The Fast assembly also passed with four MSTest workers at method level. The change uses the existing memory provider and standard .NET streams and introduces no dependency.

Three private diagnostic mutations checked the error assertions. Changing the unsupported ASC response version code failed its single case. Changing the malformed UTF-8 diagnostic failed the leading broken range and the invalid raw byte case. Changing the incomplete-character diagnostic failed the trailing broken range case. The other 56 executions passed across the three mutated runs. The branch and the verified assemblies used the original production sources.

To reproduce the targeted selections after a Release build:

```bash
dotnet asc/tests/Agentstration.Asc.Tests/bin/Release/net10.0/Agentstration.Asc.Tests.dll --filter 'FullyQualifiedName~AscMalformedPeerTests' --minimum-expected-tests 20 --progress off
dotnet asc/tests/Agentstration.Asc.Integration.Tests/bin/Release/net10.0/Agentstration.Asc.Integration.Tests.dll --filter 'FullyQualifiedName~McpHttpClientRejectsCorruptWriteReceipt|FullyQualifiedName~McpTextReadMapsInvalidUtf8ToInvalidText' --minimum-expected-tests 2 --progress off
```
