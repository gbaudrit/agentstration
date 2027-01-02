# Nantes — RSS, OpenAPI and Knowledge

Apply **Nantes - RSS, OpenAPI and Knowledge** (`rss-2-0-complete@1.1.1`) at Instance
scope in **System → Bootstrap profiles**. The profile installs both Data Sources,
their Stores and Queries, the **Nantes - Alertes et actualités** Knowledge
definition and its local binding, and the **Nantes - Assistant de veille avec mémoire** Agent.

## Start the development services

Start your container runtime for managed Hindsight. Hindsight uses its embedded
PostgreSQL by default. Have a separate PostgreSQL database and role available for
the Nantes data. The defaults are `localhost:5432`, database
`agentstration_documents`, user `agentstration`.
Start local Ollama and download `qwen3:1.7b` once with `ollama pull qwen3:1.7b`.
To use another installed model that supports Tool calls, set the Console's
`Agentstration:Bootstrap:Parameters:NantesOllamaModel` before the first application.

From the repository root, select the `https-Nantes` Aspire profile:

```powershell
dotnet run --project src/Agentstration.AppHost --launch-profile https-Nantes
```

This opt-in Development profile enables Hindsight, OpenAPI and PostgreSQL
document support. It authorizes the Nantes OpenAPI host and enrolls the local
extensions at Instance scope over SharedKeyFile. It also starts a Worker and
publishes `hindsight-recall@1.0.0` and `hindsight-memory@1.0.0`. Wait for PostgreSQL,
OpenAPI and Ollama enrollment before applying the Nantes profile. If the
installation already completed initial Bootstrap, apply `hindsight-development`
and then `hindsight-memory-development` in the Instance context before reapplying
`rss-2-0-complete`. Use the managed Hindsight server from the updated AppHost so the
bank creation validator is active. If the preview reports missing types, use
the enrolled extension catalogues to apply `postgresql-types@1.0.0` and
`openapi-connected-service-types@1.0.0` at Instance scope, then refresh it.

The [Nantes Workspace Pack](../../../../docs/qualification/nantes-workspace-pack.md)
offers Ollama and Foundry variants in the same Bootstrap approval screen.

For this Development profile, the PostgreSQL role needs permission to create
the `asc_jsonb` layout. It allows plain PostgreSQL connections on loopback.
For an existing installation, use its approved extension registrations,
Worker and Hindsight profile. Configure transport and destination settings
for your environment.

## Apply and use the profile

1. Select the profile and preview. For the PostgreSQL password input, select an
   existing Instance Secret or use **Create a secret** to save the password in an
   initialized local Vault. Refresh the preview after selecting the Secret, then
   apply the profile. The model profile and the Agent's links are created in the
   same application. If the Console already has
   `Agentstration:Bootstrap:Secrets:PostgreSqlDocumentsPassword` configured, the
   profile uses that value and the preview shows the input as configured.
2. In **Connaissances**, open **Nantes - Alertes et actualités** and its
   `1.0.0` publication. The local binding selects the published `get` Query
   Tool for each unit. The Agent receives `nantes_alertes_query` and
   `nantes_actualites_query` through that binding. **Review Tool offer** loads
   the published selection and call names.
3. In the Instance context, open **Agents → Nantes - Assistant de veille avec mémoire**.
   In **Tools**, check the two query Tools and the two private memory Tools
   under **Knowledge and private memory tools**. Then open **Run**.
   Ask for recent official alerts or news. The Agent's Tool acquires the bound
   Data Source when it has no usable, fresh publication. In **Causality**, expand
   the Tool attempt and follow the acquisition Flow link to inspect its outcome.
   The model receives a short pagination identifier in `nextCursor` and passes
   it in `request.cursor` to read another page from the same publication.
   The standard Tool argument shapes are `{}` for the first page and
   `{"request":{"cursor":"<nextCursor>"}}` for the next page.
   The producer bindings allow on-demand refresh with a one-hour freshness window.
   Alerts are published in `NantesAlerts`. RSS records in `RssItems` contain
   `title`, `description`, `link` and `publishedAt`.
4. The first run resolves a durable private Hindsight Store for the current
   initiator. Subsequent runs by that initiator reuse the Store. Ask the Agent to
   remember a preference with `nantes_memoire_retain`, then ask for it in another
   run using `nantes_memoire_recall`. A queued write becomes available after
   Hindsight processes it.

