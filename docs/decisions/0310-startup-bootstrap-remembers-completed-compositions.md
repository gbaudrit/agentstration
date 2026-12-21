# ADR-0310: Startup Bootstrap remembers completed compositions

## Status

Accepted

## Context

The phased lifecycle in [ADR-0243](0243-standalone-startup-always-runs-in-phases.md)
and the independent startup applications in
[ADR-0274](0274-additional-settings-compose-independent-startup-bootstrap.md)
replay all configured Bootstrap profiles on each restart. The create-only
handlers preserve existing resources. They still repeat manifest preparation and
may wait for extension contributions even when startup already applied the
same profiles to the same target.

## Decision

Keep the fenced startup lifecycle and store a completion record for each
successfully applied composition and resolved target. The key covers the ordered
profile names and file digests, the configured binding selections, and the target
scope and identifiers. Store the key in the existing instance control-plane
resource store after all application phases finish with no errors or conflicts.
An interrupted composition can safely retry through the existing create-only
handlers. The records contain no manifest contents or resolved secret values.

Check for completion under the initialization lease before reading the manifests
or registering Bootstrap progress. Compute profile digests through a bounded
streaming read, including the contents of Pack archives. Resolve targets before
the lookup when they already exist. A target created by initial topology
continues through the ordinary application path after topology is ready.

Compositions missing a completion record continue through structural validation,
the required contribution barrier, and create-only execution in the usual scope
order. Store initialization, platform provisioning, extension enrollment, and
the readiness fence continue to run on restart.

## Consequences

- Existing instances establish records the next time their compositions succeed.
- A new target or changed composition can initialize missing resources. Explicit
  preview redeployment resets the records along with the rest of the instance.
- Deletions after completion persist across unchanged restarts. An administrator
  can explicitly reapply a profile through the usual manual application flow.
- Actual applications retain the scoped history defined by
  [ADR-0309](0309-bootstrap-versions-scoped-history-and-application-provenance.md).
  A matching startup completion creates no new history entry. Changing registered
  profile files requires a new profile version.
