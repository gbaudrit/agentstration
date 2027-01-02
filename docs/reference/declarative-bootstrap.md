# Declarative bootstrap

Before authentication becomes available, browser HTML navigations display only a
localized “Starting the instance” message and an activity indicator. The page has
no dependency on Console assets or identity storage. It polls `GET /startup/ready`
every two seconds; this anonymous, non-cacheable probe returns an empty HTTP 503
while login is unavailable and HTTP 204 once administration or full readiness is
available. The browser then replaces the waiting page with `/login`, preserving a
validated local return URL. `/startup` also exposes the waiting page directly.
Neither the page nor its probe discloses Bootstrap resources, errors or progress.
API requests retain the ordinary initialization fence and Problem Details response;
`/health/ready` continues to represent full application readiness. Authenticated
Bootstrap progress and the temporary administrator-only sign-in policy are described
below.

Agentstration treats `Agentstration:Bootstrap:Path` as the root of a profile catalog. Each immediate child directory is one independently selectable profile. Startup applies the ordered `Agentstration:Bootstrap:InitialProfiles` list only when `Agentstration:Bootstrap:InitialBootstrapEnabled` is `true`. Initial bootstrap is disabled by default.

Profiles use configuration order; files inside each profile use ordinal lexical order of their slash-separated relative paths. Use profile order for dependencies across profiles and numeric filename prefixes for dependencies inside one profile. A file may contain one YAML resource or several YAML documents separated by `---`. Bootstrap runs after persistence initialization under the fenced instance initialization lifecycle. Handlers only create absent resources and never reconcile existing ones. Legacy endpoint synchronization can run before and after Bootstrap only when `Agentstration:Extensions:DiscoverOnStartup` is explicitly enabled; it is disabled by default. New staged startup accepts extension-initiated announcements instead.

Startup records a successful composition in the control plane after its last phase. On restart it checks the ordered profiles, their file contents, configured binding selections, and the resolved target identity. A matching success skips manifest processing, extension contribution waits, and progress for that composition. Scoped application history records actual execution attempts. Normal host readiness still applies.

A changed composition or a new target runs through the usual create-only handlers. Changing the content of a registered profile requires a new profile version. Failed, interrupted, and conflicting applications remain eligible for retry. An existing database without a completion record runs the composition once to establish one. Referenced deployment values and credentials are resolved when the composition runs. Operators can use **System > Bootstrap profiles** to explicitly restore resources removed after a successful startup.

For example:

```text
deploy/bootstrap/profiles/
  base/
    10-tenant.yaml
  development/
    00-platform-administrator.yaml
    20-workspace.yaml
  demo/
    10-demo-resources.yaml
```

Profile names identify one immediate child directory. Absolute paths, separators, `.` and `..` are rejected. A selected profile must exist and may appear only once. The root and selected profiles fail clearly when an enabled startup is misconfigured; an existing selected profile without YAML files is a valid no-op.

## Versioned profiles and manifest locations

Keep `profile.yaml` at the profile root and set `definition.version` to an explicit
`X.Y.Z`. Existing descriptors without a version resolve to `1.0.0`. Adding a
version changes the descriptor bytes, so choose a new version if the previous
content has already been applied.

Set `definition.requiresDeclarativePlan: true` for a profile that must use an
approved declarative plan. Bootstrap pins the local profile revision and records
the native effects in its application journal. The profile is applied through
manual approval.

A selected profile includes top-level YAML resources and YAML below `flows/`,
`harness/` and `connections/`. Those three directories can also sit under a
`bootstrap/` directory inside the profile. For example, a profile named
`bootstrap` can contain `flows/example/10.yaml`. Its first document appears as
`bootstrap/flows/example/10.yaml document 1` in preview, scoped history and
resource attribution. A directory name does not override the resource kind,
scope or authorization rules. Use a new version when adopting this layout on
a target that previously completed startup with nested files. A matching
startup completion still skips the composition.

A workflow can borrow an existing Flow publication by specifying the exact
`scopeRef`, `versionStrategy: exact` and `version` on its Flow step reference.
Supply `namespace` when the dependency is in a different namespace. The plan
checks that the Flow and its publication are listed, and that the consumer can
use them. A retained Flow dependency records the native parent UID and the
publication ETag. Bootstrap checks those values again before applying the
dependent effect.

Keep work documents in a sibling `data/` tree outside the selected profile.
All files inside the profile contribute to its immutable digest, including Pack
archives and other files that are never executed as YAML. Editing a plan or
regrouping an epic outside that tree leaves the selected profile unchanged.

| Identifier | What it records |
| --- | --- |
| `apiVersion` | Schema of the YAML document. |
| Profile version and digest | Declared release and exact file paths and bytes. Reusing the release with different content fails before application. |
| Resource version | The release published by its own family, such as a Flow version referenced by Work. |
| Source version and provider revision | The selected Source definition and upstream revision, such as a Git commit. |
| Channel Snapshot UID and artifact SHA-256 | The immutable snapshot and byte integrity of the distributed archive. |

A new Source revision can change the archive without changing the selected profile.
Review the exact Source pin again before an explicit application. Refreshing a
Source alone creates no Bootstrap application. In **Applied Bootstrap profiles**,
select the version and exact target to read the recorded outcomes, including
partial attempts. After a resource is deleted the row remains, with no live link.

## Review and apply a plan in the Console

In **System > Bootstrap profiles**, use **Select individual resources** to review
the exact selected units and their dependencies. Deploying a Pack profile or
selecting resources from an AEP registration, including a staged enrollment,
opens the same review.

Open **Review withdrawal or replacement** from a listed resource's lifecycle
details. For a supported Schema replacement, choose the successor profile and
the version that eligible consumers will use. For an active Pack deployment,
open **Review Pack upgrade** from the newer archive in **Available versions**.
For a saved, user-owned Workspace Tool Category, a platform administrator can
open **Preview deletion in Bootstrap** from its editor. The plan includes the
exact category UID and the impact on its relationships.

Review the exact targets, actions and blocking references before applying. If the
plan becomes stale, request a fresh preview and confirm it again. When a request
has been accepted, follow its recorded progress or reopen it from Bootstrap
application history to inspect the outcome and available recovery actions.

## Switch the variant of a Pack deployment

Preview the requested variant for the same archive and existing Workspace.
Bootstrap shows both model bindings, their capabilities and the planned
successor publications. Open **Preview variant reconfiguration** to request a
plan for approval.

An API caller sends the exact pins for all active profiles and the requested
variant to `POST /api/bootstrap/profiles/preview`. Set
`declarativePlanOptions.packVariantSwitch` with the `deploymentUid`,
`activeApplicationUid` and current `archive` pin from the comparison. Approve
the new fingerprint with the same selection.

The application creates separate Model Profiles for the new variant so existing
publications keep their exact bindings. It publishes the new Agent revisions,
qualifies all affected Workflow publications and then updates the approved
references. The deployment records the selected variant after those effects
have exact receipts. Bootstrap history retains the outcome of each action.

## Upgrade a Pack deployment

Submit a Workspace composition containing the exact profile pins from the newer
archive. Include every active profile in that deployment. Set
`declarativePlanOptions.packUpgrade` to the deployment `deploymentUid` and its
current `previousArchive` pin, including the archive identity, version and
digest. Reuse the active variant. Send the selection to
`POST /api/bootstrap/profiles/preview`.

The preview accounts for every existing managed definition and borrowed
reference with the same native identity and revision. Retained managed resources
must keep their profile supplier and materialization fingerprint. The plan can
create additional definitions with exact native receipts and use additional
approved references. Resolve the new configuration requirements in the preview
and set an effect budget that covers the proposed creations. The preview blocks
changes to retained definitions or bindings and effects with incomplete evidence.
It records both archive pins and the retained profile deployment UIDs.

For an unchanged discovery declaration, Data Source query exposure, or Store
producer binding, the preview pins the exact native results from the active
application. Discovery history remains associated with the same profile.
Retaining these declarations rechecks their results without rerunning the
commands. A new derived command can run when its native root is created by the
same approval. For a newly bound Store, the producer binding receipt identifies
the Store revision that must be present at activation.

Approve the fingerprint with the same selection and a request ID via
`POST /api/bootstrap/applications`. The previous archive stays active until
Bootstrap has confirmed the approved retained and created resources and
rechecked the current use authorization and revisions of external dependencies.
A failed or interrupted attempt remains visible with its partial effects. A new
approval for the same archive can retain an earlier creation when the failed
attempt recorded its exact revision, fingerprint and Pack ownership.

## Replace a Schema with a published successor

Use `declarativePlanOptions.replace.predecessor` to identify the exact Schema
being withdrawn. Select a pinned local profile that contains one new
user-owned Schema in the same scope. Set
`declarativePlanOptions.replace.successorPublicationVersion` to the version the
approved application should publish. The profile supplies the Schema draft and
the application supplies the publication version.

The plan budgets three effects. It creates the draft, publishes its exact
revision, then unlists the predecessor after verifying the publication receipt.
The receipt identifies the publication by UID, version and ETag. If the
publication was committed before the receipt could be recorded, recovery
recognizes the publication attributed to this application. A separately
published version at the same address cannot satisfy that receipt.

Existing references and admitted runs retain their exact targets. The
predecessor remains available by exact identity.

To assess one dataset's output Schema reference, include `schemaMigration`
in the replacement preview. Provide `previousPublication` as the exact
SchemaVersion UID, address and version of the predecessor. Provide `consumer`
as the exact DataSource UID and address in the same scope. The requested
successor publication version is required. The preview checks the persisted
root reference and its authorized System Graph evidence. It reports
`compatible` when the canonical JSON Schema hashes agree, `incompatible`
when they differ, and `unverified` when it cannot establish the exact binding.
It also reports visible immutable publications pinned directly to the old
version. The assessment is preview-only by default.

To request the update, set
`declarativePlanOptions.replace.schemaMigration.applyRebind` to `true` and
allow four effects in `declarativePlanOptions.maximumEffects`. The DataSource
must be listed, enabled, user-owned, and use the exact root JSON Schema in the
same scope. The plan must confirm compatibility, the current DataSource
revision, and the expected change to the authorized System Graph. An
incompatible or unverified selection blocks approval before any effects.