On reapplication, the profile reuses the PostgreSQL Stores, Data Sources, Knowledge
and binding. It creates `nantes-veille-memoire` if missing. The earlier
`nantes-veille` and its read-only bank remain available under their existing
identity. A write-enabled Store profile is a separate immutable publication.

The Console configuration under `Agentstration:Bootstrap:Parameters` overrides
these defaults before the first application.

| Input | Default |
| --- | --- |
| `PostgreSqlDocumentsHost` | `localhost` |
| `PostgreSqlDocumentsPort` | `5432` |
| `PostgreSqlDocumentsDatabase` | `agentstration_documents` |
| `PostgreSqlDocumentsUsername` | `agentstration` |
| `RssNewsQuery` | `Nantes when:1h` |
| `NantesOpenApiUrl` | `https://data.nantesmetropole.fr` |
| `NantesAlertsLimit` | `20` |
| `NantesOllamaModel` | `qwen3:1.7b` |

## Compare raw RSS with Knowledge

### Offline regression

From the repository root after the Release build, run

```powershell
dotnet test --project tests/Agentstration.Api.DataSources.Tests --configuration Release --no-build --filter "FullyQualifiedName~NantesComparison" --minimum-expected-tests 1
```

The [Nantes comparison test](../../../../tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.NantesComparison.cs)
uses a fresh Instance, one initiator, independent runs and no private memory.
The governed HTTP Tool receives a two-item RSS fixture through a local handler.
The same XML goes through the profile's transformation rules. The acquisition
Flow uses that JSON as its sandboxed source, with the profile's materialization,
`RssItems` and an in-memory structured storage provider. Only the `actualites`
unit of the 1.0.0 Knowledge publication and local binding is installed.

Every strategy answers the same question, “Which Nantes article was published
on 2026-11-17 UTC? Give the title, description, UTC date and link.”
The test selects from the returned XML or documents, rejects the previous day's
ferry story and checks all four fields against
`Nantes tram | Line 2 reopens | 2026-11-17T10:30:00Z | https://example.test/tram`.

The model fixture `rss-fixture-v1` under `reasoning-default` supplies fixed usage
of 11 input, 4 output and 15 total tokens per call. It does no sampling or
tokenization. These values exercise accounting only. Execution durations and
Tool size estimates can vary. The test compares Agents, Flows and a mixed
selection through `POST /api/execution-comparisons/query` and attaches
`nantes-comparison.json` to the test results. In the mixed response the runs
appear in this order.

| Run | Model calls observed | Fixture input / output / total | What to inspect |
| --- | ---: | --- | --- |
| `rss-http` revision 1 | 2 | 22 / 8 / 30 | One governed `http.get` of the frozen XML |
| `rss-query` revision 1, empty Store | 2 | 22 / 8 / 30 | An attributed preparation Flow and its child |
| `rss-query` revision 1, warm Store | 2 | 22 / 8 / 30 | Same publication observed as prior work |
| `rss-context` revision 1 | 1 | 11 / 4 / 15 | The published Context Provider selects `/result/page/documents` before inference, bounded to 4,096 bytes |
| `rss-direct@1.0.0` | 2 | 22 / 8 / 30 | Same HTTP Agent revision |
| `rss-sequence@1.0.0` | 3 | 33 / 12 / 45 | Relay, then Query. The deferred participant resumes under a different step execution, leaving coverage partial |
| `data-source-orchestration-builtin@2.0.0` | 0 | 0 / 0 / 0 | Deterministic preparation, already included under the cold Query |

The first Query verifies the persisted producer receipt against the two-item
publication. Later reads reuse it within the one-hour freshness window.
Preparation here adds no model calls. The Query Tool and its internal relay
both have result size estimates, which cannot be added to actual model usage.
The direct HTTP Tool lacks a matching model call identifier. External Tool
processing is opaque, and the partial sequence has no comparable delta.

### Optional measurements with local Ollama and PostgreSQL

1. Follow the startup and installation steps above on a disposable Development
   instance. Set `RssNewsQuery: Nantes when:1d` before applying this profile to
   match the HTTP Agent’s one-day query. Then apply
   [nantes-news-http](../nantes-news-http/README.md) at the same scope.
   Both Agents must use the same model profile. Use `nantes-news-http-chat`
   for both to align the 32,768-token context and temperature 0.2.
