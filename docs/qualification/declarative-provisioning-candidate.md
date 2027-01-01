# Declarative provisioning delivery candidate

The shared candidate is [PR #2106](https://github.com/gbaudrit/agentstration/pull/2106) into `main`. Record the tested head on the relevant issue after each change. Keep the historical M12 startup evidence together with its original revision. The candidate-wide test results belong to the separate integration and validation issues. [#2033](https://github.com/gbaudrit/agentstration/issues/2033) · [#2030](https://github.com/gbaudrit/agentstration/issues/2030) · [#2031](https://github.com/gbaudrit/agentstration/issues/2031)

## Upgrade and recovery

1. Record each active Pack archive digest, publishing identity, profile version, Workspace and deployment UID. From **System > Bootstrap profiles > Applied profiles**, open the exact version and target. Record the application ID and its plan fingerprint for any interrupted work. An Instance enrollment additionally has an exact registration UID.
2. Start the new host with the existing control-plane store and the existing deployment configuration. Check the versioned topology and the normal startup readiness endpoint. Keep a database snapshot and retained artifacts under the installation's normal retention policy. The SQLite and PostgreSQL restart checks exercise the same Bootstrap application journal.
3. Import the verified archive or select the exact Source snapshot. Inspect the distribution and Workspace destination before approval. Review the existing scope or proposed Workspace, affected manifests, selected provider, automatic dependencies and unresolved inputs. A change to the approved plan calls for a fresh preview and explicit approval. [Bootstrap reference](../reference/declarative-bootstrap.md) · [Nantes Pack qualification](nantes-workspace-pack.md)
4. Check the journal on the accepted application ID. After an interruption, reconcile uncertain native effects first. Resume the same applied fingerprint when the recorded state permits it. Use a fresh preview after a material change. An AEP enrollment that already committed remains available for a later application using its recorded installation identity. [ADR-0378](../decisions/0378-aep-enrollment-separates-installation-trust-from-provisioning.md)
5. For an extension without a prior registration, choose enrollment alone or enter the staged catalogue flow. Stage access expires after at most ten minutes, within credential validity. A later selection from an enrolled catalogue uses its existing identity. Credentials and bindings remain at their authorized scopes. [Bootstrap reference](../reference/declarative-bootstrap.md#approve-an-aep-catalogue-before-enrollment)

## Extension migration inventory

This inventory records every AEP publisher in `src/extensions` and identifies the contracts to check at cutover. Track the reference migration in [#1628](https://github.com/gbaudrit/agentstration/issues/1628) and the remaining publishers in [#1632](https://github.com/gbaudrit/agentstration/issues/1632).

| Publisher | Published contracts and deployment evidence to retain |
| --- | --- |
| [Crawl4AI](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.Crawl4AI) | MCP acquisition and temporary content tool contributions; allowlisted acquisition remains a runtime operation. |
| [Foundry](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.Foundry) | Model provider, discovery and remote processing capability; Nantes Foundry variant. |
| [Git](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.Git) | Source provider and Channel option-set contract; publisher, revision and Snapshot UID evidence. |
| [Hindsight](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.Hindsight) | Connected Service and Storage types, recall, reflect and retain StoreType choices, and MCP routes. Retain the protected Storage and bank identities. The development phases are [hindsight-development](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/deploy/bootstrap/profiles/hindsight-development) and [hindsight-memory-development](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/deploy/bootstrap/profiles/hindsight-memory-development). |
| [llama.cpp](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.LlamaCpp) | Model discovery and invocation backed by the local service. |
| [LocalAI](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.LocalAI) | Model discovery and invocation; verify exact model selections against the installed provider. |
| [Ollama](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.Ollama) | Model discovery and invocation; Nantes Ollama variant. |
| [OpenAPI](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.OpenApi) | Connected Service and Operation types, discovery and invocation tool contributions. |
| [OpenDAL](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.OpenDal) | Storage type contributions, native connector packaging and protected access to backing stores. |
| [PostgreSQL](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.PostgreSql) | Connected Service, Storage and StoreType contributions, ASC document bindings and MCP routes. Test the Nantes business connection separately from control-plane persistence. |
| [Utilities](https://github.com/gbaudrit/agentstration/tree/b9148f28e503006647fb37a97e045b1c59d48857/src/extensions/Agentstration.Extensions.Utilities) | Utility MCP tool definitions and invocation. |

The Hindsight reference keeps enrollment, protected connection inputs, Storage, Store profile publication and Tool activation separately authorized. Its AEP catalogue exposes native types, portable connection and Storage references, and a memory draft when retain is available. Bootstrap verifies the enrolled installation before creating managed types and checks the native schema and contract digests during resolution. It journals exact Tool materialization, immutable Store profile publication and activation as separate approvals. The ASC and MCP operation contracts and the bank identities remain the basis of the runtime qualification. [#1628](https://github.com/gbaudrit/agentstration/issues/1628) · [#1760](https://github.com/gbaudrit/agentstration/issues/1760)

### Legacy enrollment paths to retire

| Legacy effect | Current publishers | Evidence required before removal |
| --- | --- | --- |
| Synchronize `StorageType` definitions on enrollment | Hindsight, OpenDAL, PostgreSQL | Select the native catalogue declarations through Bootstrap. Verify they match the authenticated ASC and Storage descriptors, preserve managed scope and version, and retain exact references when the registration generation advances. |
| Synchronize `ConnectedServiceType` definitions on enrollment | Hindsight, OpenAPI, PostgreSQL | Compare the catalogue definitions with the existing service identities. Verify configured native resources continue to resolve their exact versions and protected inputs. |
| Synchronize `ConnectedServiceOperationType` definitions on enrollment | OpenAPI | Verify the acquisition adapter still pins the approved Flow UID, publication version and definition hash. |
| Discover and materialize AEP tools on enrollment | Crawl4AI, Hindsight, OpenAPI, Utilities | Keep the technical MCP mappings. Qualify explicit materialization with the exact installed registration, provider and tool receipts, and exercise consumers using the resulting tool reference. |
| Install `DataSourceProfileBundles` on enrollment | Crawl4AI, OpenAPI | Replace each bundle with native roots, dependencies and versioned profiles. Verify published profile and tool bindings and the identity of each retained native resource. |

Git publishes a Source provider and Channel option-set contract. Foundry,
llama.cpp, LocalAI and Ollama publish model-provider runtime contracts. Verify
these descriptors against their existing Source, Model Provider and Model
Profile consumers when qualifying removal of the shared enrollment installers.
Keep the option sets, invocation transports, versioned capabilities and remote
processing declarations in the runtime protocol.

For each publisher, exercise enrollment alone and confirm that it creates the
registration without creating the declared native resources. Then approve an
exact profile or unit selection, inspect each effect receipt and reopen the same
application from history. Exercise a stale or incompatible publication and a
retained reference before removing the corresponding enrollment path. Keep
existing owner and version references during any persisted-data transition.

OpenDAL publishes `opendal-types@1.0.0` in the `opendal@1.0.0` catalogue. It
selects the filesystem, S3 and Azure Blob `StorageType` definitions. PostgreSQL
publishes `postgresql-types@1.0.0` in the `postgresql@1.0.0` catalogue. It selects
the PostgreSQL `ConnectedServiceType` and the JSONB `StorageType`, including
storage versions `1.0.0` and `1.1.0`. Both are Instance profiles. Their catalogue
releases are independent from the extension executable versions. Use the exact
enrolled installation when selecting either profile for approval.

Crawl4AI publishes `crawl4ai-transfer@1.0.0` in the `crawl4ai@1.0.0` catalogue.
It also publishes `crawl4ai-acquisition@1.0.0` in `crawl4ai@1.1.0`. Apply the
transfer profile first. Then apply the acquisition profile with the exact
published Instance versions of the transfer Flow and the built-in Artifact
persistence Flow available. The approved acquisition plan retains those two
publications and creates the acquisition Flow. Running the Flow requires the
active Instance ToolSets `crawl4ai-web-acquisition` and `staged-artifacts-builtin`
at `1.0.0`. The Data Source profile and ToolSet provisioning are part of the
remaining bundle migration.

OpenAPI publishes `openapi-connected-service-flows@1.0.0` in the
`openapi@1.0.0` catalogue. The Instance profile declares the existing discovery
and acquisition Flows using the Connected Service operation protocols. The service and
operation type declarations still need exact references to those Flow
publications as part of the full migration.

The separate `openapi@1.1.0` catalogue offers `openapi-governed-flows@1.0.0` and
the `openapi-governed@1.0.0` Data Source profile. Use the Instance catalogue
with `openapi-governed@1.0.0` and `staged-artifacts-builtin@1.0.0` ToolSets
available. The acquisition Flow references the exact built-in Artifact storage
publication. Apply the Flows before selecting the Data Source profile. Bind
the discovery and invocation Tools to the enrolled OpenAPI provider. The ToolSet
and managed operation type migration are still required for the enrollment cutover.

## Reproduce the offline evidence

Build the changed modules in Release before starting their filtered test runners. A single filtered run per module can test several adjacent features against the same built artifacts. Run the native SQLite checks and PostgreSQL checks with the same revision and independent scratch stores. The latter use `AGENTSTRATION_TEST_POSTGRES` when the selected suite opts in. Record exit codes, test counts and skips for each store. Rebuild consumers whenever a shared Razor component or API contract changes.

Run `VerifiedAepAndPackPinsSurviveASqliteJournalRestart` and `ResumedMixedApplicationConfirmsBothNativeEffectsWithoutRepeatingThem` together in `Agentstration.Infrastructure.Tests`. The first test seeds its own SQLite store. The second runs on SQLite and on PostgreSQL when `AGENTSTRATION_TEST_POSTGRES` is set. It interrupts the worker after a native write and before its receipt, then reopens the store and checks the retained AEP and Pack resource identities and Pack activation. [#2404](https://github.com/gbaudrit/agentstration/issues/2404)

For the Nantes qualification, produce the archive with `NantesPackQualificationTests` and point `AGENTSTRATION_TEST_NANTES_CANONICAL_PACK` to that exact archive. Check the same archive digest for both targets before any application. Run `EmbeddedHindsightCatalogueCompletesCanonicalNantesWorkspaceApplicationsOffline` in `Agentstration.Management.Sources.Tests` to exercise the embedded Hindsight release and both Workspace applications on SQLite. The fixture enrolls Hindsight, verifies the published manifests and applies the Store profile and Tools through Bootstrap. It uses offline provider transports. Check the final classified-record Store binding receipt and Pack activation in each Workspace. [#2957](https://github.com/gbaudrit/agentstration/issues/2957) · [#2958](https://github.com/gbaudrit/agentstration/issues/2958)

For release evidence, include the mixed-origin and restart matrix, the prior M12 evidence, provider cutover results and the scoped maintenance outcomes. Live Nantes acquisition and the historical Compose runtime require their respective published network and image access. [#2404](https://github.com/gbaudrit/agentstration/issues/2404) · [#2033](https://github.com/gbaudrit/agentstration/issues/2033) · [#1632](https://github.com/gbaudrit/agentstration/issues/1632) · [#2959](https://github.com/gbaudrit/agentstration/issues/2959)