Approve the same selection and fingerprint with a request ID via
`POST /api/bootstrap/applications`. The worker creates the draft, publishes the
successor, and updates the DataSource binding and snapshot using the approved
ETag. SQLite and PostgreSQL record the native receipt in the same write as the
update. The worker confirms the receipt and the expected impact before unlisting
the predecessor. After interruption it can recover the committed receipt.
If the DataSource, successor, or observed impact changes, the worker stops before
unlisting and records its progress. Pinned publications and already admitted
acquisitions retain their exact Schema snapshots.

To withdraw one published Schema version, use
`declarativePlanOptions.unlist.target` with the publication UID, the
`SchemaVersion` address, and the version. Approval pins the publication's
native ETag and validates its owning Schema. The parent and other versions
keep their existing catalogue state.

## Replace an extension-managed type

Select two distinct units of the same kind (`ConnectedServiceType` or
`StorageType`) from the same AEP catalogue, registration and enrollment. Each
unit can come from its own verified catalogue release. Use their exact catalogue
pins from AEP browsing. Set
`declarativePlanOptions.replace.predecessor` to the stored predecessor's UID and
scoped address. Supply its catalogue pin as
`declarativePlanOptions.replace.aepPredecessor`.

Use the existing target scope in the composition, with an empty `profiles` array
and the successor pin as its only `unitRoots` entry. Choose `explicit` mode and
allow two effects. Preview the selection at `POST /api/bootstrap/profiles/preview`.
The plan verifies the predecessor's recorded creation and live native revision.
It also checks the issuing installation and the visible impact of withdrawal.

Submit the same selection and fingerprint with a request ID to
`POST /api/bootstrap/applications`. The worker creates the successor under the
installation's authority, confirms its native receipt, then unlists the
predecessor under the same exact authority. Connected Services and Storage
resources keep their pinned type versions. For `StorageType`, keep the
predecessor's runtime contribution available while Storage consumers are still
pinned to it. A changed installation, native revision or impact stops the
operation at the last confirmed step.

## Approve deletion of a Tool Category

Select an existing Workspace and an empty `profiles` array. Use `explicit` mode
with an effect budget of one and supply the exact user-owned `ToolCategory` UID
and scoped address in `declarativePlanOptions.delete.target`. Submit this
standalone selection to `POST /api/bootstrap/profiles/preview` and approve its
fingerprint separately at `POST /api/bootstrap/applications`.

The `delete` action records the native revision and the authorized graph
observation. Its `tool-category-presentation-only` impact basis applies to the
category's catalogue grouping. The category contains references to its member
Tools, whose resources and executions are preserved. Logical System memberships
and catalogue links retain their exact historical identities. See
[ADR-0353](../decisions/0353-authored-systems-and-replaceable-explorer-rendering.md).

The worker checks the same UID, ETag, authority and impact before invoking native
deletion. An incomplete required observation or changed impact stops the write.
If the worker cannot confirm the effect after interruption, the action needs
reconciliation. An absent address alone cannot confirm that this application
deleted the category.

## Remove a Pack-managed definition

Use the standalone Workspace preview with the exact native definition in
`declarativePlanOptions.delete.target`. Add `delete.packDeployment` with
`identity` (publisher and name), `deploymentUid` and `profileDeploymentUid`.
The preview checks Workspace delete permission, the active profile's exact
managed receipt and the definition's current native generation and ETag. The
plan pins the deployment ETag, active application and authorized graph
observation. Active or recorded Pack borrowers in the Workspace block removal.

Tool Categories group member
Tools for presentation. Runtime, publications and admitted runs do not select
them. Schema drafts qualify when they have no immutable publication. Schema
consumers bind to an immutable version, so any retained publication blocks
removal of its draft. The authorized graph must resolve the exact target and
have no consumer paths, cycles or truncation. It reports its own coverage
independently of these native checks.

A Store profile with no publication can be removed with its Pack-managed local
Storage when the Storage is at its initial revision, has no content operations
enabled and has no retained uses. Supply the other exact definition targets and
their `profileDeploymentUid` values in `delete.additionalPackTargets`. All
targets belong to the same deployment. The preview places the Store profile
before the Storage regardless of selection order. Each subsequent removal
requires the exact deployment revision produced by the preceding receipt.
New consumers, retained publications and unproven impact block deletion.

Approve the preview fingerprint separately at `POST /api/bootstrap/applications`.
SQLite and PostgreSQL delete the definition, update the exact managed inventory
and save the application receipt in one transaction. Schema publication and
new borrowed receipts for these definitions synchronize with the same native
definition. Store profile creation and publication synchronize with the same
native Storage and draft revisions. Recovery confirms the attributed receipt if the Bootstrap checkpoint
was interrupted. The operation retains member Tools, published versions,
deployment archives and other Workspaces.

## Publish a retained Store profile

Create or retain the `StoreProfileDefinition` draft with its exact Storage dependency first. An Instance administrator can then preview a separate declarative operation using `declarativePlanOptions.publishStoreProfile`. Supply the exact Instance definition address, its UID and the requested version. Submit a selection with no other Bootstrap operations to `POST /api/bootstrap/profiles/preview`.

The preview pins the draft UID, generation, ETag and the digest of the proposed publication. Submit the same selection and preview fingerprint with a request ID to `POST /api/bootstrap/applications`. The worker writes the immutable `StoreProfileVersion` and reports its native receipt. An existing version or a changed draft blocks a new publication. After an interruption the journal confirms the exact version and application provenance before accepting the receipt.

When a Workspace composition uses a Store profile published in an ancestor scope,
the operator grants discovery on the exact `StoreProfileVersion` publication and
discovery and use on its `StoreProfileDefinition` for the intended consumers. The grants for the
profile, Storage and its dependencies remain independently enforced. For the
Nantes Pack this includes the Instance publication of `hindsight-memory@1.0.0`.
Grant access before previewing each Workspace application.

## Approve an AEP catalogue before enrollment

The `POST /api/aep/enrollments/{requestId}/assign-enrollment-only` endpoint
establishes the authenticated installation without applying catalogue resources.
An operator can later select exact profiles or units from the installed catalogue.

Use `POST /api/aep/enrollments/{requestId}/stage-catalogue` when the operator
wants to approve resource effects before enrollment. Its response identifies a
short-lived stage. Read the verified releases through
`GET /api/aep/enrollments/catalogue/stages/{stageId}`. The opening actor and
target scope remain part of the approval. Shared-key and pairing-code stages
permit catalogue reads for at most ten minutes, within credential validity.
An expired, cancelled or restarted stage must be opened again.

In a versioned composition, use `provisionalAep` for selected profiles or units
from that stage. Submit the selection to
`POST /api/bootstrap/profiles/preview` with declaration plan options.
The preview includes an enrollment action and the exact resource effects that
depend on it. Submit the unchanged selection, plan fingerprint and request ID
to `POST /api/bootstrap/applications` to approve those effects.

Bootstrap records enrollment separately from resource outcomes. Before applying
resources it checks that the installed catalogue, target and native effects
match the approved preview. If the effects change, approve a fresh preview.
An installation that completed remains enrolled. If enrollment cannot be
confirmed after an interruption, inspect its exact outcome before resuming.
Resume the same approval through `POST /api/bootstrap/applications/{applicationId}/resume`.

To populate an installed or staged selection panel, call
`POST /api/bootstrap/aep-catalogue` with the exact extension ID, target, and
one installation ID or stage ID. The response exposes authorized manifest
index pins and exact profile versions. Read the selected profile summary through
`POST /api/bootstrap/aep-profile` before adding its content digest to the plan.
Both requests leave the installation and resources unchanged. A staged draft can
be discarded through `POST /api/bootstrap/aep-catalogue/cancel` with its exact
stage pin. See the [delivery candidate and migration inventory](../qualification/declarative-provisioning-candidate.md).

## Materialize one AEP Tool

After enrollment, use `declarativePlanOptions.materializeAepTool` with the exact
`installation` pin and its `contributionId`. For a Tenant installation, set the
selection's `target.tenantId`. For a Workspace installation, also set
`target.workspaceId`. An Instance installation needs no target. Both the
ToolProvider and selected Tool are owned by the installation scope. The preview
contains the ToolProvider first. Allow two effects if both records are new,
or one if the approved provider already exists. The catalogue's Tool
contribution ID selects the technical mapping. Hindsight uses `recall` and
`retain` when those contributions are advertised.

Approve the fingerprint with the same selection and a request ID. Bootstrap
checks the authenticated descriptor and one MCP server, then records the native
creation receipts. A new Tool starts disabled by default. Set
`enableOnCreate: true` to approve creating an eligible Tool already enabled in
the same plan. This flag retains an already enabled exact match. An existing
disabled Tool still requires a separate activation. A Tool also advertised as
a Store operation uses its separate approved Store activation after a compatible
`StoreProfileVersion` is published.

## Select individual resources and review their dependencies

On **System > Bootstrap profiles**, choose **Select individual resources** and
select an existing Workspace. The **Content** tab of a Source opens the same
selector for an exact Channel Snapshot catalogue. That view combines the pinned
Source entries with the local catalogue. Fixed local Workspace profiles without
provider or binding choices can join the same selection.

Checked resources are explicit roots. The read-only Bootstrap preview returns the
required closure, including choices inherited from profiles and already installed
compatible resources. Required rows stay checked while a root still needs them.
Removing a root only changes the draft and removes no installed resources. If a
requirement has several possible publications, use the displayed version and
origin to choose an exact resource. Unavailable requirements and conflicts block
approval. **Review plan** opens the normal approval preview with its exact
fingerprint.

Clients use `unitRoots` for explicit pins and `dependencyCandidates` for other
authorized publications in `POST /api/bootstrap/profiles/preview`. The response
provides dependency evidence and the declarative plan described in
[ADR-0367](../decisions/0367-resolve-native-dependencies-from-pinned-candidates.md)
and [ADR-0369](../decisions/0369-bootstrap-declarative-preview-pins-approved-effects.md).
The Platform Admin GET `/api/resource-manifest-catalog` also returns
`X-Agentstration-Installation-Uid`, which identifies the concrete local
installation for an exact unit pin. The JSON catalog shape remains compatible.
This Console capability requires a server that provides the installation header
and the declarative preview. It requires no database migration or external service.

