# Independent GitHub feature administration

This optional Instance profile administers an already enrolled GitHub extension; it does not install/start the extension or configure GitHub credentials. Copy this directory into your Bootstrap catalog and select `github-administration` separately from the installation profile. During initial startup, select both profiles explicitly. For manual application, apply/enroll the installation first or order its profile before this profile in the reviewed plan.

Prerequisites: one unambiguous `Agentstration.Extensions.GitHub` registration owned by the Instance, and an active Tenant named `dev`. Change `targetLevel` to your own Tenant or Workspace. For several installations, select the exact registration `name`/`namespace` or add its actual `instanceId`; never derive the generated resource name from a prefix.

The profile grants access to the Extension to all descendants, grants access to its reviewed current features only to `dev` and its current/future Workspaces, and enables the current activatable features. A narrower ToolSet default keeps the verified `github-write` members disabled, including future verified members of that set. Explicit individual policy/state overrides remain authoritative. Enabling resources does not publish ToolSets, repair unavailable providers, assign Tools or configure a Connected Service.

`includeFuture: false` captures current exact member UIDs. It does not activate unrelated contributions introduced later. Existing authorized ToolSets retain their ordinary member-access inheritance. `includeFuture: true` is a deliberate durable selection, evaluated against current verified membership.

Preview performs no writes. Reapplication initializes only missing settings, preserving an existing rule even if the YAML changes. Inspect or explicitly replace/reset a saved collection default through the owner-authorized `/api/resource-access-policies/{uid}/related/defaults` API with its ETag and current membership token. Clearing defaults retains individual overrides.

See [declarative Bootstrap](../../../docs/reference/declarative-bootstrap.md) and [resource access administration](../../../docs/reference/resource-access-administration.md).
