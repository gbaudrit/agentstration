# ADR-0378: AEP enrollment separates installation trust from provisioning

## Status

Accepted

## Context

Extensions can expose technical capabilities before an operator chooses operational resources to apply. The original enrollment workflow invoked contribution installers and coupled installation trust to the outcome of resource changes.

## Decision

Assignment records `provisioningState: notRequested` alongside the enrollment state. Both assignment routes take the exact `scopeRef` and apply the same authorization. SharedKeyFile uses the signed announcement and the registration credential configured for that installation. PairingCode retains code issuance, claiming and authenticated readiness verification. Both modes reach `available` for technical operation and later catalogue selection.

An operator selects a contribution separately through the normal Bootstrap preview and approved execution contracts. The exact enrolled installation and catalogue revisions remain part of the selection. Installation trust stays established while the application journal records or recovers the outcome of resource operations.

`POST /api/aep/enrollments/{requestId}/stage-catalogue` authorizes and records the exact target and provisional intent. PairingCode clients that support provisional catalogues claim a catalogue-specific grant after the normal code is issued. SharedKeyFile uses the existing signed announcement and reads its operator-configured credential for catalogue access. `GET /api/aep/enrollments/catalogue/stages/{stageId}` returns the authenticated inventory and the pinned enrollment request revision. The initiating actor can read exact published files and preview native resources. The provisional path leaves the registration and credential resources unwritten until approval.

PairingCode grants are process-local and valid for at most ten minutes from staging. The extension accepts the grant only on catalogue and discovery GET routes. It checks the authority's current lease on each read, and a separate one-use proof authorizes installation of the permanent credential after approval. SharedKeyFile provisional access is confined to the same catalogue methods and bounded by the stage lifetime and the configured credential. Cancellation, expiration or restart invalidates the process-local session. The persisted enrollment intent keeps an abandoned pairing code out of the regular claim path. An operator can start a fresh stage after expiration or restart.

## Deployment and migration

The persisted provisioning state is additive. Both assignment endpoints and automatic enrollment establish installation trust through the same enrollment path. Historical enrollment and bundle records retain their original identities and receipts. Upgrade fixtures seed historical resources explicitly. New resource effects use the separate catalogue selection and approved application path defined in ADR-0368. [#1632](https://github.com/gbaudrit/agentstration/issues/1632)