### Extension resources and profiles

An available enrolled extension offers **Resource provisioning** on its details
page. Pick an authorized target, select individual catalogue entries and add any
applicable Bootstrap profiles. The same preview resolves the combined closure.
Another enrolled extension or an exact retained Source Snapshot can supply
dependencies. A Source contributes candidates after its published version,
Channel, Snapshot and catalogue have been selected. Compatible installed resources
appear as satisfied. Application
history links refer to the exact extension registration and target.

For eligible enrollment requests, **Enroll only** performs enrollment. **Prepare
enrollment with resources** instead prepares the exact provisional catalogue.
PairingCode requires completing the existing pairing form before the provisional
catalogue becomes available. The selector sends the pinned selection to the common
Bootstrap preview, where enrollment and resource effects are listed together.
The preview handoff lives in the current Console session. Reloading the page
requires opening the selection again.

## Initial topology

An initial local topology is composed from four independent resources. The Platform administrator is intentionally first because it is global to the instance and does not belong to a Tenant or Workspace.

`00-platform-administrator.yaml`:

```yaml
apiVersion: agentstration.io/v1
kind: PlatformAdministrator
metadata:
  name: admin
definition:
  displayName: Platform administrator
  email: admin@example.test
  passwordFrom:
    configuration: Agentstration:Bootstrap:Secrets:AdminPassword
```

`10-tenant.yaml`:

```yaml
apiVersion: agentstration.io/v1
kind: Tenant
metadata:
  name: dev
definition:
  displayName: Development
```

`20-workspace.yaml`:

```yaml
apiVersion: agentstration.io/v1
kind: Workspace
metadata:
  name: default
definition:
  displayName: Default workspace
  tenantRef:
    name: dev
```

`30-principal-default-context.yaml`:

```yaml
apiVersion: agentstration.io/v1
kind: PrincipalDefaultContext
metadata:
  name: admin
definition:
  principalRef:
    localAccount: admin
  tenantRef:
    name: dev
  workspaceRef:
    name: default
```

`PrincipalDefaultContext` is a navigation preference, not an authorization grant. Its `metadata.name` must match `principalRef.localAccount`. The referenced account, Tenant, and Workspace must already exist, and the Workspace must belong to the referenced Tenant. A different persisted default is reported as a non-fatal conflict rather than overwritten.

A Platform administrator has instance-wide access to every active Tenant and Workspace, including resources created later. Bootstrap does not create Tenant memberships, Workspace memberships, or role assignments for that Principal. Ordinary Principals still require their normal memberships and roles.

## Manual profile application and bindings

After initialization, a Platform administrator can open **System → Bootstrap profiles** to compose profiles in lexical dependency order, choose an explicit Tenant or Workspace target, resolve profile bindings, preview the complete application, and apply it. Preview is side-effect free and its digest covers the ordered profile contents, scope, target, and binding selections. The retained application history records the actor, target, selections, outcomes, and partial failures.

The Workspace selector starts without a target and lists only active ordinary Workspaces in active ordinary Tenants. **Prepare a new Workspace** checks a Tenant, technical name and display name through the read-only `POST /api/bootstrap/workspace-destination/preview` operation. The operation requires a Platform administrator with Workspace creation and resource read access for the selected Tenant. A name already used in that Tenant returns HTTP 409, including names of inactive Workspaces. The response carries a symbolic Tenant and Workspace name without allocating a Workspace identifier or reserving the name.

The destination review shows up to 20 visible candidates per kind for model providers, runtime profiles and connected services. Their owner remains Instance or the selected Tenant. The final Workspace access and binding checks require the created Workspace identity. The destination draft can be cleared or replaced and is separate from application preview. An existing Workspace or a Workspace declared by an earlier profile can still be selected for application.

Workspace profiles can declare ordinary interactive bindings. Instance profiles can select exact Instance `parameter` and `secret` references, as in the Foundry provider profile. The `connectedService` binding is supported in Instance and Tenant profiles. Automatic extension contribution bindings remain supported in all profile scopes. Each declaration is typed and may provide a default target for non-interactive application:

```yaml
apiVersion: agentstration.io/v1
kind: BootstrapProfile
metadata:
  name: solution-discovery
definition:
  displayName: Solution discovery
  targetScope: workspace
  bindings:
    - name: agent-model
      targetKind: modelProfile
      displayName: Agent model
      required: true
      defaultTarget:
        name: reasoning-default
        namespace: default
```

An ordinary resource references the declaration through a reserved structured object:

```yaml
definition:
  modelProfile:
    binding: agent-model
```

The resolver replaces only an object containing the single `binding` property with the selected `ResourceReference`; it does not perform string interpolation. A selection cannot cross Workspace boundaries. It may reference existing state or a compatible resource planned earlier in the same composed application. Required unresolved bindings, unknown names, malformed placeholders, and unavailable or type-incompatible targets invalidate preview. Secret bindings carry only a resource reference, never the secret value.

### Infrastructure choices

An optional `definition.infrastructure` declares the variants available to a profile. Each variant specifies its `resourceFiles`, optional pinned `unitRoots`, and stable `modelRoles`. Files named by a variant are conditional. Other profile files and the descriptor's direct `unitRoots` supply the fixed roots. Roles `toolChat` and `jsonClassification` reference Model Profiles in the application target, and every variant supplies the same set of roles.

Set `variant` in the preview request to choose one active variant. Without an explicit request choice, `composition.profiles[].variant` supplies a profile override and `definition.infrastructure.defaultVariant` supplies the default. Conflicting choices at the applicable precedence fail before dependency expansion. `activeVariant` in the preview reports the resolved identity and is covered by the preview digest. Fixed profiles continue to work without a selector.

The [Nantes Workspace profile](../qualification/nantes-workspace-pack.md) provides both roles using either Ollama or Foundry. Borrowing an Instance Model Provider requires authorization from the application Workspace. The selected Model Profiles are checked for their role capabilities after their model inputs have been resolved.

### Connected Service consumers

Declare `targetKind: connectedService` and use `connectedService: {binding: documents-database}`
in a Storage. The selected resource is resolved through the same native service
revision/export validation as `resourceRef`; its values and Secret remain owned by
the service. Use an explicit scope for an ancestor; unrelated scopes and stale,
unavailable or incompatible dependencies are refused. A manual plan may select a
connection created by an earlier producer profile. Preview stays read-only and
marks unavailable predecessor validation as deferred.

The Nantes catalogue now separates `nantes-postgresql` (optional local connection)
from `nantes-alertes` (consumer). Fresh local installations select them in that
order; an existing `nantes-alertes-postgresql` connection remains the default.
Managed previews select `preview-postgresql-documents` and explicitly bind its
connection. No second Nantes password is needed. Existing installed resources are
retained on replay.

## Credentials and deployment

Configure the path without putting a production password in YAML:

```json
{
  "Agentstration": {
    "Bootstrap": {
      "Path": "./bootstrap/profiles",
      "InitialBootstrapEnabled": true,
      "InitialProfiles": [
        "base",
        "production"
      ]
    }
  }
}
```

Supply the referenced value through any normal .NET configuration provider. For example, a container can mount declarations read-only and inject the secret separately:

```yaml
volumes:
  - ./bootstrap:/app/bootstrap:ro
environment:
  Agentstration__Bootstrap__Path: /app/bootstrap/profiles
  Agentstration__Bootstrap__InitialBootstrapEnabled: "true"
  Agentstration__Bootstrap__InitialProfiles__0: base
  Agentstration__Bootstrap__InitialProfiles__1: production
  Agentstration__Bootstrap__Secrets__AdminPassword: ${ADMIN_PASSWORD}
```

The password must satisfy the ASP.NET Core Identity policy. Identity validates and hashes it; Agentstration never adds it to a canonical resource or logs it. If the declared account already exists and its Principal is already a Platform administrator, bootstrap skips it without resolving the password. Password changes therefore survive restarts. An existing account without the declared grant is a non-fatal conflict: startup continues without changing its password or granting new privileges.

Outside Development, Agentstration does not choose or activate an unattended topology. Supply explicit manifests and the referenced secret, or use the one-time interactive `/bootstrap` page. The page asks for the initial account, Tenant, and Workspace; it creates the same global Platform administrator plus its default context.

## Visual Studio and local Development

The default `http` and `https` launch profiles use `deploy/bootstrap/profiles` as their catalog, enable initial bootstrap, and select `development`. They are available from Visual Studio or the command line:

```powershell
dotnet run --project src/Agentstration.Web
dotnet run --project src/Agentstration.Web --launch-profile https
```

Both Development profiles create `admin / admin`, Tenant `dev`, Workspace `default`, and the administrator's default context on a fresh instance. The known credential is a development fixture, not a secret: never use these profiles for an exposed or production instance. Development relaxes the local Identity password policy to accept it; every other environment retains the strong password policy.

Use the corresponding explicit profile when Development must start without applying initial profiles:

```powershell
dotnet run --project src/Agentstration.Web --launch-profile http-NoBootstrap
dotnet run --project src/Agentstration.Web --launch-profile https-NoBootstrap
```

Build configuration and host environment are independent. `dotnet run --configuration Release` still uses the default `http` launch profile and its Development bootstrap settings. Use a `NoBootstrap` profile or `--no-launch-profile` when initial bootstrap must be disabled. A `NoBootstrap` profile changes only `InitialBootstrapEnabled`; the catalog path and selected profiles remain configured for later manual application.

When Visual Studio starts `Agentstration.AppHost`, select the profile on that startup project. Its `https` profile passes the resolved catalog path, activation flag, and ordered initial profiles to the orchestrated Console; `https-NoBootstrap` forwards the same catalog selection with initial bootstrap disabled:

```powershell
dotnet run --project src/Agentstration.AppHost
dotnet run --project src/Agentstration.AppHost --launch-profile https-NoBootstrap
```

An invalid or duplicate profile name, a missing selected profile, malformed YAML, an unsupported `apiVersion`, an unknown `kind`, a missing required field, a missing referenced resource, or an absent referenced configuration value fails enabled startup explicitly.