2. Create a separate prompt Agent using `maf-builtin`. Copy the
   `nantes` Knowledge requirement from `nantes-veille-memoire`, selecting only
   `actualites` / `query` on `nantes-metropole-knowledge-local` at 1.0.0.
   Check the resolved `nantes_actualites_query` offer. Omit private Store
   requirements, alerts and memory instructions. Ask it to query the news and
   cite titles, descriptions, UTC publication dates and links. Keep the direct
   Agent's HTTP instructions. Record both immutable Agent revisions.
3. Pick one closed UTC interval within the last day and a story present in
   both sources. Start fresh runs under one identity with exactly the same
   question, for example “Quel article sur [sujet] a été publié entre [début UTC]
   et [fin UTC] ? Donne son titre, sa description, sa date UTC et son lien.”
   First run the direct Agent and the Query Agent against an empty Store.
   In **Causality**, verify that the latter triggered an acquisition. Repeat
   with the same fresh publication within the hour. Record the acquisition
   Flow ID, publication identity, retrieval times and selected links.
   A live feed can change between requests. Exclude mismatched records or
   incomplete pages from like-for-like comparisons and report the discrepancy.
4. To compare Flows, publish a direct Flow targeting the HTTP Agent and a
   sequential Flow passing the unchanged question through a relay Agent
   to the Query Agent. Enable deferred Tools for the latter and pin all target
   revisions. Record graph versions and check the relay's actual question.
   Its model calls count towards the sequence.
5. Under the same Console scope, open `/execution-comparison`, add the Agent
   runs, compare the two Flow runs, then combine them. Choose the direct
   run as baseline. Inspect call details and cumulative counts, Tool estimates,
   durations, direct and inclusive totals, preparation and overlaps. Check
   answers and links in the original runs separately. Keep the number of
   repetitions, model digest (`ollama list`), server version (`ollama --version`),
   tokenizer when known, settings, publication and observed values together.
   Report missing provider counts and unobserved external processing as
   unknown. Tool estimates and reused acquisition history are separate from
   provider totals. Avoid adding overlapping rows. A single run establishes
   neither latency nor token savings.

## Classifier Flow

The same profile publishes `nantes-classification@1.0.0`. Run each Data Source
acquisition once before the first classification. The Flow reads both retained
collections through their governed Query offers and classifies each document
with an independent invocation of `nantes-item-classifier` generation 1.
The classifier receives the source name and the native document. It has no
Tools or memory bindings. The Flow keeps the original document beside its
classification and records the admitted acquisition, retained publication,
document ID, revision and classified item run.

The dedicated `nantes-ollama-classifier` Model Profile requests Ollama JSON
object mode and disables thinking. The Agent validates the returned object
against its output schema. Both classification steps allow five output
corrections per item through the `outputContract` constraint. A correction
uses the validation diagnostic and keeps the original item and invocation.
Live Ollama inference is optional. The deterministic Tool-count test applies
a separate fixture profile with one Tool and one permitted correction per
item. The installed classifier keeps its Tool-free contract.

## Publish and query the classified corpus

Run the `nantes-classified-records` Projection to publish the classified corpus.
Each new Projection run calls the published version of `nantes-classification`
with the exact acquisitions admitted for that run. Recovery continues the
existing Projection run and reuses recorded item results. The destination Store retains each
original record alongside its classification and provenance. The `query`
offer on the `corpus` unit of `nantes-metropole-knowledge-local` reads the
published corpus. The classifier selects the two source units.

After the Projection succeeds, open **Agents → Nantes — Corpus classé → Run**
and ask, for example, “Quels articles ou alertes classés concernent la mobilité ?”
This Agent receives `nantes_corpus_query` from the `corpus` unit.

The governed document query requires a Store profile pinned to the expected
model and one receipt for the selected producer and entity set. Bootstrap pins
the materialization model when it creates the Store profile. Publishing an artifact per input unit would produce
multiple receipts. The Projection Flow joins the validated arrays into one
JSON artifact before materialization, within the `artifact.explode` size limit.
Publication recovery reuses the original write deadline and prepared receipt.
After that deadline it can still promote already sealed content by inspecting
the matching Store publication. A failed replacement leaves the last successful
receipt available to the Reader.
