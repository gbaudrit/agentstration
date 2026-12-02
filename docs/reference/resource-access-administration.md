# Resource and contribution access administration

The Console Access tab administers the displayed saved resource. Its **Allow all descendant scopes** switch grants discovery and use to valid current and future descendants of the exact owner. An Instance rule covers Tenants and their Workspaces; a Tenant rule covers its Workspaces. Workspace resources have no descendants and omit the switch. Turning it off removes only the general rule and preserves targeted permissions and explicit exceptions.

Targeted actions can allow discovery without use, deny either action, or propagate a Tenant rule to its Workspaces. A Workspace rule overrides Tenant propagation for the same action. These permissions permit consumption; ordinary RBAC still controls administration and definition changes.

## Related resources

Extensions, ToolSets and ToolProviders compose a separate related-resource panel after their own Access panel. Extension access makes a Tenant/Workspace eligible for contribution access; it does not automatically enable or authorize its contributions. In the Console, parent grants also prepare explicit access defaults for the reviewed features. The lower panel previews that proposed eligibility immediately, without an intermediate parent save. Generic policy API and Bootstrap declarations remain independent. A valid direct Instance-to-Workspace grant does not need a Tenant grant.

Use a Tenant switch to administer its branch and future Workspaces, or a Workspace switch to create an exception. Restore inheritance removes the collection's explicit scoped override. Partial counts and resource exceptions remain visible. A bulk grant preserves explicit denials configured independently on individual resources.

The Tenant/Workspace selector groups exact authorized scopes by Tenant and filters the displayed branch; choosing a scope does not grant access. Authorized administrative Tenants remain selectable before they have user Workspaces; operational Workspaces are not presented as targets. Parent grants, scope switches and unit rules share one retained draft and the standard bottom Save/Discard bar. Save access atomically applies the reviewed parent policy, feature defaults and member exceptions; any policy/default ETag conflict rejects the whole draft. Discard restores both panels. Switches, counts and resource details preview the same proposed effective access. Explicit Workspace rules remain separate from a pending Tenant change.

Related-resource drafts participate in the resource's existing leave guard. Editing the parent refreshes the server-calculated preview without replacing the reviewed membership/ETag baseline. A grouped parent edit preserves member and collection denials and activation state; its new access default snapshots current verified nontechnical member UIDs unless an existing future-member selection was explicitly open. A conflict retains the complete draft and requires an explicit review before retrying. Multiple pending scopes are prepared Tenant-first, then Workspace, through the existing application policy logic; preview and commit use the same proposed graph.

ToolSet member Tools inherit access from verified membership. An explicit denial on a Tool prevents all ToolSet-derived routes; removing that exception restores valid inheritance. Governed AEP drafts carry exact member UID/generation evidence. Operator sets use exact published membership. A consumer-created set cannot delegate foreign ancestor Tools. Access administration does not publish sets or expand pinned Agent/Flow assignments.

Revoking the source ExtensionRegistration makes affected contribution rules ineffective on subsequent discovery/use, including direct invocation. Saved contribution rules remain available for authorized reactivation. A parent discovery-only grant cannot permit contribution use.

## Features and governed inventory

Features includes directly materialized and bundle-governed resources for the exact registration, including Flow resources from their separate store. Provider Tools are grouped by verified ToolSet membership, with an ungrouped section. Use individual or reviewed group commands to change administrative activation. Managed definitions remain read-only.

The managed inventory uses the standard collection identity, family icon and applicable scope/governance badges. Its local search evaluates the complete bounded related-resource snapshot. Availability is not inferred from an icon or from an access grant.

Bundle installation metadata retains the registration's Instance, Tenant or Workspace owner. Its scope declaration permits the same ownership levels, so it participates in collection access administration without interrupting a batch.

Activation is stored separately from the definition. An administrator's choice survives refresh and restart without changing Tool identity, generation or published pins. A Tool can be authorized but disabled or unavailable; these are separate blockers. Bootstrap continues to report `contribution_disabled` for an effectively disabled Tool and never enables it implicitly to satisfy a prerequisite.

## API behavior

Existing exact-resource access policy routes retain their purpose under `/api/resource-access-policies/{resourceUid}`. Policies include `allDescendantActions`; targeted grants include disjoint `actions` and `deniedActions`. Collection-authored grants record `sourceResourceUid` for administrative provenance, which is not proof of ToolSet membership.

Related-resource inspection, evaluation and batch administration use the `/related` subresource of the exact policy route. Batch requests provide the reviewed membership token and individual policy ETags. Conflicts or preserved explicit denials appear in per-resource results. Authoritative membership is computed by family application services rather than accepted as caller-supplied authority.

Tool operational state is read separately through `/api/tools/{toolName}/activation` with exact `scopeRef` and `namespace`. The enablement command writes the operational overlay and uses that overlay's ETag; its Tool definition response remains unchanged. Provider administrative inventory is available through its `/administration` subresource. Group activation verifies the same exact reviewed collection and individual state ETags.

Development databases created with the older schema must be recreated. No pre-release compatibility or upgrade migration is supplied. See [ADR-0308](../decisions/0308-resource-access-composes-descendant-rules-and-verified-contributions.md).


## Features, activation and per-scope access preview

The Extension section labelled **Features** (`#resources`) groups verified ToolSets and their member Tools, with other resource families alongside them. Technical installations and publications retain a separate disclosure. The same collection presentation appears inside each expanded Tenant/Workspace row in **Access to features**. A resource can appear in multiple groups; writes deduplicate exact identities. Provider/ToolSet grouping roots outside the mutable collection are navigational and have no unit access control.