`InitialBootstrapEnabled` controls startup application only. It does not disable profile loading itself: the PlatformAdmin-only Console and HTTP API can preview and apply explicit ordered profile lists independently of the startup flag.

## Extension boundary

### Staged initial startup

Startup always proceeds in phases, so extension announcements and late contributions
can be accepted while dependent resources are prepared. No activation option is required:

```json
{
  "Agentstration": {
    "Bootstrap": {
      "Path": "./bootstrap/profiles",
      "InitialBootstrapEnabled": true,
      "ExtensionDependencyTimeout": "00:10:00",
      "InitialProfiles": ["base"],
      "InitialApplications": [
        {
          "Profiles": ["tenant-resources"],
          "TargetLevel": "/tenants/acme"
        },
        {
          "Profiles": ["workspace-resources"],
          "TargetLevel": "/tenants/acme/workspaces/operations"
        }
      ]
    },
    "Aep": { "Enrollment": { "AutoEnrollmentLevel": "/instance" } }
  }
}
```

`InitialProfiles` target the instance. Each additional application selects profiles
of one scope and an explicit target resolved after topology creation. Scoped
applications use an existing global Platform administrator; the initial topology
may create it first. `InitialApplications` use the same startup sequence as instance profiles.
Profiles that declare `PackInstallation` require a reviewed Pack plan. If startup
encounters such a profile without a completion record, it refuses it with
`bootstrap_pack_declarative_plan_required`. Remove that profile from the startup
configuration, then preview and approve it through **System > Bootstrap profiles**
for the intended Workspace. A historical completion record continues to skip its
exact matching composition.

The sequence is storage, structural preparation, topology, enrollment policies,
required contributions, resolved references, dependent resources, then readiness.
Within each phase, file/profile order remains deterministic. Required extensions
are derived from selected public references and consumed bindings, not a global
list. Unrelated optional extensions do not block startup.

The listener accepts health and `POST /api/aep/enrollments/announce` during this
sequence. `/health/ready` and other operations return 503 until completion.
Application workers start afterward, preserving their original order. A required
extension may therefore arrive after its destination Workspace is created.

The dependency timeout is bounded between one second and thirty minutes and
defaults to ten minutes, allowing recovery of an interrupted automatic assignment
lease. Missing contributions report the profile/file, consumer and public identity;
disabled contributions and ambiguous selectors fail explicitly. Bootstrap can
enable a new Tool when an administrator's selected startup profile explicitly
requires it. Existing Tools keep the operator's enablement decision.

Changing the catalog while startup waits fails the application. Completed topology,
assignments and resources survive retries; the handlers preserve existing state.
Staged startup repeats the idempotent readiness sequence under the initialization
lease even when the durable initialization version is already Ready. New optional
announcements remain eligible for policy-driven assignment after startup.

All standalone startup uses this phased lifecycle. `NoBootstrap` skips initial
profile application without selecting another startup path.
Manual preview stays read-only and reports unavailable dependencies without
enrolling or preparing them. Durable manual progress remains the separate workflow
tracked by issue #871.

### Public extension and contribution references

A `ModelProvider` can select its extension by public AEP identity instead of a
local registration name:

```yaml
definition:
  extension:
    id: Agentstration.Extensions.Foundry
    # instanceId: <stable-installation-uuid> # disambiguates several installations
  contributionId: microsoft-foundry
```

Use either the existing name-based reference or the public selector, not both.
Bootstrap resolves the selector to the enabled registration visible from the
consumer's scope. An enrollment record must be Available. Multiple visible
installations require an explicit `instanceId`; resolution never picks the first.

For an extension-owned resource, use a typed automatic profile binding:

```yaml
definition: # inside profile.yaml
  targetScope: workspace
  bindings:
    - name: search-tool
      targetKind: tool
      extensionTarget:
        extensionId: example.search
        kind: Tool
        contributionId: search
        # version: 1.0.0
```

The consumer uses the existing `{ binding: search-tool }` placeholder at its Tool
reference. Only bindings used by selected resources become extension requirements.
The same replacement works inside a `PackInstallation` binding's `target` while
Pack resources retain their normal ownership. Public contribution bindings cannot
also declare `defaultTarget` or receive a local-name override from the apply API.

A direct structured placeholder is also available:

```yaml
definition:
  type:
    extensionContribution:
      extensionId: example.services
      kind: ConnectedServiceType
      contributionId: example-api
      version: 1.0.0
```

Supported contribution kinds are `Tool`, `ConnectedServiceType`, `StorageType`
and an installed bundle's `DataSourceProfile`. Their binding target kinds are
`tool`, `connectedServiceType`, `storageType` and `dataSourceProfile` respectively.
`ExtensionRegistration` selects the registration itself. Service and Storage Type
placeholders replace the complete native type reference, including UID/version/
digest pins. Ordinary resources authored by Bootstrap keep their declared names
and are referenced normally by later manifests.

Preview is read-only. Missing, disabled, wrong-version or ambiguous contributions
invalidate it with a diagnostic. Resolved identities participate in its digest;
application rejects changed authoritative selections.

### Native catalogue prerequisites at startup

A local profile selected through `InitialProfiles` or `InitialApplications`
can declare `definition.startupAep`. Each entry names an extension and its
catalogue namespace. Specify `instanceId` when several installations could
match in the profile's target scope. Startup waits for the selected enrollment, then uses
the normal approved Bootstrap journal to apply the declared steps in order.

`tools` lists exact contribution IDs that may be enabled when created.
`inactiveTools` creates Tools disabled, for example when a published Store
profile is required for separate activation. `publications` selects either a
Bootstrap `profile` or a native manifest kind by name, release, version and
SHA-256 digest. The digest is the profile's advertised digest or the unit's
content digest. Unit bindings may select a declared Tool or the registration's
ToolProvider. The published `bootstrap-openapi` and
`agentstration-documentation` startup profiles provide complete examples.

Startup limits the plan to the selected publications and their verified prerequisites. Manual
enrollment and catalogue use remain separate operations. Existing application
receipts let startup retain successful effects when it resumes.

### Automatic SharedKeyFile enrollment

Set `Agentstration:Aep:Enrollment:AutoEnrollmentLevel` to `/instance`,
`/tenants/<name-or-id>`, or `/tenants/<name-or-id>/workspaces/<name-or-id>` to
assign verified SharedKeyFile installations without manual scope selection.
UUID-shaped segments select IDs; other segments select exact names. The target
must exist and be active, and a Workspace must belong to the selected Tenant.
Without a configured destination, assignment remains manual.

An instance profile can override the default for one extension or installation:

```yaml
apiVersion: agentstration.io/v1
kind: ExtensionEnrollmentPolicy
metadata:
  name: utilities-enrollment
definition:
  extensionId: Agentstration.Extensions.Utilities
  # instanceId: <stable-installation-uuid> # optional
  autoEnrollmentLevel: /tenants/dev/workspaces/default
```

An installation-specific policy takes precedence over an extension policy, then
the global default. Omit `autoEnrollmentLevel` from a policy to retain manual
assignment for its selector even when a global default exists. Conflicting
selectors are rejected. Policies are instance-owned and create-only; existing
assignments, disabled registrations and explicitly unenrolled installations are
preserved. `SharedKeyFileAllowed: false` cannot be overridden by a policy.
The effective policy is also applied to verified announcements arriving later.

Each extension must still be configured with its own key file, authority URL,
public endpoint and durable installation state. Aspire, Compose or the operator
owns that process and key lifecycle; Bootstrap never launches extensions.

Several installations of one public extension can use independent trusted files
under `Agentstration:Extensions:<extension-id>:Instances:<instance-id>:SharedKeyFile:Path`.
An installation-specific `EnrollmentMode` or `RegistrationName` can also override
that extension's defaults. Default registration names receive an installation
suffix when needed; an explicitly configured name that is already bound to another
installation fails instead of replacing its connection.

Each supported kind is implemented by an `IBootstrapResourceHandler`, which owns its business identity and calls the existing resource boundary. This avoids assuming that all resources use `kind + metadata.name` as their existence key.

Instance profiles declare `ModelProvider` and `RuntimeProfile` resources. `ModelProfile` and `Agent` may be declared at Instance, Tenant or Workspace scope. Workspace profiles support direct editable `ModelProfile`, `Agent`, `Flow`, and `Entry` manifests, with explicit access grants for ancestor dependencies. A Workspace profile can declare `PackInstallation` with a bounded local ZIP source beneath its directory. The interactive preview expands the verified archive into resource roots and pins the selection, destination, and effects in a plan fingerprint. Approve that fingerprint to install the profile through the durable Bootstrap journal under Pack ownership.

An approved Workspace application of verified versioned Pack profiles records the archive release and digest, selected variant, enabled profiles, and latest deployment revision in its plan. Preview only reads those records. Execution starts a native deployment attempt under the approved application lease and assigns management authority to the selected Pack profile for its exact supplied resources. Borrowed dependencies keep their native ownership. Existing managed resources can be retained when their native revision and the recorded profile materialization match.

Connected Service discovery records the native discovery attempt, its Flow run, and the declared operation revisions. Data Source query exposure records the default query, its immutable publication, and the Tool and published ToolSet revisions. These effects use the native resource families. After the last receipt has been checkpointed, the deployment can become active. A failed or cancelled attempt preserves the prior activation and its inventory. A `PackInstallation` declaration requires an approved Bootstrap plan, including when its ZIP is bundled in a local or Source profile.

### Agent generation preparation

After creating an Agent, Bootstrap prepares its immutable executable revision
through the Agent family service, using the exact ownership scope and generation.
This is the preparation performed by the Console's **Apply generation** action;
it does not start an extension process, create a server-hosted deployment or run
model inference. A preparation failure fails the Bootstrap resource application.

Reapplication preserves the saved Agent definition and ETag. It may finish a
missing initial revision only when the saved generation is still `1` and the
saved definition exactly matches the selected Bootstrap definition. This also
repairs unchanged Agents created by older Bootstrap versions. Existing revisions
are reused. A changed manifest or a later manually edited generation is not
activated automatically; use the ordinary explicit Apply action for those cases.

## Flow authoring requirements

