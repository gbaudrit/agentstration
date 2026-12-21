# AEP extension test isolation

Autonomous extensions own their fast and integration tests. A split family uses `Agentstration.Extensions.<Family>.Tests` for direct, offline behavior and `Agentstration.Extensions.<Family>.Integration.Tests` for hosted, persistence, packaging or live-provider contracts. The family solution runs both. Each project builds its own extension and its SDK dependencies.

## Original ownership inventory

The audit baseline is main `22f0cb2e`. Namespaces, test names, assertions and live
provider opt-in guards are preserved when sources move.

The Utilities follow-up starts from main `d12f7c23` after
[PR #1432](https://github.com/gbaudrit/agentstration/pull/1432). Its existing API
tests are consumer scenarios, so it adds native extension contracts rather than
moving those scenarios across their product boundary.

| Extension | Previous tests | Destination and dependencies |
| --- | --- | --- |
| Foundry | `ModelProviders.Tests/Foundry{Provider,Chat,Streaming,Live}Tests.cs` | `Extensions.Foundry.Tests`; Foundry, AEP abstractions/server, HTTP host testing |
| LocalAI | `ModelProviders.Tests/LocalAi{Provider,Integration}Tests.cs` | `Extensions.LocalAI.Tests`; LocalAI, AEP abstractions/server; private fake HTTP handlers |
| LlamaCpp | `ModelProviders.Tests/LlamaCpp{Provider,Integration}Tests.cs` | `Extensions.LlamaCpp.Tests`; LlamaCpp, AEP abstractions/server; private fake HTTP handlers |
| Ollama | Mapping in `ModelProviders.Tests/AepVerticalTests` and native streaming deadline in `InferenceTimeoutTests` | `Extensions.Ollama.Tests`; Ollama, AEP abstractions/server, OllamaSharp, `IChatClient` and HTTP host testing; capturing client moves with its sole consumer |
| Git | `SourceProviders.Git.Tests/GitSourceProviderTests.cs` | `Extensions.Git.Tests`; Git, AEP abstractions/server/client, HTTP host testing; existing private temporary repository fixture |
| OpenApi | `Extensions.OpenApi.Tests` | Existing project retained; OpenApi, AEP, Schemas, HTTP host testing |
| OpenDal | `Extensions.OpenDal.Tests` | Existing project retained; OpenDal, ASC client, HTTP host testing and native OpenDAL operators |
| PostgreSql | `Extensions.PostgreSql.Tests` | Existing project retained; PostgreSql, ASC structured-document sample, JSON fixtures and HTTP host testing |
| Crawl4AI | `Extensions.Crawl4AI.Tests` | Existing project retained; Crawl4AI, AEP, HTTP host testing |
| Utilities | `Api.Tests/McpToolCatalogTests.cs` (product consumer) | `Extensions.Utilities.Tests` tests the real tools directly. `Extensions.Utilities.Integration.Tests` tests the MCP and AEP endpoints and packaged host configuration. |

`ModelProviders.Tests` retains the consumer resolver, Value/Secret Binding,
diagnostics, protocol scenarios, two-hop inference deadlines and Worker/MAF
reasoning/knowledge propagation. These tests verify product or cross-module
behavior even when their names mention Ollama. Its Ollama reference remains
necessary, including the fake-provider AEP host rooted in the Ollama executable.
The Foundry, LocalAI and LlamaCpp project references are removed.

Architecture dependency checks, API Storage/Artifact scenarios, Management AEP
enrollment, automatic enrollment, Bootstrap and Connected Service scenarios stay
in their original families. Their extension references are intentional consumer
or composition boundaries, not extension-unit-test ownership.

No fixture library is introduced. Local fixtures move with their tests. The
existing Ollama deadline host/handler/stream fixture is extracted unchanged to
`tests/OllamaInferenceTestFixture.cs` and compiled by the dedicated and product
two-hop test projects; it contains no tests or product-module dependencies.
Existing shared product enrollment/API fixtures keep their boundaries. Extension
projects themselves depend on AEP/ASC and provider packages, not other extension
executables. The dedicated-test dependency contract traverses project references
to prevent that coupling from returning indirectly.

## Lanes and coverage

Each split extension family uses its `.Tests` project in Fast and its `.Integration.Tests` project in Integration. The two coverage shards partition the Integration projects. Fast runs once in the coverage profile. [Host-free case routing](backend-host-free-routing.md)

The original Utilities isolation added one project to the root solution, Integration and Coverage B.
Fast and Coverage A retained their inventories. Discovery grew from 5,026 to 5,041
cases (Fast 3,278 unchanged; Integration 1,748 to 1,763); coverage expects 54
logical module reports instead of 53. The 15 additions cover AEP identity and
contribution mappings, the MCP catalogue, SHA-256 known-vector/JSON/uppercase
results with and without dry-run, invariant casing, MCP error propagation, and
schema definition/instance validation. All 44 API cases, including the 13 product
MCP scenarios, retain their sources and assertions. No API project reference is
removed: those scenarios still need the Utilities host. No fixture library or
cross-project test source is added.

Live Foundry, LocalAI, LlamaCpp and PostgreSQL tests retain their existing
environment-variable prerequisites and report inconclusive in offline runs. They
do not require network access, a model, Azure or PostgreSQL by default.

After the Utilities split, the root solution contains both family test projects.
Fast runs the tool behavior cases. Integration and Coverage B select the protocol
and packaging cases. The image catalogue runs both modules together.

## Packaging handoff

The image catalogues select the following entry points. Family solutions run the fast and integration projects. The filter applies to both projects.

| Extension | Test target | Filter |
| --- | --- | --- |
| crawl4ai | `tests/Agentstration.Extensions.Crawl4AI.slnx` | `FullyQualifiedName~Agentstration.Extensions.Crawl4AI.Tests` |
| foundry | `tests/Agentstration.Extensions.Foundry.slnx` | `FullyQualifiedName!~FoundryLiveTests` |
| git | `tests/Agentstration.Extensions.Git.slnx` | `FullyQualifiedName~Agentstration.SourceProviders.Git.Tests` |
| llama-cpp | `tests/Agentstration.Extensions.LlamaCpp.slnx` | `FullyQualifiedName!~LlamaCppIntegrationTests` |
| localai | `tests/Agentstration.Extensions.LocalAI.slnx` | `FullyQualifiedName!~LocalAiIntegrationTests` |
| ollama | `tests/Agentstration.Extensions.Ollama.slnx` | `FullyQualifiedName~Agentstration.ModelProviders.Tests` |
| openapi | `tests/Agentstration.Extensions.OpenApi.slnx` | `FullyQualifiedName~Agentstration.Extensions.OpenApi.Tests` |
| opendal | `tests/Agentstration.Extensions.OpenDal.Tests/Agentstration.Extensions.OpenDal.Tests.csproj` | `FullyQualifiedName~Agentstration.Extensions.OpenDal.Tests` |
| postgresql | `tests/Agentstration.Extensions.PostgreSql.slnx` | `FullyQualifiedName~Agentstration.Extensions.PostgreSql.Tests` |
| utilities | `tests/Agentstration.Extensions.Utilities.slnx` | `FullyQualifiedName~Agentstration.Extensions.Utilities.` |


The classifier selects an extension image when either dedicated test directory changes. Exact shared fixture paths also retain product checks. To run the same offline profile locally, use the catalogue target and filter.

```bash
dotnet test --solution tests/Agentstration.Extensions.Utilities.slnx --configuration Release --filter 'FullyQualifiedName~Agentstration.Extensions.Utilities.' --minimum-expected-tests 1
```
