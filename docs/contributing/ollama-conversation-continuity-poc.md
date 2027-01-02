# Ollama conversation continuity POC

[Feature #3075](https://github.com/gbaudrit/agentstration/issues/3075) · [Graph Deferred Tools PR #3041](https://github.com/gbaudrit/agentstration/pull/3041)

The remote `feat/2729-graph-deferred-tools` ref and `refs/pull/3041/head` both resolved to `1965dab5755d745cf8c2e61604d0ca73c51d85d7`, the previously investigated revision. There were no intervening changes. The experiments use `poc/3075-ollama-conversation-continuity`.

The synthetic server confirms that the baseline keeps the initial user message and prior Tool interactions. The Runtime changes the timestamp in the first system message at every inference. The provider path drops reasoning in both the application adapters and the SDK's history mapping. OllamaSharp 5.4.30 replaces native call IDs even when the fixture provides them and transmits a result envelope inside the native Tool content. The changes distinguish these wire differences. Their effect on a model's behavior, input evaluation time and KV cache reuse requires measurements from a real Ollama runner.

## Inference and recovery

| Boundary | Ownership and transformation |
| --- | --- |
| Local `AgentFrameworkRuntime` | MAF owns the ordered model history. Agent presentation and the invocation's output contract supply instructions. MAF invokes immediate functions through the governed Tool adapter and supplies their results on the next inference. The local resolver goes to the same provider path without AWP or the authority's UTC suffix. |
| MAF Worker and `AwpModelChatClient` | The Worker uses the same MAF adapter, sends the messages and function declarations in `AwpInvokeModelRequest`, receives typed assistant contents and rebuilds the MEAI response. It sends full history again when MAF asks for another inference. The AWP stream has bounded, sequenced events for text, Tool call and argument deltas, results and usage. Baseline AWP has no reasoning kind. |
| `RuntimeWorkerExecutionService` | Validates the payload, participant and turn attempt against the scoped Assignment, then applies lease, publication and authority checks. Resolves the invocation's step, reads independently prepared context and supplies authorized material. Worker-supplied options do not control the authority's instructions. |
| `RuntimeWorkerOperationGateway` | Prepends prepared context as user messages. Maps roles, combines pinned and per-invocation Tool declarations by name, composes instructions from the material plus routed and upstream Tool input instructions and the UTC suffix. Selects output-format policy from the invocation. The ordinary response flattens provider messages into ordered contents for one Worker assistant message. The constraint ledger keys model calls by logical step and correction/result position and checks a request digest before replay. Provider calls record usage and safe correlation in Agent Run and Flow Run events here. |
| `ResolvedModelChatClient` | Supplies missing profile generation parameters, seed and reasoning intent. Automatic leaves provider intent unspecified. An explicit native Ollama option can override the generic reasoning intent. |
| `AepChatClient` and AEP | Prepends `ChatOptions.Instructions` as a system message and serializes typed contents, Tool declarations and model options. Inbound responses and NDJSON update contents map back to MEAI. The baseline has text, Tool call and Tool result mappings at these boundaries. |
| `OllamaAepModelProvider` | Translates ordered contents back to MEAI, translates context size and other typed Ollama options, and owns the inference deadline. It maps SDK response contents and usage to AEP. Baseline mapping drops `TextReasoningContent` here as well. |
| `OllamaInferenceApiClient` and OllamaSharp | The SDK creates the native POST `/api/chat` and converts the server message or NDJSON frames. The extension sees the outgoing serialized request before sending and can observe the native response frames. The server and model template determine the rendered token sequence and cache residency. The client reproduces conversational history in each request. |

An Immediate Tool call can stay inside the Worker/MAF function loop. A Deferred call yields an ordered batch and the MAF session serialized through the in-memory history provider. The Assignment accepts the scoped, protected checkpoint and releases the worker lease. On resumption MAF deserializes the session, compares unanswered CallIds with ordered results and appends the Tool messages. A later batch can suspend the same step again. Provider CallIds correlate assistant calls and Tool results. OllamaSharp 5.4.30 always generates the first eight characters of a random GUID when converting a native Tool call to MEAI. The 5.5.7 converter prefers the native ID and uses the short GUID fallback when it is absent. The Worker normalizes a model CallId to a GUID for the governed Immediate Tool request and diagnostic links. A deferred suspension assigns a separate GUID to each ordered work item, and the authority allocates a fresh execution ID when it claims an effect. It fences dispatch and result publication by Assignment, logical invocation, attempt, lease and deadline.

The Graph stores selected transitions and values needed for later mappings. Completed steps stay complete. An explicit Graph Tool uses the governed execution pipeline and its persisted result without a model turn. A constrained Agent can restore its protected session and correction decision after Worker replacement. The authority suppresses Tools during output repair and retains the recorded model response to avoid a second inference at an already settled logical position.

### Architectural decisions on the baseline

| Record | Consequence for the experiment |
| --- | --- |
| [ADR-0303](../decisions/0303-suspended-tool-batches-resume-in-call-order.md) | The whole mixed batch is durable before effects. The Worker receives results in original CallId order. A model emitting two calls in the same response does not imply concurrent durable dispatch. |
| [ADR-0307](../decisions/0307-durable-tool-dispatch-preserves-run-authority.md) | The authority owns ordering, current authorization, budget, approvals, effect lease and ambiguous outcomes. Protected results are reused and acquired effects are fenced against redispatch. |
| [ADR-0365](../decisions/0365-model-response-format-follows-the-invocation-contract.md) | The invocation determines output intent. Native format depends on capability and whether the turn can issue Tools. Agent/Flow validation remains authoritative. Its status on this revision is Proposed. |
| [ADR-0366](../decisions/0366-graph-flows-resume-at-the-suspended-step.md) | Resume the same step and exact pins while protecting pending state. An explicit Graph Tool doesn't enter MAF. Preserve preparation/freshness and terminal cleanup. |
| [ADR-0367](../decisions/0367-preserve-output-correction-after-deferred-graph-resumption.md) | Material 1.10 combines Deferred Graph execution with output correction. The constraint ledger, protected session and scoped correction persist across replacement. Its status on this revision is Proposed. |

## Experiments and reproduction

### Offline native wire

The MSTest fixture scripts a Tool-capable Qwen-shaped response at the HTTP handler. The actual request is built by the Runtime gateway, resolver, AEP client and extension, including OllamaSharp. It covers plain response, one Tool, two calls to the same Tool sequentially, two in one batch, JSON, and a scripted repair round. The handler speaks single response JSON and streamed fragments. The model emits controlled IDs and results for a synthetic record lookup. Disabled omits reasoning, Enabled sends `think: true`, and Automatic delegates the setting to the native provider. The fixtures compare ordered wire roles and the initial system and user content without exporting either text. The Tool payloads use integers and synthetic IDs.

```bash
dotnet test --project tests/Agentstration.ModelProviders.Integration.Tests \
  --configuration Release --results-directory /tmp/ollama-continuity --report-trx \
  --filter 'FullyQualifiedName~Continuity'
```

The TRX contains one JSON line per fixture case in standard output. Extract lines starting with `{"scenario"` after XML decoding. `AGENTSTRATION_TEST_3075_DYNAMIC_REFERENCE=1` affects only the experimental test input. It leaves the reference date unset to exercise the baseline clock behavior on variants that include the reference-time commit. V0 runs from the fixture commit `3132ed1b`, before any product changes. V1 runs at `ffac26df`. V2 uses `d47ce302` with the test override. V3 uses the typed continuation commit `a6ad59c1` with the same override and compares against V2. For V4, check out V2 in a disposable worktree and cherry-pick the native Tool result commit `7ae2c6ce` only. Use the same override. V5 uses the combined branch with the override unset. The override is local to the MSTest fixture.

The first-generation baseline, SDK-only control and combined variants share the scripted provider input. The fixture uses context size 16,384, temperature 0.1 and max output 8,192. The server traces compare structure independently of scheduling or real tokenization. Effects use only synthetic record lookups. The native reference uses a synthetic loopback server and direct JSON without MEAI. Its fake residency labels identify trial order. Reproduce the direct reference qualification separately from the .NET tests.

```bash
python3 scripts/experiments/ollama-continuity-reference-fixture.py
```

### Durable qualification

The Graph fixture uses two suspensions of the same Agent step with a deterministic Flow-backed Tool. It injects an invalid JSON candidate and reuses the established output correction path. Scenarios hold the acknowledgement before review, after review and after approval of the corrected result to exercise Worker replacement. The fixture checks one logical Graph step, ordered Tool results and effect counts. The candidate records a synthetic continuation and opaque marker on assistant messages and checks their presence after restoration, while the final answer stays valid business JSON. Existing independent Graph and deferred authority fixtures cover explicit Tools, cancellation, timeout, lost acknowledgements and admission.

```bash
dotnet test --project tests/Agentstration.Api.DataSources.Tests --configuration Release \
  --filter 'FullyQualifiedName~DeferredGraph'
dotnet test --project tests/Agentstration.Runtime.ToolCalls.Tests --configuration Release \
  --filter 'FullyQualifiedName~DeferredToolBatch'
dotnet test --project tests/Agentstration.Runtime.Tests --configuration Release \
  --filter 'FullyQualifiedName~DeferredToolAuthority'
```

The gateway fixture supplies cumulative messages directly to the authority gateway and runs the normal model resolver. The Graph `restart-native` case uses a replacement Worker and an AEP test resolver wired to the Ollama extension with a synthetic HTTP handler. It verifies the native system text remains stable, thinking and earlier Tool results survive, repair offers no Tools, and exactly four inferences occur across two suspensions and the repair. The other Graph variants use a deterministic MEAI model at the authority resolver to exercise opaque data and failure paths. The existing [opt-in Deferred Knowledge scenario](deferred-tool-qualification.md#optional-ollama-reference) can run with a separate Worker, an Ollama extension and a local model.

### Optional real Ollama comparison

Use a dedicated local Ollama instance and a tool-capable Qwen model already installed there. Pin the server version, model digest, device and driver, backend settings and concurrency. Keep the 16,384 context, seed, temperature, tools and inputs identical for every compared trial. Use stock templates. Save model and device configuration with the results. Run at least five paired unloaded and resident trials per mode. The first call of each cold trial starts after explicit model unload. The second conversation starts warm. Later rounds of either conversation can reuse context if the runner has retained it. `keep_alive` controls residency.

```bash
python3 scripts/experiments/ollama-continuity.py --model qwen3.5:4b --repeats 5 \
  --scenario sequential --reasoning enabled --stream > ref-stable.jsonl
python3 scripts/experiments/ollama-continuity.py --model qwen3.5:4b --repeats 5 \
  --scenario sequential --reasoning enabled --stream --changing-prefix > ref-changing.jsonl
```

For the Agentstration side, execute the corresponding checked-out candidate with the same model configuration and the [optional Deferred Knowledge fixture](deferred-tool-qualification.md#optional-ollama-reference). This existing smoke fixture sets temperature to zero and reasoning to Disabled and uses published Knowledge Tools. Align its profile and input with the chosen Agentstration trial before comparing its measurements to REF.

The optional loopback capture works across V0 through V5 because it observes native HTTP. Start it for each synthetic Run and point the extension at its loopback port. It forwards the request and response bodies and emits ordered roles, prompt equality, alias IDs, Tool structure, bounded generation options and terminal metrics. The REF fixture also exercises this pass-through. Within each captured request, equal `argument_set` aliases identify calls to the same Tool with equal JSON arguments, independent of object key order. The capture emits neither the arguments nor their fingerprints.

```bash
python3 scripts/experiments/ollama-continuity-capture.py --port 11435 --upstream-port 11434 > trial.jsonl
# In another terminal
Ollama__Endpoint=http://127.0.0.1:11435 dotnet run \
  --project src/extensions/Agentstration.Extensions.Ollama --no-launch-profile -- --urls http://127.0.0.1:5260
```

Leave prompt and reasoning dump options disabled. Use the same capture setup for each timed variant to keep transport overhead comparable. On a server build that does not report cached count, compare timings separately and leave cached and newly evaluated input counts unknown. Report per-round and per-run correctness, medians and spread, alongside the sanitized samples. Compare to REF when prompts, Tool effects, think mode and residency conditions are equivalent.

## Deterministic results

The capture files preserve exact schema/options for the synthetic Tools, role order, initial-context equality, reasoning presence, native ID presence, and result shape. The reasoning mode in the fixture JSONL uses Automatic = 0, Enabled = 1 and Disabled = 2. The native `think` field is recorded separately. The direct SDK row in each file bypasses Agentstration entirely to separate library behavior from transport behavior. All six staged gateway scenarios preserve one system message and the initial user message, complete their assigned number of effects, and return the expected JSON.

| Variant | Changed system messages after the first request | Assistant messages carrying native thinking across all rounds | Tool call/result on the wire | Fixture cache/prefill available at the Runtime gateway |
| --- | ---: | ---: | --- | --- |
| [V0](evidence/ollama-continuity/v0.jsonl) | 8 | 0 | Supplied IDs become generated MEAI IDs. Native call ID and Tool name absent. Wrapped result | Unknown |
| [V1](evidence/ollama-continuity/v1.jsonl) | 0 | 0 | V0 representation | Unknown |
| [V2](evidence/ollama-continuity/v2.jsonl) | 8 | 0 | Supplied IDs, `tool_call_id` and `tool_name`. Wrapped result | Unknown at Runtime. Cached count available from the SDK |
| [V3](evidence/ollama-continuity/v3.jsonl) | 8 | 9 | V2 representation | Unknown |
| [V4](evidence/ollama-continuity/v4.jsonl) | 8 | 0 | Validated ID association and raw Tool result content | Unknown |
| [V5](evidence/ollama-continuity/v5.jsonl) | 0 | 9 | V4 representation with continuation | Nullable native metrics |
| [REF](evidence/ollama-continuity/ref-fixture.jsonl) | 0 | 3 per trial | Direct native fields with raw Tool result | Fixture terminal response read directly |

V2 and its dependent variants combine OllamaSharp with its required MEAI dependency set. V3 and V4 each use V2 so continuation transport and result encoding can be examined independently of each other and of the timestamp. SDK-generated IDs for responses without IDs are distinct from native IDs supplied by the fixture and from Agentstration dispatch identities. Generated IDs stay associated with the same MAF call and persisted result through continuation. Under 5.5.7 the SDK also emits these generated IDs on the native wire. The POC qualifies explicit ID correlation against the captured schema. It leaves version/model acceptance of generated IDs and legacy name/order-only templates open.

### Per-inference and per-Run usage

The fixture hard-codes these response values. They check transport and accounting only. Input/output counts agree across the variants. Ollama itself supplies these values in a real trial.

| Inference index | Input | Output | Total | Cached input in V5 | Evaluated input in V5 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 0 | 32 | 8 | 40 | 0 | 32 |
| 1 | 48 | 8 | 56 | 24 | 24 |
| 2 | 64 | 8 | 72 | 24 | 40 |

| Run | Inferences | Tool effects | Input | Output | Total | Cached input in V5 | Evaluated input in V5 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| No Tool | 1 | 0 | 32 | 8 | 40 | 0 | 32 |
| One Tool | 2 | 1 | 80 | 16 | 96 | 24 | 56 |
| Sequential, streaming or ordinary | 3 | 2 | 144 | 24 | 168 | 48 | 96 |
| Same-name batch | 2 | 2 | 80 | 16 | 96 | 24 | 56 |
| One Tool then repair | 3 | 1 | 144 | 24 | 168 | 48 | 96 |

The fixture sends 1.2 ms input evaluation, 2.5 ms generation, 3.5 ms model load and 7.8 ms server total per inference. The REF loopback capture models only the sequential Run. Its two trials report the same counters. The first useful content timer measures when the client first observes nonempty answer text or a Tool call, including provider startup and transport. Timing from the mocked transport is excluded from performance claims.

In the POC the native terminal frame is the source of truth for field presence. The SDK's non-nullable durations cannot independently distinguish an absent duration from zero. The extension records numeric metrics in the existing bounded response observation path and propagates them via AEP, the authority's model call record and optional AWP fields. `prompt_eval_count` and `prompt_eval_cached_count` follow the meaning of total and cached input on versions that publish both with that definition. Infer the evaluated remainder only for mutually consistent counts. Timing fields use nanoseconds. The wire observer performs an extra bounded JSON parse to retain field presence. Qualify its cost on the real server alongside the measurement design. Retain the current input/output/total projections. Model call events originate on actual provider invocation. Ledger replay returns the recorded response through AWP without writing a second model call event.

### Dependency and cancellation findings

- NuGet lists 5.5.7 as the highest available 5.5 release at the time of this experiment. 5.5.2 and 5.5.3 require MEAI 10.8.0 or above. 5.5.5 through 5.5.7 require MEAI and MEAI Abstractions 11.1.0 or above. The single-package trial with MEAI 10.9.0 fails with `NU1605`. The initial solution trial with MEAI 11.1.0 fails with `NU1109` until the centrally pinned DI and logging abstractions are aligned to 11.0.1. The MEAI 11.1.0 net10.0 package also brings Caching Abstractions and Tensors 11.0.1.
- MAF stays at 1.16.0 and requires MEAI 10.7.0 or above. The candidate builds and exercises it with MEAI 11.1.0. The whole-product build surfaced a separate ASP.NET reference-resolution conflict in Workplace.Web. The candidate makes its existing 11.0.1 DI abstraction dependency explicit at compile time. The standalone extension publishes and answers `/health` from its published assets on .NET 10. That validation uses the checkout’s local AEP projects. A package-fed build would require matching AEP packages that contain the experimental fields.
- The 5.5.2 reasoning history fix is visible in the SDK control. The change concerns the prefix Ollama receives. KV rollback behavior still depends on the running server and model. The candidate exposes Tool IDs and cached input, and keeps the SDK's default result wrapper until V4. The SDK native cancellation change is sufficient for the extension's 19 existing tests without the response-disposal registration, including the header/body deadline and caller cancellation cases. The extension's own inference timeout remains in place.

Upstream references [Ollama native Tool calling](https://docs.ollama.com/capabilities/tool-calling), [streaming](https://docs.ollama.com/capabilities/streaming), [chat metrics](https://docs.ollama.com/api/chat), [native message and metric types](https://github.com/ollama/ollama/blob/main/api/types.go), [OllamaSharp releases](https://github.com/awaescher/OllamaSharp/releases), [5.5.7 SDK mapper](https://github.com/awaescher/OllamaSharp/blob/5.5.7/src/OllamaSharp/MicrosoftAi/AbstractionMapper.cs).

## Interpretation and production decisions

- **Confirmed at the wire**. The baseline Runtime changes the very first system message while retaining the ordered user and Tool history. Freezing the authority reference at persisted assignment creation for direct Runs, and step opening for Flow steps, removes this source of prefix churn. The change leaves the prepared context read and preparation/expiry policies on their existing path. A later intentional prepared-context change can still alter the prefix. A server may reuse tokens preceding the first difference, depending on rendering and cache placement.
- **Confirmed at the adapters**. SDK 5.4.30 can read native thinking into a typed response but fails to send it back. AEP, Runtime and AWP also discard that type in V0. SDK upgrade alone leaves the application-level loss. The typed candidate preserves thinking across successive native requests and keeps it distinct from final text.
- **Confirmed for the controlled Tool payloads**. V4 passes the result with its native Tool name and matching ID. The same-name sequential and batched results remain associated with their original arguments. The Graph effect ledger owns ordering and at-most-once dispatch under replacement. The extension's native correlation check detects orphaned results and simultaneous duplicate IDs before inference.
- **Confirmed for measurement transport**. V0's input/output totals are insufficient to establish reuse. V5 transports cache hits, evaluated input and timing as optional measurements while the SDK and server versions determine what can be observed.
- **Controlled live comparison remains open**. The qualification environment had no Ollama executable, listening server or installed Qwen model. Whether the reported repetition is primarily prefix invalidation, missing thinking, a template ignoring Tool identity, or a cache eviction/runner condition remains open. The fake response cannot support a performance estimate, cold/warm difference, model-quality conclusion or causation claim about real cache behavior.

### Follow-up from a live Flow Run

A later maintainer trace on Ollama 0.40.26 with `qwen3.5:4b` shows checkpoint reuse during the tool loop. At output correction, the system text remains identical, the five existing call/result IDs remain paired, and the Tool declarations go from four to zero. Qwen3.5 renders those declarations at the start of the system block, so the common prefix drops to three tokens. Confirmed counters for the last ordinary call and the correction are 8,777 cached and 1,251 evaluated input tokens, then zero cached and 7,447 evaluated input tokens. Input evaluation rises from 0.79 to 3.26 seconds. The maintainer reports that disabling output correction removes this fallback. This observation covers one setup and is independent of the earlier V0–V5 synthetic comparison. [Ollama 0.40.26 Qwen3.5 renderer](https://github.com/ollama/ollama/blob/v0.40.26/model/renderers/qwen35.go#L233-L267)

The Flow Run’s Causality tab identifies provider calls issued for output correction from the authority’s recorded validation decision. The agent card links to the scoped Agent definition when its pinned address is available. Corrections appear in the card in the order they were attempted, with one row per model call. With model prompt logging enabled in the Run execution options, **View correction** opens the exact repair instruction and the model’s reply. It uses the scoped model prompt capture and its retention limits. Older captures offer the original prompt when retained. A recorded response reused on Worker replacement does not create another model-call event. Query repetition is a separate finding. The five distinct model call IDs in the observed history have matching result IDs. Compare the Tool and argument aliases for each invocation, then check whether the prior result signaled an error, a partial result or another page.

This branch's Agentstration server `appsettings.json` enables `Agentstration:Runtime:DeferredTools:PreserveToolDefinitionsDuringOutputCorrection`. For the comparison with Tool declarations removed, set `Agentstration__Runtime__DeferredTools__PreserveToolDefinitionsDuringOutputCorrection=false` and restart the server, then start a fresh Flow Run. The authority records the declaration policy when it issues the first repair and restores it with later repairs, including after replacement. In either mode, the authority rejects any new Tool call returned during repair before dispatch and continues to enforce the output contract. When the option is enabled, the model's output-format capability with Tools applies, and the same Tool definitions are sent as in the draft call. The detailed timeline labels the inference “Model call · correction request.” Compare the declaration list and cached input tokens for the draft, first correction and any later corrections. The deterministic HTTP fixture verifies declaration equality, stable instructions and result correlation. The effect on live Ollama reuse remains to be measured.

The extension’s [local Tool diagnostics](../getting-started/configuration.md#local-ollama-tool-diagnostics) expose that comparison in the final ordinary inference of the same Run. Use `nativeRequest.toolCalls` and `nativeRequest.toolResults`, which correlate the native IDs and assign per-request aliases to equal arguments and result text. Keep the system prompt and schema switches off when collecting only this evidence.

A follow-up Run with these diagnostics shows three consecutive calls to one Query Tool with three native IDs and the same argument alias. All three native results match their IDs and contain 2,524 characters each, with three different result aliases. The operator’s diff of two Tool outputs shows the same document, artifact and effective Query, with changes to `nextCursor` and `cursorExpiresAt`. For a Named Data Source Query that returns a next page, the Runtime emits a new fixed-length `nextCursor` handle for the model on each execution. The observed repetitions reuse the same arguments and leave `request.cursor` unchanged. The cache regression at output correction is independent of this sequence.

To test the model’s pagination behavior, repeat the same input and model configuration with this instruction added to the Agent only. Use the first returned page when it suffices to answer. When another page is required and the result provides `nextCursor`, call the same Tool with `{"request":{"cursor":"<nextCursor>"}}`. Reuse the result of an already successful call with identical arguments. Compare the number of repeated argument aliases and the completeness of the final answer against the original Run.

The operator then requested one alert and a page size of one with the added guidance. Qwen3.5:4b still emitted five native calls to the same Query Tool before its first text response. The final ordinary request contains five distinct call IDs, the same argument alias for all five calls and matching Tool result IDs. The five continuations after a Tool response each reused the preceding cached prefix and evaluated 1,246–1,250 new input tokens. Output correction began after that sequence. The first correction removed the Tool declarations and evaluated all 7,682 input tokens. The second correction reused 7,678 input tokens and evaluated 514. The console's 57,984 input tokens represent the sum of input tokens across the eight calls. Ollama's counters sum to 18,345 evaluated and 39,639 cached input tokens for the same Run. The structural trace shows argument equality without exposing the actual `pageSize` value or the model’s reason for requesting the Tool again.

For the next diagnostic Run, activate `IncludeMessages` and `IncludeToolArguments` on the extension. Compare `nativeRequest.messages`, `nativeRequest.format`, `nativeRequest.toolCalls[].arguments` and `nativeResponse.toolCallDetails[].arguments` around the first repeated call. These show the effective request history, the native output format and the exact `pageSize` and `request.cursor` values when present. [Local Ollama tool diagnostics](../getting-started/configuration.md#local-ollama-tool-diagnostics)

A Run captured with both switches shows six distinct native calls, all with `{"request":{"pageSize":1}}`. The six results correlate to their calls and contain the same single document. The only changes in the result bodies are `nextCursor` and `result.cursorExpiresAt`. The native request includes the added guidance to reuse results. Its system prompt also supplies an object schema requiring a title and message, and its native `format` is null. The final ordinary call reused 10,130 input tokens and evaluated 1,251. This establishes that the model repeated the same one-page request after receiving the requested data. The capture leaves the cause of the model's decision open.

A corresponding `qwen3.5:9b` trace answers after one `{"request":{"pageSize":1}}` call and requests zero additional Tools. Its first result contains the same document from the same publication and a next cursor. Both captures carry the same user message, named Tool offers and native options (`think: false`, `temperature: 0.2`, `num_ctx: 16372`, streaming disabled). The system messages differ in the execution timestamp and one trailing space. The Tool schema bodies and model digests were unavailable in these traces and neither request supplies a seed. The operator reports a second successful 9B Run without Query repetition. That Run has no attached native trace. This gives two successful 9B observations in this scenario, including one verified at the native HTTP boundary. Matched repetitions of both model variants would be needed to estimate how often the Query repeats.

The operator also reports two Query Tool calls in a Run with a 1.7B Qwen model and reasoning enabled. The native arguments and exact model tag were unavailable for this Run. Comparing `request.cursor` and the argument aliases would distinguish a repeated read from a call for another page or with different parameters. This observation changes both the model and reasoning mode relative to the 4B and 9B captures. Measuring the effect of reasoning requires repeated Runs with the same model and the same inputs while varying only the reasoning setting.

A separate Ollama server log identifies `qwen3:1.7b` with the Go template, effective temperature `0`, greedy sampling, `top_k: 20` and `top_p: 0.95`. It records seven successful `/api/chat` requests. On the first two continuations, Ollama evaluates 1,281 and 74 input tokens and reuses 3,145 and 4,422. The next request changes the rendered prefix and still reuses 984 tokens. Each of the final three requests evaluates 484 input tokens, and the final four requests generate exactly 371 tokens each. Across all seven requests, the log accounts for 25,117 prompt tokens, including 17,590 reused and 7,527 evaluated. Every request reports `truncated = 0`. The repeated generation length and increasing history warrant correlation with the Flow's correction events or native request logs. The server timing log alone provides neither the Tool call count nor the reason for each inference.

The operator's Flow timeline for `gemma4:e4b` shows two model inferences and one successful Agent request for `nantes_alertes_query` between them. The timeline shows the governed execution `datasource.queries.execute-governed` for that lookup and a separate downstream Flow Tool step for `work.notification.create`. The two model calls show 4,138 and 5,376 input tokens, for 9,514 input tokens in the Agent step. The capture verifies the call count at the Flow timeline level. Native argument values, generation settings and cache metrics remain unverified for this Run.

For a Flow that requires one page, put the published Query Tool in an explicit `tool` step. Its `argumentsMapping` is `{ request: { pageSize: 1 } }`. On success, map `${steps.<tool-step>.output.result.page.documents}` into the input of an Agent configured without Tools. Resolve the published Tool resource ID from the Knowledge binding. A synthetic Nantes RSS integration test executes this graph with two available records, receives one document and a next cursor, and records one Tool step followed by one model call without a Tool request. This gives the Flow control of the query count while the Agent formats the result. The test uses a deterministic model and local HTTP fixtures.

### Target architecture

Use one logical MAF execution and preserve its typed history. Select the execution date at the authority's durable occurrence independently of governed context acquisition, expiry and authorization. Document the direct Run creation-time and Flow step opening-time semantics. A cold replacement can reconstruct the conversation entirely from the protected checkpoint and admitted material. Model residency improves latency only when the server keeps a compatible cached prefix available.

Expose provider continuation as capability-scoped content in both AEP and AWP. Negotiate supported continuation kinds, streaming support and bounds before the first eligible provider call. Permit ordinary legacy text/Tool conversations without assuming they can interpret the new discriminator. The POC uses matching builds with AEP `agentstration.io/v1` and AWP `1.1`. For mixed deployments, explicitly gate the new kind or version the applicable wire capability. Reject a required but unavailable continuation before irreversible effects. Text reasoning, opaque provider state and provider-side handles should have separate semantics. Round-trip opaque data only to the compatible provider/deployment in the same execution scope.

Version and pin MAF checkpoint compatibility with runtime adapter, model and provider continuation capability. Old sessions lack the newly preserved content, so they cannot reconstruct it. Drain incompatible in-flight Assignments before switching workers and extensions, or keep compatible worker pools for each generation. Reuse scoped data protection and size limits. The POC protects reasoning-bearing constraint ledger responses with the existing Assignment-bound protector. Its ciphertext follows Runtime execution-state retention. The MAF checkpoints are purged by their existing terminal lifecycle. Production delivery should define when to expire or redact the ledger's continuation payload independently of effect receipts and diagnostic counts.

Keep native Tool encoding, fallbacks and server/template compatibility inside the extension. Negotiate available native identity fields and correlate by actual ID where supported, with verified ordered name-based replay for eligible legacy APIs. Preserve SDK-generated correlation for a persisted interaction. Treat missing provider IDs, model reuse of an ID and Agentstration effect identity as separate concerns. Evaluate the live native reference before choosing a supported Ollama version floor.

Carry cache and duration measurements as optional per-inference evidence. Aggregate by unique authority model-call event, with completeness indicators for runs containing unknown counters. Report unavailable values as unknown. Do not mix provider wall time with summed parallel phase times or add ledger replays into provider usage. Keep provider metadata out of the model/user response and keep raw reasoning out of traces, capture and UI.

### Suggested delivery scope for #3075

1. **Stable run/step reference**. Qualify the chosen date semantics, worker replacement, correction and independently refreshed business context.
2. **Ollama native compatibility**. Choose an SDK/dependency strategy, support and test server versions and model templates, Tool identity and errors, and publish and qualify the autonomous extension.
3. **Continuation capability and rollout**. Implement negotiated AEP/AWP support and checkpoint admission, retention, redaction and upgrade/drain rules. Qualify streaming, ordering, protected ledger replay and replacement.
4. **Provider inference evidence**. Define counters and uncertainty semantics, idempotent Run projections, and conformance fixtures with partial measurements.
5. **Controlled local qualification**. Execute the live baseline and isolated variants across fixed and changing prefixes, recording actual hardware, digest, server, residency, cache counts and latency. Review correctness and variance before enabling the capability in a production build.

## Validation record

Validated with .NET SDK 10.0.300 and .NET runtime 10.0.8 on Debian 13 x64.

| Check | Result |
| --- | --- |
| Baseline and isolated variants | Seven focused native-wire test cases passed in each of V0 through V4. The seventh case is the direct OllamaSharp control. V5 passed the complete ModelProviders integration project, including malformed correlation, unknown metrics and independent prepared-context change. |
| ModelProviders integration project | 88 passed. |
| AWP and MAF | 111 AWP and 10 MAF Deferred Tool batch tests passed. The AWP fixture includes ordered reasoning fragments, optional cached-input usage and separation from answer text. |
| Scoped deferred authority | 25 targeted tests passed. |
| Deferred Graph | 25 passed, including explicit Tool execution without a model turn, repeated suspension, replacement before and after the correction decision, terminal cleanup and the Graph-to-native case. |
| Release solution build | Succeeded with zero warnings and zero errors. |
| Fast functional lane | 5,809 passed. |
| Integration functional lane | 1,716 passed, 142 opt-in cases skipped, zero failures across 43 test modules. The skipped cases require PostgreSQL, Ollama, Foundry, llama.cpp or LocalAI. |
| Standalone extension | `dotnet publish --configuration Release` succeeded and the published V5 extension returned HTTP 200 on `/health`. |
| REF loopback fixture | Both deterministic reference trials validated, and a second invocation reproduced the committed JSONL. |
| Live Ollama | Unavailable. The local binary and installed model directory were absent. Both `/api/version` and `/api/tags` on port 11434 refused the connection. |