Bootstrap Flow manifests use named `output` steps for every terminal result. Manifests must not use the removed, unreleased `failure` step. Declare at least one successful output and one error output; `completed` and `error` are the recommended names. An error output declares `outcome: error` and should provide a stable code, message, and an `outputMapping` when the failure payload must be preserved.

Every Agent and Tool step exposes `success` and `error`; both paths must be connected. Every Flow-call step must likewise connect each named error output declared by the called Flow, using that output name as the transition event. Put referenced Agents and child Flows earlier in lexical profile order than their consumers.

```yaml
steps:
  - { type: agent, name: answer, agent: { resourceId: support-agent } }
  - { type: output, name: completed, outcome: success, outputMapping: "${transition.output}" }
  - { type: output, name: error, outcome: error, code: SUPPORT_FAILED, message: The support Agent failed., outputMapping: "${transition.output}" }
transitions:
  - { id: answer-completed, fromStep: answer, event: success, toStep: completed }
  - { id: answer-error, fromStep: answer, event: error, toStep: error }
```

The empty Flow template already supplies both terminal outputs. In the visual Designer, adding an Agent, Tool, or Flow call automatically connects its conventional `error` event to the first error terminal when one exists. Bootstrap preview and Flow validation reject missing required error paths.

## Complete local Bootstrap with an external extension

The versioned `bootstrap-openapi` example enrolls an externally started OpenAPI
extension, then applies its exact Tool, ToolSet, Flow and Data Source Profile
selections through Bootstrap. It creates a published ToolSet and a Data Source
using that profile. The
`bootstrap-workspace-example` profile creates a published, active echo Flow and
Entry in the explicit `dev/default` Workspace. Creating these resources does not
contact `example.invalid` or execute upstream discovery.

### Compose

From the repository root, use the opt-in overlay on the deterministic topology:

```sh
docker compose -f deploy/compose/base.yml -f deploy/compose/bootstrap.yml config --quiet
docker compose -f deploy/compose/base.yml -f deploy/compose/bootstrap.yml up -d --build
curl --fail http://localhost:5080/health/ready
```

The overlay selects `development` and `bootstrap-openapi` at instance scope,
then `bootstrap-workspace-example` at `/tenants/dev/workspaces/default`. It uses
the public disposable Development account `admin / admin`. Use a separate
Compose project and configure a real administrator password before adapting this
example to another environment. The overlay adds an independent key volume for
the OpenAPI extension, read-only key mounts on both sides, and persistent writable
installation state. All Compose extension services now announce themselves using
SharedKeyFile; assignment remains manual unless an automatic policy is enabled.

Health becomes live while required contributions are still pending. Readiness
and normal APIs remain unavailable until the full Bootstrap completes. An
extension may start after the server; no dependency on server readiness is needed
for its announcement. Compose, Aspire, or the operator owns the extension
process. Bootstrap does not install, launch, restart, or supervise it.

Stop and restart the topology without deleting volumes to retain installation
IDs, keys, enrollment records and resources. Reapplication is create-only and
keeps user changes. Do not run `down --volumes` when testing recovery. Rotating a
key or replacing installation state is an explicit operator enrollment action;
an existing identity is never inferred from a new key or process endpoint.

### Aspire

For the complete repository-owned example, use the explicit opt-in launch profile:

```sh
dotnet run --project src/Agentstration.AppHost --launch-profile https-BootstrapExtensions
```

Aspire starts OpenAPI externally, provisions its key and durable installation
state, and forwards the same catalog and scoped applications as Compose. The
existing `https` and `https-NoBootstrap` profiles retain their PairingCode/manual
settings. For a separately managed external extension, configure trust explicitly
and select SharedKeyFile mode rather than relying on those default profiles.

AppHost forwards dependency timeouts, AEP descriptor discovery settings, ordered scoped `InitialApplications`,
effective enrollment mode gates, `AutoEnrollmentLevel`, and external extension
trust metadata. Its launch profile still owns catalog path resolution and initial
activation, and its generated key files remain authoritative for bundled
extensions. Configure the following keys in AppHost configuration (environment
variables use double underscores in place of colons):

```json
{
  "Agentstration": {
    "Bootstrap": {
      "ExtensionDependencyTimeout": "00:10:00",
      "InitialProfiles": ["development", "bootstrap-openapi"],
      "InitialApplications": [{
        "Profiles": ["bootstrap-workspace-example"],
        "TargetLevel": "/tenants/dev/workspaces/default"
      }]
    },
    "Aep": {
      "EnrollmentMode": "SharedKeyFile",
      "Enrollment": { "AutoEnrollmentLevel": "/instance" },
      "Discovery": { "Timeout": "00:05:00", "RetryCount": 2 },
      "Transport": {
        "AllowedHttpHosts": ["localhost"],
        "AllowedPrivateNetworkHosts": ["localhost"]
      }
    },
    "Extensions": {
      "Agentstration.Extensions.OpenApi": {
        "EnrollmentMode": "SharedKeyFile",
        "SharedKeyFile": { "Path": "/absolute/path/to/openapi.key" }
      }
    }
  }
}
```

Start the OpenAPI extension separately with `Aep:EnrollmentMode=SharedKeyFile`,
`Aep:SharedKeyFile:Path` pointing to that same key file,
`Aep:SharedKeyFile:AuthorityUrl` pointing to the orchestrated server's HTTP
endpoint, `Aep:SharedKeyFile:PublicEndpoint` pointing to its own reachable
endpoint, and a durable `Aep:SharedKeyFile:StateFile`. For local HTTP, explicitly
set `Aep:SharedKeyFile:AllowInsecureHttp=true`. `OpenApi:AllowedDomains` can remain unset
for enrollment; a fresh installation denies outbound destinations until an allowlist
is applied through Extensions or Bootstrap. Use stable externally advertised
ports when retaining an installation across orchestration restarts. Start AppHost
with a Bootstrap-enabled profile and override the ordinary profile's PairingCode
mode with `-- --Agentstration:Aep:EnrollmentMode SharedKeyFile`. `https-NoBootstrap` continues to
skip initial application while retaining the same phased host lifecycle.

Existing manually assigned PairingCode and SharedKeyFile installations remain
valid. Keep automatic enrollment unset to preserve manual assignment. Startup
always uses the phased lifecycle, waiting only for contributions selected by the
enabled initial applications. Existing installations are not moved when a default or manifest
policy changes.

### Migrating legacy endpoint discovery

Disable `Agentstration:Extensions:DiscoverOnStartup` before switching an existing
connection to extension-initiated announcements. Retain its `RegistrationName`,
public extension ID, exact scope, endpoint and SharedKeyFile trust mapping; use an
explicit policy for that same scope. A matching enabled registration is reused.
A disabled registration fails with `registration_disabled` and is never enabled
by automatic assignment. Existing closed enrollment records remain closed.
Inspect differing endpoints or scopes before enabling the policy; choose an
explicit registration name to reject collisions rather than creating a distinct
installation registration. Do not run legacy discovery alongside this migration,
because its configuration synchronization remains a separate operator action.

### Reproducible executable check

After a Release build, run the repository-owned process smoke check:

```sh
python3 scripts/bootstrap/test-external-enrollment.py
```

It uses fresh temporary SQLite stores and a generated key, starts Web before the
external OpenAPI host, checks the readiness/API barrier, verifies contributed and
ordinary resources, then restarts both processes using the same state and checks
installation, assignment and resource preservation. It requires no live model,
upstream API or Docker. Logs stay in the printed temporary directory. The
functional integration suite separately covers missing contributions, timeouts,
partial provisioning failure, unrelated absent extensions and catalog changes.

## Ollama instance, Tenant and Workspace example

The repository includes a complete local example using `qwen3:1.7b`:

| Profile | Target | Result |
| --- | --- | --- |
| `development` | Instance | Disposable `admin / admin` account, Tenant `dev`, Workspace `default` and navigation default |
| `ollama-instance` | Instance | SharedKeyFile enrollment override for `Agentstration.Extensions.Ollama`, `bootstrap-ollama` Model Provider and an explicit provider grant to `dev` |
| `ollama-tenant` | `/tenants/dev` | `ollama-chat` Model Profile (`qwen3:1.7b`, temperature `0.2`) and a grant to `dev/default` |
| `ollama-workspace` | `/tenants/dev/workspaces/default` | `ollama-assistant` Agent, with French instructions and no Tools |

The Agent references the Tenant Model Profile by its ordinary name and the
instance `maf-builtin` runtime. Platform provisioning already shares this runtime
with business Workspaces. A Model Provider is instance-owned; visibility alone
does not authorize its use by a Tenant. The example therefore declares each
required `discover`/`use` grant explicitly, without granting another Tenant or
Workspace access.

### Start with Aspire

Start Ollama locally and obtain the model first:

```sh
ollama serve
# In another terminal, once Ollama is listening:
ollama pull qwen3:1.7b
dotnet run --project src/Agentstration.AppHost --launch-profile https-BootstrapOllama
```

If Ollama already runs as a service, keep that process and run only the pull and
AppHost commands. AppHost uses `http://localhost:11434` by default; configure
`Ollama:Endpoint` for another server. AppHost starts the existing Ollama AEP
extension externally and provisions its shared key and durable installation ID.
Only Ollama has an automatic enrollment override in these manifests. The other
bundled extensions can remain pending without blocking this Bootstrap.

Use the public disposable Development account `admin / admin` to inspect the
instance provider, the `dev` Model Profile and the `dev/default` Agent. The
bootstrap creates configuration and does not download model weights or execute
inference. The model name can be changed in
`deploy/bootstrap/profiles/ollama-tenant/10-model-profile.yaml` before the first
application; pull that model on the configured Ollama server as well.

### Start with Compose

The overlay reuses the existing Ollama topology, including its worker, per-extension
key volumes and installation state:

```sh
docker compose -f deploy/compose/ollama.yml -f deploy/compose/bootstrap-ollama.yml up -d --build ollama
docker compose -f deploy/compose/ollama.yml -f deploy/compose/bootstrap-ollama.yml exec ollama ollama pull qwen3:1.7b
docker compose -f deploy/compose/ollama.yml -f deploy/compose/bootstrap-ollama.yml up -d --build
curl --fail http://localhost:5100/health/ready
```

