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
| [Crawl4AI](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.Crawl4AI) | MCP acquisition and temporary content tool contributions; allowlisted acquisition remains a runtime operation. |
| [Foundry](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.Foundry) | Model provider, discovery and remote processing capability; Nantes Foundry variant. |
| [Git](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.Git) | Source provider and Channel option-set contract; publisher, revision and Snapshot UID evidence. |
| [Hindsight](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.Hindsight) | Connected Service and Storage types, recall, reflect and retain StoreType choices, and MCP routes. Retain the protected Storage and bank identities. The development phases are [hindsight-development](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/deploy/bootstrap/profiles/hindsight-development) and [hindsight-memory-development](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/deploy/bootstrap/profiles/hindsight-memory-development). |
| [llama.cpp](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.LlamaCpp) | Model discovery and invocation backed by the local service. |
| [LocalAI](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.LocalAI) | Model discovery and invocation; verify exact model selections against the installed provider. |
| [Ollama](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.Ollama) | Model discovery and invocation; Nantes Ollama variant. |
| [OpenAPI](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.OpenApi) | Connected Service and Operation types, discovery and invocation tool contributions. |
| [OpenDAL](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.OpenDal) | Storage type contributions, native connector packaging and protected access to backing stores. |
| [PostgreSQL](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.PostgreSql) | Connected Service, Storage and StoreType contributions, ASC document bindings and MCP routes. Test the Nantes business connection separately from control-plane persistence. |
| [Utilities](https://github.com/gbaudrit/agentstration/tree/2286f380b85e8b993a4858a356275bb4e58db2a3/src/extensions/Agentstration.Extensions.Utilities) | Utility MCP tool definitions and invocation. |

The Hindsight reference keeps enrollment, protected connection inputs, Storage, Store profile publication and Tool activation separately authorized. Its AEP catalogue exposes native types, portable connection and Storage references, and a memory draft when retain is available. Bootstrap verifies the enrolled installation before creating managed types and checks the native schema and contract digests during resolution. It journals exact Tool materialization, immutable Store profile publication and activation as separate approvals. The ASC and MCP operation contracts and the bank identities remain the basis of the runtime qualification. [#1628](https://github.com/gbaudrit/agentstration/issues/1628) · [#1760](https://github.com/gbaudrit/agentstration/issues/1760)

The shipped `hindsight-development@1.0.3` startup profile materializes
`recall` as a disabled Tool. The Store profile activation step enables it
after publication. The separate memory profile still controls whether
`retain` is materialized and activated.

### Native provisioning and retained runtime contracts

| Former enrollment effect | Publishers | Provisioning after enrollment |
| --- | --- | --- |
| Synchronize `StorageType` definitions | Hindsight, OpenDAL, PostgreSQL | Select the native declarations in Bootstrap. The authenticated ASC and Storage descriptors continue to provide binding and execution contracts. |
| Synchronize `ConnectedServiceType` definitions | Hindsight, OpenAPI, PostgreSQL | Select the native type profiles. The native handlers resolve exact owner, schema versions and protected inputs. |
| Synchronize `ConnectedServiceOperationType` definitions | OpenAPI | Select `openapi-connected-service-types`. Its plan includes the type and the acquisition Flow publication used by existing operations. |
| Materialize Tools | Crawl4AI, Hindsight, OpenAPI, Utilities | Select the exact registration and advertised MCP contribution for materialization. Bootstrap records the registration, provider and Tool receipts. |
| Install `DataSourceProfileBundles` | Crawl4AI, OpenAPI | Select native ToolSet and DataSourceProfile units and versioned Flow profiles. The extensions publish the immutable declarations and expose the MCP tools needed at runtime. |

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
retained reference. Keep existing owner and version references during any
persisted-data transition.

OpenDAL publishes `opendal-types@1.0.0` in the `opendal@1.0.0` catalogue. It
selects the filesystem, S3 and Azure Blob `StorageType` definitions. PostgreSQL
publishes `postgresql-types@1.0.0` in the `postgresql@1.0.0` catalogue. It selects
the PostgreSQL `ConnectedServiceType` and the JSONB `StorageType`, including
storage versions `1.0.0` and `1.1.0`. Both are Instance profiles. The `1.1.0`
catalogue releases add Tenant and Workspace profiles for each provider, and
`hindsight@1.5.0` adds the corresponding Hindsight type profiles. Catalogue
releases are independent from extension executable versions. Select the profile
that matches the exact enrolled installation and its owner.

Crawl4AI publishes `crawl4ai-transfer@1.0.0` in the `crawl4ai@1.0.0` catalogue.
It also publishes `crawl4ai-acquisition@1.0.0` in `crawl4ai@1.1.0`. Apply the
transfer profile first. Then apply the acquisition profile with the exact
published Instance versions of the transfer Flow and the built-in Artifact
persistence Flow available. The approved acquisition plan retains those two
publications and creates the acquisition Flow. Running the Flow requires the
active Instance ToolSets `crawl4ai-web-acquisition` and `staged-artifacts-builtin`
at `1.0.0`. The `crawl4ai@1.2.0` catalogue exposes the native Data Source profile
`crawl4ai-web@1.0.0`. Bind it to the exact acquisition Flow publication.
The `crawl4ai@1.3.0` catalogue exposes the native `crawl4ai-web-acquisition@1.0.0`
ToolSet. Bind its members to the Tools from the enrolled Crawl4AI installation.
`crawl4ai@1.4.0` supplies owner-relative Flows and a `DataSourceProfile` unit for
Tenant and Workspace installations.

OpenAPI publishes `openapi-connected-service-flows@1.0.0` in the
`openapi@1.0.0` catalogue. The Instance profile declares the existing discovery
and acquisition Flows using the Connected Service operation protocols.
The `openapi@1.3.0` catalogue exposes `openapi-connected-service-types@1.0.0`
for Instance installations, with `-tenant` and `-workspace` variants for
installations owned by those scopes. Select the corresponding profile after
enrollment alone. The approval includes both Flows and the managed `openapi`
and `openapi-operation` types. Bootstrap resolves physical UIDs in the owning
scope after checking the authored Flow versions and definition hashes and the
operation type's schema digest. On upgrade, select the same profile against
the existing registration. Matching types are retained with their UIDs and
publication links, and a mismatched definition blocks approval.
Use the corresponding control-plane release with the updated extension.
On fresh instances, apply the profile before `nantes-alertes` or
`rss-2-0-complete`. The previous OpenAPI Connected Service Flow bundle has
been removed. Discovery and acquisition keep their existing AEP runtime
contracts.

The separate `openapi@1.1.0` catalogue offers `openapi-governed-flows@1.0.0` and
the `openapi-governed@1.0.0` Data Source profile. Use the Instance catalogue
with `openapi-governed@1.0.0` and `staged-artifacts-builtin@1.0.0` ToolSets
available. The acquisition Flow references the exact built-in Artifact storage
publication. Apply the Flows before selecting the Data Source profile. Bind
the discovery and invocation Tools to the enrolled OpenAPI provider. The
`openapi@1.2.0` catalogue exposes the native `openapi-governed@1.0.0` ToolSet.
`openapi@1.4.0` supplies owner-relative Flows and a `DataSourceProfile` unit for
Tenant and Workspace installations.

Tenant and Workspace acquisition profiles for OpenAPI and Crawl4AI refer to
the exact Instance Artifact persistence Flow. The Instance owner must grant
the consuming scope access to that Flow before Bootstrap can approve the plan.

For new instances, enroll the exact AEP registration with the enrollment-only
operation. Use the registration pin to approve materialization of each required
Tool. Select the Tenant or Workspace when the installation belongs to that
scope. Binder approval rejects a registration pin from another scope, even
when both registrations have the same name. For Crawl4AI and OpenAPI,
`enableOnCreate` can include activation in that approval. A Tool also advertised
as a Store operation follows the separate Store profile approval. Bind the exact Instance Tools to the catalogue ToolSet
and verify the published version and its member UIDs. Keep existing ToolSet
references and publication identities in upgraded stores. Use the owning
configuration for changes to an existing definition. The shipped startup
profiles declare the exact `startupAep` steps for their prerequisites. Their
`extensionContribution` references resolve resources created or retained by
those steps. The standard host no longer registers resource installers for
enrollment. The enrollment service establishes installation trust on both
assignment routes. Bootstrap materializes the resources selected for that
installation. Upgrade tests explicitly seed pre-cutover stores before applying
the native selections. Historical bundle records remain readable in existing stores.
The AEP SDK no longer publishes a Data Source Profile bundle contribution.
Build extensions with the matching SDK and publish their resource declarations
as catalogue units and profiles. The authenticated runtime descriptors continue
to advertise the capabilities used after provisioning.

For a disposable development deployment, start a fresh workspace and store on
the coordinated core and extension builds, enroll the extensions, then start
with the updated profile directory. To upgrade a retained store, keep the same
registration, scopes and resource identities, take a snapshot, and apply the
matching catalogue selections. An incompatible declaration requires its own
reviewed native replace or migration plan. [Enrollment decision](../decisions/0378-aep-enrollment-separates-installation-trust-from-provisioning.md) · [Manifest catalogue decision](../decisions/0368-aep-publishes-frozen-declarative-catalogues.md) · [System graph](../architecture/data/system-graph.md)

## Reproduce the offline evidence

Build the changed modules in Release before starting their filtered test runners. A single filtered run per module can test several adjacent features against the same built artifacts. Run the native SQLite checks and PostgreSQL checks with the same revision and independent scratch stores. The latter use `AGENTSTRATION_TEST_POSTGRES` when the selected suite opts in. Record exit codes, test counts and skips for each store. Rebuild consumers whenever a shared Razor component or API contract changes.

Run `VerifiedAepAndPackPinsSurviveASqliteJournalRestart` and `ResumedMixedApplicationConfirmsBothNativeEffectsWithoutRepeatingThem` together in `Agentstration.Infrastructure.Tests`. The first seeds a Local profile, an exact Source Snapshot, an exact AEP release and a Pack in a new SQLite store. It checks permutation stability, retained selection and lease fencing after a restart. Catalogue unavailability or changed pins block plan reproduction while the stored approval is preserved. The second writes native resources from all four origins in one application on SQLite and PostgreSQL. It checks interruptions before the AEP write, between the write and its receipt, and after the receipt. It pauses reconciliation when the actor's rights are revoked and resumes with the same fingerprint once access is restored. Recovery verifies observed identities and ETags, and activates the Pack only after the required effects are confirmed. After simulated provider registration replacement, a stale selection is rejected and the completed application, native receipt and Pack deployment keep their revisions. [#2404](https://github.com/gbaudrit/agentstration/issues/2404)

For the Nantes qualification, produce the archive with `NantesPackQualificationTests` and point `AGENTSTRATION_TEST_NANTES_CANONICAL_PACK` to that exact archive. Check the same archive digest for both targets before any application. Run `EmbeddedHindsightCatalogueCompletesCanonicalNantesWorkspaceApplicationsOffline` in `Agentstration.Management.Sources.Tests` to exercise the embedded Hindsight release and both Workspace applications on SQLite. The fixture enrolls Hindsight, verifies the published manifests and applies the Store profile and Tools through Bootstrap. It uses offline provider transports. Check the final classified-record Store binding receipt and Pack activation in each Workspace. [#2957](https://github.com/gbaudrit/agentstration/issues/2957) · [#2958](https://github.com/gbaudrit/agentstration/issues/2958)

## Candidate evidence and remaining validation

| Area | Evidence and remaining work |
| --- | --- |
| M12 Compose | The seven-service topology with a Worker returned HTTP 200 at startup and after restart on `0cfd2c26851747132ba4f4cd9e165bc5e0bb16e4`. The focused core and OpenAPI replay on `2286f380` also returned HTTP 200 at startup and after restart. Its Data Source UID and both scoped Bootstrap history entries were identical. Independent acceptance remains pending. [Seven-service run](https://github.com/gbaudrit/agentstration/issues/2033#issuecomment-8290395252) · [Focused replay](https://github.com/gbaudrit/agentstration/issues/2033#issuecomment-8305151180) |
| Live Nantes acquisition | After the Cloud network change, .NET resolved both source hosts. The isolated Release replay of `scripts/bootstrap/test-nantes-alertes.ps1 -Live -Acquire` applied the catalogue, then skipped every resource on the second application. The OpenAPI alerts acquisition succeeded and retained a local publication with SHA-256 `32f0479e99ce8249345853333490fff6a65268ea2e92a04a5485bbab5ed8a279`. The RSS acquisition stopped with `http_acquisition_failed`. The Cloud proxy could reach the feed, but its private address was denied by the acquisition transport. Direct connections to the resolved public endpoint also failed in this environment. The RSS publication and joined Snapshot still require a replay with public egress from the acquisition runtime. [#2052](https://github.com/gbaudrit/agentstration/issues/2052) |
| Mixed-origin application | The post-cutover replay passed eight cases. The six interruption cases ran on SQLite and PostgreSQL 17. The other cases verified retained selection across a SQLite journal restart and rejection of an expired provisional session without native writes. The earlier provisional and bundled Pack suites passed 16 cases. [#2404](https://github.com/gbaudrit/agentstration/issues/2404) |
| Extension migration | The OpenAPI delayed-enrollment and restart smoke verifies that the registration and Bootstrap consumers retain their identities. Five hosted OpenAPI cases cover fresh Instance, Tenant and Workspace installations and retention of pre-existing types, operations and Data Source Profile publications. The hosted Crawl4AI case creates a Workspace Data Source using the profile selected by the shipped startup recipe and checks its identity after replay. The registration contract checks that production composition has no enrollment resource installers. [#1632](https://github.com/gbaudrit/agentstration/issues/1632) |
| Scoped maintenance | The completed maintenance qualification records replacement and withdrawal behavior for the retained publications and data. [#2959](https://github.com/gbaudrit/agentstration/issues/2959) |
| CI and merge compatibility | The synchronized baseline `4b86fc85` incorporates `main@fbbdbea972ca2345746d989cbb7024750d16b486`. CI and consolidated coverage passed on that baseline. Consult the checks for subsequent commits on the PR. [Baseline CI](https://github.com/gbaudrit/agentstration/actions/runs/53226688321) · [PR #2106](https://github.com/gbaudrit/agentstration/pull/2106) |

The focused Release validation for `da864fa9079f2cf44eae09698bfd96628f697bd4`
completed with zero build warnings or errors and no test skips. The
`AepDeclarativeCatalogueReaderTests` and `ToolSetCatalogueTests` selection
passed 27 cases, including four-origin recovery on SQLite and PostgreSQL 17. The
`AepProvisionalEnrollmentTests` and `BootstrapCompositionDependencyTests`
selection passed 22 cases, covering enrollment-only, expiring provisional
catalogues and authorization of exact dependencies. The authenticated
catalogue packaging runs passed three OpenAPI cases and one Crawl4AI case.
The focused `Agentstration.Api.Resources.Tests` rerun passed both exact Source
catalogue cases, including retained historical pins and read-only access
across restart.
The Nantes application and the separate corpus production and read scenarios
passed offline with the same archive digest
`a55f7c5756a0a5c7a22d30ebc7d1a9fa244275e69e3d11b8252c6b0aa7d18a70`.
The first corpus run hit the test Worker's 30-second assignment limit during a
projection. The isolated rerun passed with the two-minute assignment limit
already used by the maintenance fixture.
After syncing with `main`, Model Profile fixtures omit the response format and
Bootstrap checks the structured-output capability for the classification role.
The model response format follows the effective invocation contract. Generate
fresh test archives for this revision and use isolated fixture stores. Its
canonical Nantes archive has SHA-256
`db7b2f1e42efc508257324c115cbf558f4666757b68286f6e0873d7427db8027`.

The Release checks for `840f91f4` passed 49 focused Infrastructure cases
with PostgreSQL 17 and SQLite, without skips. The scenario using the
authenticated Crawl4AI extension passed separately. Enrollment created no Tools.
The approved materialization created three enabled Tools and the catalogue
published the ToolSet and Data Source Profile with their exact references.
The scenario uses in-process HTTP and MCP transport. The Infrastructure cases
include materialization for Instance, Tenant and Workspace installations and
the mixed Pack and AEP recovery and expiry cases. [#1632](https://github.com/gbaudrit/agentstration/issues/1632)

After the live Nantes replay exposed a Worker reporting error, three focused
AWP tests passed on `dea16477`. Plain-text details now preserve the typed
acquisition failure and structured JSON details remain available. The next
live replay retained the RSS failure on the acquisition record. The unchanged
HTTP operation and acquisition transport passed 17 targeted tests.

The Nantes smoke test enrolls PostgreSQL and OpenAPI without provisioning.
It applies `postgresql-types@1.0.0` and `openapi-connected-service-types@1.0.0`
through explicit Bootstrap approvals. It checks the creation receipts for the
two PostgreSQL types, the two OpenAPI Flows and the two OpenAPI types before
applying the Nantes catalogue. The live replay committed all six effects,
skipped every resource on the second application and published the OpenAPI
alerts. The RSS source still failed with `http_acquisition_failed` in Cloud.
The focused hosted tests also apply the native OpenAPI profile to a store
provisioned by the prior enrollment path. Both type ETags and UIDs are
retained, and the original operation reference still resolves through its
exact acquisition Flow publication.

The post-cutover Release replay on
[`2286f380b85e8b993a4858a356275bb4e58db2a3`](https://github.com/gbaudrit/agentstration/commit/2286f380b85e8b993a4858a356275bb4e58db2a3)
passed the eight mixed-origin cases above, the Nantes archive comparison for
both Workspace variants, and the separate Worker comparison with a frozen RSS
feed and governed publication. Both Hindsight startup variants passed. The two
variants verify the Store profile and the resulting enabled Tools after applying
the native catalogue. The embedded Hindsight replay applied the same
canonical Nantes archive to both Workspaces offline and verified the final
Store receipt. The archive retained SHA-256
`db7b2f1e42efc508257324c115cbf558f4666757b68286f6e0873d7427db8027`.
The five OpenAPI cases and the Crawl4AI case passed in
the dedicated provider catalogue test process. Linux peak RSS for that process
was 526.7 MiB. The nine remaining Bootstrap scenario cases passed in a separate
process with a peak RSS of 569.2 MiB. Both processes keep the 700 MiB CI failure
threshold. Three architecture checks and the production composition check for
enrollment installers also passed. All these reruns had zero skips.
Whole-candidate checks are tracked on the PR.
[PR #2106](https://github.com/gbaudrit/agentstration/pull/2106)
