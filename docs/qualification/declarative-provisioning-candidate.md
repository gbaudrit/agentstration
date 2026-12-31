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
| [Crawl4AI](../../src/extensions/Agentstration.Extensions.Crawl4AI) | MCP acquisition and temporary content tool contributions; allowlisted acquisition remains a runtime operation. |
| [Foundry](../../src/extensions/Agentstration.Extensions.Foundry) | Model provider, discovery and remote processing capability; Nantes Foundry variant. |
| [Git](../../src/extensions/Agentstration.Extensions.Git) | Source provider and Channel option-set contract; publisher, revision and Snapshot UID evidence. |
| [Hindsight](../../src/extensions/Agentstration.Extensions.Hindsight) | Connected Service and Storage types, recall, reflect and retain StoreType choices, and MCP routes. Retain the protected Storage and bank identities. The development phases are [hindsight-development](../../deploy/bootstrap/profiles/hindsight-development) and [hindsight-memory-development](../../deploy/bootstrap/profiles/hindsight-memory-development). |
| [llama.cpp](../../src/extensions/Agentstration.Extensions.LlamaCpp) | Model discovery and invocation backed by the local service. |
| [LocalAI](../../src/extensions/Agentstration.Extensions.LocalAI) | Model discovery and invocation; verify exact model selections against the installed provider. |
| [Ollama](../../src/extensions/Agentstration.Extensions.Ollama) | Model discovery and invocation; Nantes Ollama variant. |
| [OpenAPI](../../src/extensions/Agentstration.Extensions.OpenApi) | Connected Service and Operation types, discovery and invocation tool contributions. |
| [OpenDAL](../../src/extensions/Agentstration.Extensions.OpenDal) | Storage type contributions, native connector packaging and protected access to backing stores. |
| [PostgreSQL](../../src/extensions/Agentstration.Extensions.PostgreSql) | Connected Service, Storage and StoreType contributions, ASC document bindings and MCP routes. Test the Nantes business connection separately from control-plane persistence. |
| [Utilities](../../src/extensions/Agentstration.Extensions.Utilities) | Utility MCP tool definitions and invocation. |

The Hindsight reference retains separate enrollment, Vault, Secret, Connected Service, Storage and Store Profile declarations. The memory overlay adds the Store Profile and retain activation. The migration still needs portable versioned validators for these declarations, native dependency descriptions for the Store Profile and tool activation, and a way to publish the managed Connected Service, Storage and Store types after technical enrollment through the approved catalogue. Keep the existing ASC and MCP operation boundaries and use the exact bank identities during migration. [#1628](https://github.com/gbaudrit/agentstration/issues/1628) · [#1760](https://github.com/gbaudrit/agentstration/issues/1760)

## Reproduce the offline evidence

Build the changed modules in Release before starting their filtered test runners. A single filtered run per module can test several adjacent features against the same built artifacts. Run the native SQLite checks and PostgreSQL checks with the same revision and independent scratch stores. The latter use `AGENTSTRATION_TEST_POSTGRES` when the selected suite opts in. Record exit codes, test counts and skips for each store. Rebuild consumers whenever a shared Razor component or API contract changes.

For the Nantes qualification, produce the archive with `NantesPackQualificationTests` and point `AGENTSTRATION_TEST_NANTES_CANONICAL_PACK` to that exact archive. Check the same archive digest for both targets before any application. Exercise the recorded checkpoint on each store. [#2957](https://github.com/gbaudrit/agentstration/issues/2957) · [#2958](https://github.com/gbaudrit/agentstration/issues/2958)

For release evidence, include the mixed-origin and restart matrix, the prior M12 evidence, provider cutover results and the scoped maintenance outcomes. Live Nantes acquisition and the historical Compose runtime require their respective published network and image access. [#2404](https://github.com/gbaudrit/agentstration/issues/2404) · [#2033](https://github.com/gbaudrit/agentstration/issues/2033) · [#1632](https://github.com/gbaudrit/agentstration/issues/1632) · [#2959](https://github.com/gbaudrit/agentstration/issues/2959)