The default HTTP port is `5100` and may be overridden by
`AGENTSTRATION_HTTP_PORT`. Retain data, key and installation volumes on restart.
Use these Development credentials only for this local fixture.

### Bootstrap access-policy declarations

An access declaration is local administrative Bootstrap input. It creates the
existing UID-bound access overlay; it is not an exported overlay or a Pack
resource. Managed bundle contexts are rejected in preview and apply. The resource belongs to the current profile target. Place its manifest
before the policy, and apply the owner's profile before any descendant consumer:

```yaml
apiVersion: agentstration.io/v1
kind: ResourceAccessPolicy
metadata: { name: bootstrap-ollama-to-dev }
definition:
  resource: { kind: ModelProvider, name: bootstrap-ollama, namespace: default }
  grants:
    - targetLevel: /tenants/dev
      actions: [discover, use]
      includeDescendants: false
```

`targetLevel` uses the same active name/ID selectors as initial applications.
Only descendants of the owning profile target are valid; self, sibling, ancestor,
unknown and cross-Tenant targets fail. `includeDescendants` is optional and defaults
to false. Bootstrap resolves the resource UID and current generation/version on
the server and writes through the existing authorized, audited access-policy
service. Preview performs no writes.

An existing overlay is skipped, including a policy whose grants were revoked.
Bootstrap never merges or replaces it. Change an existing resource or policy
through its ordinary administration boundary; editing an already-applied manifest
does not reconcile it. Installing or starting an extension or downloading a model
remains the external orchestrator/operator's responsibility.

The offline real-process check for this example is:

```sh
python3 scripts/bootstrap/test-external-enrollment.py --example ollama
```

It starts the actual Web and Ollama extension hosts, waits for SharedKeyFile
enrollment, checks the instance provider, Tenant model and Workspace Agent, then
restarts both processes with retained identities. It uses a local deterministic Ollama HTTP fixture for model discovery; no live Ollama backend, model weights or inference are required.


### Required models and responsive administration

The extension's transport credential remains private to its registration scope.
A Tenant or Workspace using a shared instance Model Provider does not need a
discover/use grant on that credential. The AEP adapter resolves it in a narrow
infrastructure context, retaining the Secret's explicit registration consumer,
ancestry and use-policy checks, then restores the caller before sending HTTP.
This does not grant infrastructure access to provider Value Bindings or to the
rest of inference. Missing or unauthorized credentials still fail before transport.

Staged startup queues Model Provider discovery before applying dependent Model Profiles.
Each Model Profile requires its exact external model identifier, including its tag;
a different installed model does not satisfy the dependency. Existing create-only
profiles retain their saved definition and are checked against that definition.
A required provider gets an immediate initial attempt even if a previous process retained a later retry deadline. Subsequent failures respect the discovery retry delay.
Only providers needed by the selected profiles consume this wait. Optional providers
are reconciled independently by the background discovery worker.

`Agentstration:Bootstrap:ModelDependencyTimeout` bounds each required profile's
wait (default `00:02:00`, allowed one second to thirty minutes). Aspire forwards
this option. For example:

```json
{
  "Agentstration": {
    "Bootstrap": {
      "ModelDependencyTimeout": "00:02:00"
    }
  }
}
```

After topology and enrollment-policy setup, login is available to global Platform
administrators while dependencies wait. Local login, Console BFF session issuance
and validation, enabled OIDC sign-in, and retained authenticated sessions enforce
this temporary admission rule. Workspace administrator membership alone is
insufficient. Ordinary admission resumes at startup readiness.

The post-authentication gate checks retained user sessions before considering
public endpoint metadata or session exit. A path prefix such as `/_blazor` or
`/api/auth` cannot exempt a protected endpoint. Trusted BFF transport is identified
by its verified workload authentication scheme; local session issuance and
validation still apply the administrator admission policy. Startup navigation uses
local redirects, with both return destinations and deployment path prefixes
validated before generating browser URLs.

Browser entry after sign-in opens `/startup/progress` instead of the partial
Console overview. The shared StepProgress component displays the coordinator's
four actual stages: instance structure, required extensions/contributions,
resources/dependencies, and finalization. Its selected panel follows the active
stage until the administrator selects another stage; following can be resumed.
Model/provider details are activity data in the generic resource panel. No panel
is specific to an extension or provider implementation.

The page and permitted resource consultations use the existing Console frame,
navigation and scope selector. A persistent preparation notice links back to
progress, while the layout adapter avoids operational dashboard statistics.
Command search remains disabled until readiness. The initial overview still
opens progress, and execution/unsupported mutations remain fenced. Changing the
consulted scope never changes a Bootstrap target. Stage completion and resource
outcomes use the same visual primitives as other pages.

The page reads `GET /api/bootstrap/startup` every two seconds. This PlatformAdmin
endpoint returns an attempt identity, revision, stage states, safe dependency
identities and resource outcome counts. It exposes no raw exception, credential,
manifest content or server file path. `GET /api/bootstrap/startup/admission` is an
authenticated readiness-only probe used by Console routing. Both endpoints are
non-cacheable and observe local state without contacting a provider or provisioning
business resources. The anonymous `/startup/ready` login-availability probe remains
empty and unchanged.

The progress tree includes only resource families present in the selected startup
profiles. Structural resources, enrollment policies and required contributions
are tracked alongside dependent application resources. Expanding a stage shows
its actual kinds and processed/total counts; absent kinds are never rendered as
`0/0`. Grouping is presentation only and does not reorder dependency execution. Consecutive
resources of the same kind form an ordered group; a later access-policy block has
its own stable group identity, rather than sending progress back to an earlier
policy group. Completed preparation groups fold automatically and can be reopened.

`GET /api/bootstrap/startup/resources` is PlatformAdmin-only and requires the
current `attemptId`. Optional `stepId`, `kind`, `groupId`, `state`, `search`, `offset` and
`limit` select a bounded server page (25 by default, at most 100; search at most
128 characters). A previous attempt returns 409. The overview snapshot carries
family summaries, never all resource rows. Each row identifies its profile,
source document and logical target and reports created/already-present/conflict,
waiting/failure or blocked outcomes. Expand a row for the operations actually
observed, including Agent definition/generation preparation. Observations retain
no manifest body, secret value or arbitrary provider exception. Repeated waits
update one bounded operation fact rather than appending an unbounded event log.
These startup details remain process-local and restart with the current attempt;
durable manual application history remains a separate contract.

For a blocked, unapplied initial Model Profile, **Change provider or model** opens
a form in the progress panel. Choices use cached inventory and the original
profile owner's provider access rules, regardless of the currently selected
Console scope. **Apply and resume** submits a versioned substitution; the service
revalidates provider identity, model availability and profile settings. A stale
selection returns 409 instead of racing resource creation or another operator.
The same profile name and ownership remain in place for dependent Agents.

`GET /api/bootstrap/startup/resources/{resourceId}/model-options` requires the
current `attemptId`; optional `providerName` and `providerNamespace` select cached
model choices. `POST /api/bootstrap/startup/resources/{resourceId}/model-substitution`
accepts `attemptId`, `version`, an exact Instance `provider`, `providerUid` and
`model`, returning 202. Both operations require a Platform administrator. Opening
the form never initiates provider discovery or downloads a model.

Accepted substitutions are retained under `Data:Directory/bootstrap-model-overrides`
using atomic, source-digest-bound records containing only provider/model choices
and their actor/time. Source manifests and credential values are not copied or
rewritten. A changed source invalidates replay, and a replaced provider requires
reselection. If the model wait already failed, applying a valid correction starts
a new attempt under the retained initialization lease; create-only replay retains
existing resources. Other failures can still require an instance restart. Rows
show the accepted substitution separately from actual application outcomes. See
[ADR-0247](../decisions/0247-bootstrap-model-substitutions-preserve-plan-and-owner.md).

A reload reconnects to the current process-local attempt. Transient read failures
retain the last snapshot and polling resumes automatically. At readiness the page
keeps the completed results visible and stops polling. An explicit **Open Console**
action opens a validated local return destination; completion never navigates away
from the results automatically. These observations are not a durable
startup journal or the manual Bootstrap application history. Startup readiness
remains false until finalization. Worker communications open after structure
creation, before the explicit built-in-resource and extension-contribution phases.
A compatible Worker is required only by an instruction that needs execution;
purely declarative profiles complete without one.

Administrators can still open provider/profile/extension repair pages with existing
authorization and scope checks. Health readiness and ordinary execution routes
remain unavailable. Authenticated AWP communication is admitted so Bootstrap can
run discoveries through the normal durable Flow/Worker path. Atomic claims admit
only server-selected Bootstrap assignments until final readiness; older pending
work, recovery workers and Quartz scheduling remain suspended. Provider discovery
runs independently of this fence. See [ADR-0253](../decisions/0253-initial-bootstrap-admits-its-own-worker-assignments.md)
and [ADR-0244](../decisions/0244-authenticated-startup-progress-and-admission.md).

If the deadline expires, the diagnostic identifies the profile, provider and exact
missing model. The staged listener remains available for administrative repair;
readiness stays false. Correct the saved provider configuration or install the
required model upstream, inspect its discovery state, then restart the authority
to retry Bootstrap. No model is substituted or downloaded automatically. Manual
Bootstrap preview remains read-only and does not wait for upstream discovery.

## Durable manual application and progress

`POST /api/bootstrap/applications` returns **202 Accepted** after persisting an
application, with its stable URL in `Location` and its initial state in the body.
Follow `GET /api/bootstrap/applications/{applicationId}` until `definition.status`
is terminal. The ordinary Console HTTP timeout does not limit resource execution.
Target, permission, catalog digest and resource validation are checked again by
the processor before mutation; a rejected preview can therefore become a failed
accepted application. Initial startup bootstrap retains its synchronous behavior.

Supply a GUID `requestId` with the application request. Retries with the same
actor, selection and digest reuse that identity, including after completion.
Reusing it for different input is rejected. A duplicate active selection from the
same actor also follows the existing application. To intentionally reapply after
completion, preview again and use a new request identity. At most 16 manual
applications may be pending or running in the authoritative process.