Scope switches always address the complete reviewed collection. Unit controls inside that scope choose **Inherit**, **Allow** or **Deny**. There is no global selection that retargets commands elsewhere. Direct unit exceptions remain independent, and ordinary bulk grants preserve explicit unit denials. Switches, authorization counts and unit decisions preview the proposed rules together. One Save/Discard region covers the panel; folding/filtering rows retains the draft. Disabled resources remain configurable and display a separate activation badge and link.

`POST /api/resource-access-policies/{uid}/related/preview` accepts the reviewed membership token, policy ETags, ordered proposed changes and bounded consumer scope references. It returns per-scope/per-resource effective decisions without writing policies. The same application transformation and graph evaluator power preview, save and execution. Parent revocation makes the proposed allowances ineffective; saving an allowance still requires effective parent eligibility. Preview or concurrency failure retains the draft and requires explicit review.

Flow and ToolProvider detail headers read effective operational activation rather than the declared definition value. Their owner-authorized switches update only the operational overlay, using its independent ETag, and preserve pending definition edits. `GET /api/resource-access-policies/{uid}/activation` returns the exact identity, effective enabled state and operational ETag for a discoverable resource in the caller's scope. `PUT` accepts a reviewed `ResourceActivationRequest` and `If-Match`; it requires exact owner write authority and never changes the resource definition, generation or publications.

When parent access is revoked, the per-scope preview still identifies retained member or collection-default configuration. Those scopes remain visible and expandable with disabled grant controls and an inactive-configuration explanation. Regranting parent access restores the valid saved decisions without copying grants. Parent edits are previewed before the shared Save operation; no intermediate parent save is required.

`POST /api/resource-access-policies/{uid}/related/activation` accepts the reviewed membership token, exact selected member UIDs, desired enabled state and each member's operational ETag. The service verifies membership and activation capability, checks owner authority, deduplicates UIDs and returns individual results. The inventory supplies exact group membership, effective enabled state, availability and operational ETags. Tools, Flows, Agents, ToolProviders and ConnectedServiceTypes are activatable; composition-only ToolSets summarize member activation instead of receiving a fictitious activation state. Activation affects all consumers already authorized for that resource and never grants access.

Flow and Agent disablement blocks new resolution/admission without cancelling existing runs. Reactivation retains the saved policy and existing immutable versions; it does not publish a draft or repair missing dependencies. See [ADR-0309](../decisions/0309-feature-administration-previews-operational-access.md).


The Features header summarizes total contributions and activation-capable resources separately. Each group has its family icon, a ToolSet type badge where applicable, and one right-aligned activation counter. Compact native Actions menus contain group/all activation commands. Table and card identities retain their scope icon badge without repeating an owner-scope column. Access uses separate columns for the effective authorization badge and the unit rule selector. Disabled, unavailable and unreported technical availability remain distinct; unknown availability does not lower an ambiguous global usable counter.

Provider disablement blocks its Tools at runtime without changing individual Tool activation. Connected Service type disablement blocks validation, service use and discovery/acquisition through its pinned contracts; it does not delete configured services. Both reuse the operational overlay and are preserved across governed refreshes. The exact type is consultable at `/connected-service-types/{Name}?scopeRef=...&namespace=...` through a native read-only detail screen, including versioned schemas and the independent generic Access panel. See [ADR-0310](../decisions/0310-provider-and-service-type-operational-activation.md).


ToolSets now share one native collection in Features and in each expanded consumer scope. Each row aligns the exact ToolSet identity, member activation summary, effective access badge and rule selector with the other resource families. The disclosure opens only that ToolSet's verified member Tools beneath the row; folding it never grants access or changes activation. Rows start collapsed, member searches reveal their containing sets, and exact-UID expansion survives refresh/filtering within the same parent. Table and card details use the existing CollectionView expansion contract.

## Bootstrap and collection defaults

Local administrative profiles can initialize the resource's own access, related-feature access and activation independently. `all` uses current verified member UIDs by default; `includeFuture: true` follows future verified membership. Defaults live separately from definitions and individual overrides, survive restart, and do not replace explicit resource policies/states. Parent eligibility remains required for discovery/use. A snapshot grant on an existing ToolSet retains normal access inheritance for its future verified Tools.

Inspect saved defaults with `GET /api/resource-access-policies/{uid}/related/defaults`. An explicit `PUT` accepts `{ rule, membershipToken }` plus `If-Match`; it verifies current exact parent identity, membership, supported activation and policy ancestry before atomically replacing the default record. Null `access`/`enabled` clears those aspects without deleting individual policies or operational states. Null member lists mean future selection; non-null lists contain exact reviewed member UIDs. Bootstrap reapplication remains initialization-only.

Startup and manual application administer these settings before dependent consumer validation. See [declarative Bootstrap](declarative-bootstrap.md#independent-feature-administration) and [ADR-0311](../decisions/0311-bootstrap-administration-initializes-verified-feature-defaults.md).

The grouped Console draft uses `POST /api/resource-access-policies/{uid}/related/draft`. The related preview body optionally carries `parentPolicy`, `parentPolicyETag`, `defaultsETag` and `grantParentAccessToMembers`; omitting a proposed parent preserves the independent preview contract. The atomic transaction checks every reviewed policy version and the collection-default version before publishing any access change. See [ADR-0312](../decisions/0312-resource-access-drafts-compose-parent-and-feature-grants.md).

A grouped refusal records collection-authored denials on inherited members too, so another collection default cannot keep them authorized. Re-enabling the group clears only those collection-authored member overrides and restores ToolSet inheritance without copying positive member grants. Independent refusals remain effective.
