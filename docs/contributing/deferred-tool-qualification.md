# Deferred Tool qualification

Configure `Deferred` on an exact published ToolDefinition and attach that publication to an Agent. Assignment material admission rejects unpublished Tools and transient Runs for this path. An admitted batch uses the same scoped Tool execution pipeline for immediate and deferred siblings. The authority owns the attempt lease and the deadline. Progress notifications do not extend either budget.

The Run's argument and response retention options also apply to calls dispatched from a deferred batch, including after an authority restart. Diagnostic captures use the existing bounded Run inspection stores. Protected continuation data follows the Assignment lifecycle and is purged when the Run reaches a terminal state.

| Tool family | Qualification path | Limits |
| --- | --- | --- |
| Knowledge Snapshot query and Relay | `DeferredKnowledgePublishesAndResumesTheSameRunOnAnotherWorker` and `DeferredKnowledgeResumesAfterAuthorityRestart` in `Agentstration.Api.DataSources.Tests` use a published Knowledge Relay and real AWP and ASC boundaries. | Only the built-in structured Snapshot query with a pinned Snapshot and qualifying bindings can replay an ambiguous attempt. |
| Flow-backed | `PublishedDeferredFlowToolReleasesTheOnlyWorkerSlot` in the same project uses one eligible AWP slot for both the parent and its separately admitted Flow Run. A second case cancels the parent after the child has been submitted. | The Flow has a durable parent Tool attempt. Cancellation fences the result and prevents the child from acquiring a new Worker lease. The child has a deadline capped by the owning attempt and the Run. |
| MCP Streamable HTTP and AEP | `McpToolCatalogTests` in `Agentstration.Api.Tests` covers the existing governed target transport. A published Relay uses that transport through the same Tool pipeline when admitted to a batch. `GovernedToolExecutionTests` uses a controlled clock to verify immediate Tool budget enforcement at that boundary. | External effects are not replayed after an ambiguous attempt. These transport tests do not establish deferred compatibility for arbitrary sessions or notifications. |
| MCP STDIO | `GovernedMcpInvocationDiscoversAndCallsARealStdioProcess` in `McpToolCatalogTests` covers offline discovery and invocation through a real STDIO process and the governed Tool pipeline. | The disposable fixture covers independent calls. Session continuity and progress reporting remain unqualified. |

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