The Console at `/settings/bootstrap` displays processed/total resources, the current
resource when available, and created, skipped, conflict and failed counts. Refresh
loads retained applications and resumes observing active ones. The application
identity is pinned in the page URL, so a newer application from another action or
administrator does not replace the selected application after reload. A temporary network
failure reconnects to the same identity without submitting again. Progress is
persisted at resource boundaries. It stores resource identifiers and outcomes,
never manifest bodies or resolved Secret/Parameter values.

The Console can inspect each original profile YAML file from preparation, preview,
the application's preparation step, or a startup resource's operation details.
The read-only viewer includes `profile.yaml` and every selected `.yaml`/`.yml`
resource file, including nested paths and every document in a multi-document file. It preserves
authored `valueFrom.configuration` and reference markers: no configuration value
is substituted. It reads the current catalogue, not an archived application
snapshot. An existing preview digest is checked before displaying its source;
when that catalogue changes, review a fresh preview before applying it.

`POST /api/bootstrap/profiles/files` accepts a `profile`, optional `file`, optional
pinned `source` selection and optional `expectedDigest`. Without `file`, it returns
the permitted filenames and profile digest; with `file`, it also returns the
original YAML. The endpoint is Platform-administrator-only, including while
startup waits, sends `Cache-Control: no-store`, retains catalogue size/link checks,
and accepts only exact relative names from the profile’s manifest list.

Startup contribution rows retain their own expected extension ID, optional
installation ID, contribution kind/ID/version and consuming resource. Operation
details distinguish an unavailable extension from an unavailable contribution;
they remain inspectable when another dependency becomes the active wait. Extension
startup and enrollment still happen through their normal deployment mechanisms.
The progress view opens the first unresolved dependency in plan order and places
its expectation directly inside that resource's operation details. Model waits and
their correction controls use the same row placement. Selecting or closing a row
pauses automatic following; polling preserves that choice until following resumes.
When a failure stops the plan, unopened resources are marked blocked rather than
failed. Their operation details show the shared causal diagnostic and log reference,
with the failing resource's identity when available. Initial discoveries run under
an authorized Platform administrator created or retained by the structure phase.
Their expanded resource rows show the expected Runtime capability, deadline,
elapsed stage time and scoped Flow Run link. Missing Workers produce a bounded
wait; timeout or cancellation prevents dependent creation. Attempt-bound admission
is revoked on failure or retry, and create-only replay reuses materialized results.
An explicit new application skips previously failed/cancelled discovery attempt
keys, resumes an unfinished attempt and preserves successful discovery evidence.
A failure in the current application stops it without an automatic retry loop.

`POST /api/bootstrap/applications/{applicationId}/cancel` requests cooperative
cancellation. Already-created resources remain. The current resource may finish
before cancellation takes effect. History distinguishes `succeeded`,
`partiallyApplied`, `failed`, `interrupted` and `cancelled`. Process shutdown or
restart interrupts active applications rather than replaying uncertain side
effects; review history and preview again before explicitly reapplying. These
operations retain the Platform administrator requirement and explicit target
validation. The Bootstrap processor assumes one active authoritative process;
this is not distributed multi-replica scheduling.

### Reusable offline load profile

The catalog includes the explicitly **TEST ONLY** `load-test` profile: 512
Tenant-scoped integer Parameters named `bootstrap-load-test-001` through
`bootstrap-load-test-512`. Choose a disposable Tenant explicitly. This profile
requires no model provider, Secret, network, Docker or cloud account, and no
standard launch profile applies it automatically. Preview is read-only; subsequent
applications skip existing addresses and preserve changes. Builds do not generate
its manifests. See [the fixture notes](https://github.com/gbaudrit/agentstration/blob/main/deploy/bootstrap/profiles/load-test/README.md)
and [ADR-0246](../decisions/0246-bootstrap-applications-run-independently-of-http.md).

Duration depends on storage and hardware. The regression test holds a local handler
for 16 seconds (beyond the ordinary 15-second request budget), closes the initiating
client after acceptance, then verifies live durable progress, duplicate requests,
completion and idempotent reapplication of all 512 committed resources.


### Bootstrap catalog and manual application presentation

The Bootstrap section uses the shared resource-list layout with catalog metrics,
search, a scope filter and exact local paging of the already-loaded authorized
catalog. Selection order, target/bindings, side-effect-free preview and explicit
confirmation of that preview are retained. Preview results are paged at 25.

After submission, StepProgress displays preparation and ordered resource groups
inside the same Bootstrap section. Its summary cards precede the step panels.
Applications retain their ordered resource identities so pending groups survive
reload without another preview or submission. Only names/kinds and relative source
identities are added to history, not resource bodies or secrets. Older applications
without this optional plan show only observed resources and say so explicitly.
Application cancellation and audit details keep their existing authority and scope.


### Manual plans with per-profile targets

The Console preparation screen accepts profiles at different levels, each with
its own target. Server-defined order is Instance → Tenant → Workspace; ordering
within a level is preserved. Configuration of the catalog opens independently.
Preview replaces the preparation screen, and confirmed application opens the
shared progress component independently of the catalog. Back retains in-memory
choices; any edit requires a new preview. Reloading an application resumes the
same persisted identity. Preparation/preview drafts are not persisted.

The existing preview and application routes also accept `applications` instead of
legacy `profiles`/`target`/`bindings` fields:

```json
{
  "profiles": [],
  "applications": [
    { "profile": "topology" },
    { "profile": "tenant-settings", "plannedTarget": { "tenantName": "example" } },
    { "profile": "workspace-resources", "plannedTarget": { "tenantName": "example", "workspaceName": "default" } }
  ]
}
```

The actual scopes come from each profile descriptor, not caller-supplied scope
values. `target` with exact `tenantId`/`workspaceId` selects existing topology;
`plannedTarget` names topology declared earlier in the selected plan. Bindings
belong to their own application item. An optional binding `targetProfile` refers
to a preceding producer's declared resource and resolves its real owner after
topology creation. The binding-target route accepts the same `applications` list
plus `consumerProfile` for these planned choices.

Preview returns ordered per-profile targets and explicitly marks deferred semantic
validation when topology or dependencies are not available yet. Those checks run
before applying the profile; preview never writes topology or invents IDs. Missing,
inactive, foreign-Tenant and operational targets fail validation. Confirmation pins
the whole plan digest; application still returns 202 and one durable ID/request
identity. The background worker executes the plan sequentially and reports safe
profile/target identities through existing progress/history. Model requirements
reuse the existing dependency barrier. A failure or cancellation stops subsequent
work and retains resources already created; no rollback is promised.

The limit remains 16 unique local profiles per plan. Legacy homogeneous selections,
exact Source profile selection and historical records remain compatible. Local and
Source profiles cannot be mixed. See [ADR-0248](../decisions/0248-manual-bootstrap-plans-preserve-profile-targets.md).

### Following progress and inspecting failures

Initial startup and manual application opt into the shared StepProgress viewport
layout. Desktop panes use the remaining screen height and scroll independently;
following keeps the current step and resource visible, including its bounded page.
Filtering, paging or inspecting another step pauses following; scrolling alone keeps it enabled. The
existing follow command resumes it. Startup resource queries optionally accept
`followResourceId` to return the bounded page containing that matching resource;
filters, group, attempt and administrator authorization still apply.

Manual applications retain optional per-resource and aggregate `failure` metadata:
a bounded category/reason code and a generated diagnostic identity that appears in
sanitized server logs. Initial snapshots and resource observations expose the same
safe diagnostic while the process runs. Native validation codes are retained where
available; arbitrary exception messages, provider bodies, manifest contents and
secret/parameter values are excluded. The Console explains common dependency and
publication failures, highlights the failed group and preserves preceding outcomes.
Older history without diagnostic metadata explicitly states that the precise cause
was not recorded. This additive JSON change needs no relational migration and does
not introduce rollback or durable initial-startup history.

Initial progress automatically returns to following when an observed dependency
wait ends and Bootstrap resumes applying resources. Scrolling a pane does not
disable following. Selecting a different step or using resource filters/paging
pauses inspection temporarily; resuming following clears those filters so they
cannot hide the current resource. Terminal failures retain their diagnostic view.

## Configured resource graphs and operation discovery

The opt-in [Nantes - Alertes profile](https://github.com/gbaudrit/agentstration/blob/main/deploy/bootstrap/profiles/nantes-alertes/README.md)
is an Instance example available from `/settings/bootstrap`. Select an existing
PostgreSQL connection or apply `nantes-postgresql` first to configure one.
The two Data Sources and their combined Projection use local content Storage.
The profile also configures JSONB Storage for a separate structured ingestion workflow.
A Schema may declare `definition.publishVersion`; publication delegates to the normal
immutable Schema service.

Declare `StoreProfileDefinition` and `Knowledge` publications before their
`KnowledgeBinding`. Preview checks each unit's `storePolicy.minimumRemoval`
against the selected profile, including a profile planned in the same application.
For local content Stores, `activeData` requires `local-content` version `1.1.0`
and the `store.delete` operation alongside `store.ensure`. If preview cannot verify
a required removal guarantee, resolve the Storage dependency before applying the binding.

An Agent can select a published Knowledge binding by resource name and Knowledge
version. Each operation selection names the Knowledge unit key and the approved
offer name. Declare the Agent after the binding and its `toolOffers`. Optional
requirements can omit their binding and selections. `contextProviders` selects
already published providers by name on the same binding.

```yaml
knowledgeRequirements:
  - key: investigation
    required: true
    binding: { name: investigations-local }
    version: 1.0.0
    operations: [{ unit: documentation, name: list }]
privateStoreRequirements:
  - key: notes
    knowledgeKey: investigation
    profile: { name: investigation-content }
    version: 1.0.0
    policy:
      visibility: private
      lifetime: contextual
      contextScope: runtimeRun
      isolation: perInitiatorRun
    operations: [{ operation: list, profile: asc.content/1, profileVersion: 1.0.0 }]
```

Relative references resolve in the Agent's scope and namespace. Use an explicit
`scopeRef` and namespace to select an existing authorized resource elsewhere.
The Agent pins the resolved publication, binding, unit identifiers, Tool offer
and Store profile. Bootstrap preserves the binding identifiers on reapplication.
Admission resolves the Store once it has the required context and origin.

For a Data Source unit, `useDefaultQueryTool: true` selects the exact exposed
default Query Tool for that source. Declare the unit with the native `query`
operation and place `DataSourceQueryExposure` before the Knowledge binding.
Preview can defer resolution until that exposure is applied. Bootstrap records
the resolved Tool reference in the binding and compares it on reapplication.
Use `publishedQueryTool` to select an explicitly published custom Tool.

For direct acquisition in the Data Source's own execution scope, declare
`{ operation: acquire }` on the unit and its binding. Select it explicitly
in `toolOffers`, then select its reviewed name on the Agent. No Query Tool
is required. For the offline investigation profile, the binding entry is
`{ unit: reference-feed, operation: { operation: acquire } }` and the Agent
selection is `{ unit: reference-feed, name: acquire }`. Review and admission
do not start the Flow. A deferred call uses the saved parameters and current
permissions. It returns only the success status and artifact count. Sources
that require a discovery target cannot be selected this way.

A `Projection` names its Data Sources and published Flow. For a structured output,
give it the same `materializationBinding` declaration used by a structured Data
Source. Select the destination Store and adopted `modelVersion` alongside the
named materialization and its publication version. The mapping determines the
target EntitySet. Declare any new destination and mapping before the Projection.

Add a `StoreProducerBinding` after the structured Data Source or Projection to
configure refresh and reserve the producer's EntitySet.

```yaml
apiVersion: agentstration.io/v1
kind: StoreProducerBinding
metadata: { name: rss-articles-producer }
definition:
  store: { name: rss-2-0-articles }
  producer: { kind: DataSource, name: rss-2-0-actualites }
  modelVersion: 1.0.0
  entitySet: RssItems
  freshness: { maximumAge: '01:00:00', refreshOnDemand: true }
```

The Store belongs to the Bootstrap target scope. The producer's compiled
destination and mapping must match the adopted model and declared EntitySet.
Bootstrap checks overlapping write scopes and preserves the existing receipt on
reapplication. Change existing configurations through the corresponding resource
management service.

The [Nantes RSS, OpenAPI and Knowledge profile](https://github.com/gbaudrit/agentstration/blob/main/deploy/bootstrap/profiles/rss-2-0-complete/README.md)
materializes both sources in separate Stores backed by PostgreSQL JSONB. It
publishes a Knowledge definition with one unit per source and an Agent using
both query offers, a local Ollama model and the installed Hindsight recall profile.

A `StoreToolActivation` document can enable a discovered extension Tool
for an operation of an exact published Instance Store Profile. Declare it after
the Store Profile publication. Bootstrap verifies the operation mapping, Tool
schema, and ownership by the profile's extension before enabling the Tool.
An already enabled Tool is skipped. Calls still require an admitted Store binding.

For an approved declarative application, set `declarativePlanOptions.activateStoreTool`
with `mode: explicit` and an effect budget of at least one. Supply the physical
Instance `StoreProfileVersion` address, its `profileUid` and `profileDigest`,
and the exact operation. Supply `operationProfile` and `operationProfileVersion`
together for an ASC-profile operation. Use this selection without profile roots
or a composition. Bootstrap resolves the Tool from the installed extension
mapping, and the preview contains one update to that Tool.

Approval binds the native Tool revision, the installation, the provider
and the operation mapping. The worker checks these again before applying the
update. If the Tool is already enabled, preview refuses the selection. If
the application loses its result, the worker can confirm the write from the
receipt saved in the same Tool revision. Recovery stops for reconciliation
if a subsequent change has replaced that revision.

A `DataSourceQueryExposure` declares the initial exposure of the default `get`
Query as a Tool. Its metadata name and namespace identify the Data Source in
the application target. Declare it after the enabled, queryable Data Source.

```yaml
apiVersion: agentstration.io/v1
kind: DataSourceQueryExposure
metadata:
  name: nantes-metropole-alertes
definition: {}
```

Bootstrap uses the source's adopted contract to create and publish the default
Query if needed. It exposes the published Query through the normal Tool service,
which manages the source's ToolSet. An enabled exposure in the published
ToolSet is skipped on subsequent applications.

`resourceRef` is accepted only at typed Bootstrap revision fields:

```yaml
dataset:
  storage:
    resourceRef: {name: nantes-alertes-content}
  rule: {read: true, write: true, list: true, stat: true, prefix: ""}
  acquisition:
    operation:
      resourceRef: {name: nantes-operations, output: alertes}
    parameters:
      path: {dataset_id: 244400404_alertes-notifications-nantes-metropole}
      query: {limit: 20}
```

The default namespace and logical scope are the consuming resource's application
target. `namespace` and `scopeRef` are explicit selectors, subject to normal family
permissions. Missing, wrong-kind, ambiguous and unsupported forward references fail.
Type selectors also require `version`; extension-owned types continue to use
`extensionContribution`. Storage `connectedService.resourceRef` resolves its exact
revision and type; each explicit `{requirementId, exportName}` mapping resolves the
complete authoritative export descriptor.

This example stores content directly. Structured ingestion instead uses
`materializationBinding` with the selected Store and adopted model. A Storage
manifest with `definition.collections` fails preview with
`bootstrap_storage_collections_require_store`, even for an empty list.
A dataset with `documentCollection` or `documentCollectionUid` fails with
`bootstrap_dataset_collection_retired`. See [updating existing configurations](storages.md#updating-existing-configurations).

An explicit `ConnectedServiceOperationDiscovery` instruction declares
`connectedService: {resourceRef: {name: ...}}` and an `operations` array of
`{name, selector, enabled}`. Selectors match protocol fields exactly (`operationId`,
`method`, `path` or HTTP `endpoint`, optionally `responseStatus` and
`responseMediaType`). An output alias does not rename an operation. Only an
unambiguous, available, read-only operation can satisfy acquisition. An already
modified/disabled operation is retained for explicit operator review.

Preview never invokes discovery. Rows identify deferred contract/parameter checks
when earlier dependencies have not yet materialized. Execution validates resolved
native definitions before creating consumers, stopping after the first failure.
Discovery-bearing profiles support both initial Bootstrap and manual application.
Their compatible Worker can connect before readiness, and only Bootstrap-owned
assignments are admitted during initialization. Successful prerequisites remain
after a partial application.

Ordinary literal fields may use an initializer wrapper:

```yaml
literal:
  valueFrom:
    configuration: Agentstration:Bootstrap:Parameters:NantesPostgreSqlPort
    type: integer
    default: 5432
```

`type` supports string, integer, number, boolean, object and array. A nonempty
configured value is parsed/validated as that type; an authored ordinary default is
used only when configuration is absent/empty. A Secret's top-level
`valueFrom.configuration` must use `Agentstration:Bootstrap:Secrets:*`; it has no
plaintext manifest default. Values are evaluated on the authoritative server using
normal IConfiguration precedence. Reapplication never rotates a configured Secret.

Preview exposes `inputs` containing profile/resource/key, type, protection,
availability and logical creation scope, without resolved values. Preview/apply
requests accept optional application-local `inputs` selections with profile,
configuration key, kind (`literal`, `parameter`, `secret`) and the corresponding
literal or exact scoped reference. Secured inputs accept only configured Secret
references. Ordinary Parameter choices are limited to supported native bindings;
Parameter creation retains Tenant ownership. The Console reuses the shared value
binding editor and contextual creators. Explicit contextual creation is a separate
user command; it does not make preview a write operation. Review again after
changing a selection. Selections neither rewrite manifests nor host configuration.

AppHost forwards effective `Agentstration:Bootstrap:*` configuration to the authority
also under NoBootstrap. Protected leaves use sensitive Aspire parameters; computed
absolute catalogue path/activation and ordered initial profiles retain precedence.
Other process configurations are unchanged. External configuration providers still
require normal registration on the relevant host.

Discovery progress extends the existing durable application with `operation`
(stage, start time and optional Flow Run ID). Console polling displays Worker wait,
discovery execution and selection/validation, elapsed time and a logical-context
Flow Run link. Unknown remote progress has no fabricated percentage. Cancellation
and the bounded `DiscoveryTimeout` stop consumers and request cancellation through
the existing discovery boundary. Stable instruction keys reconnect to unfinished
runs or reuse completed evidence. Process restarts retain existing Interrupted
semantics; there is no automatic replay, rollback, consumer repinning or operation
reactivation.

## Instance extension configuration

An Instance profile can configure an authenticated installation using its public
extension selector. Existing extension-reference preparation and bounded waits resolve
it to the exact registration. Multiple installations require an explicit installation
selector; no name fallback is allowed. The option contract id/version are authored;
its actual descriptor digest is pinned at application (an optional explicit
`schemaDigest` can require an exact known contract).

```yaml
apiVersion: agentstration.io/v1
kind: ExtensionConfiguration
metadata:
  name: openapi-options
  namespace: default
definition:
  extension:
    id: Agentstration.Extensions.OpenApi
  optionSet: io.agentstration.openapi/installation
  version: 1.0.0
  bindings:
    - requirementId: AllowedDomains
      kind: literal
      literal:
        - data.nantesmetropole.fr
```

Use the existing `ExtensionEnrollmentPolicy` earlier in the Instance topology phase
when automatic SharedKeyFile enrollment is wanted. This resource does not establish
trust from an arbitrary endpoint or bypass PairingCode authentication. Its handler
is Instance-only. Preview discovers/validates the contract but never applies settings;
existing infrastructure reports unresolved extension dependencies before application.

`kind: parameter` uses an exact `parameter` reference (`address` with namespace/kind/name,
plus `scopeRef: /instance`); the Parameter's `valueType: array` stores a JSON list,
limited to 128 elements and the normal 65,536-byte bound. `kind: secret` uses an exact
`secret` reference for options that permit it. Secured options cannot use literal
values. Create protected inputs through existing Secret/configuration initializers;
never embed Secret values in `ExtensionConfiguration` documents.

Application delegates to the same configuration service as Extensions. A repeat keeps
existing operator-edited desired values and Secret versions; it does not overwrite
configuration with the profile defaults. Pending delivery is retried using the saved
configuration. Unconfirmed activation reports a failure/pending diagnostic rather
than allowing the profile to claim activation. This handler does not restart an
extension or implement the later multi-scope enrollment orchestration from #1396.
