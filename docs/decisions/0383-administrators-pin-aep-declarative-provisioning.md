# ADR-0383: Administrators pin AEP declarative provisioning

## Status

Accepted

## Context

A startup plan may need a single native resource from an extension before the rest of the system can run. Technical enrollment establishes the installation's identity. A separate administrator decision defines the resources that the installation may supply to the plan. [#1627](https://github.com/gbaudrit/agentstration/issues/1627)

## Decision

An Instance-owned `ExtensionEnrollmentPolicy` may contain `declarativeProvisioning`. It selects the exact installation ID, extension identity and version, announced endpoint, catalogue namespace, release version and digest, and destination. The administrator chooses independently whether the installation may enroll automatically, which exact native addresses may supply required dependencies, and which exact profiles may be selected explicitly. The policy sets an effects limit and a timeout. An empty profile list grants no profile application. A dependency cannot grant authority to enroll another installation.

The declarative decision resolves the configured destination to its active canonical scope and records the policy UID, generation and ETag. The expected operation, source and destination must match that decision again at the effect boundary. A change to the trusted publication or policy requires another decision. The existing `autoEnrollmentLevel` remains available for legacy SharedKeyFile assignments. A declarative policy holds its selected installation for the declarative path.

The configured startup policy phase accepts these definitions from its local Bootstrap inputs. Platform administrators may also use `GET /api/aep/enrollments/declarative-policies/{name}` and `PUT /api/aep/enrollments/declarative-policies/{name}`. The response carries the native ETag. Updates require that exact value in `If-Match`. AEP unit and profile readers refuse enrollment policy resources, including during provisional discovery.

An administrator can set `Agentstration:Bootstrap:AepDependencyPlans` to a list of trusted local JSON files when startup Bootstrap is enabled. Each file has `targetLevel`, `maximumEffects`, a versioned `composition`, and `offers`. The composition starts from exact Local or Source unit roots and can list exact Local or Source dependency candidates. It has no profile roots. Each offer has `policy` and `unit`. The unit is an exact logical catalogue pin with provider, catalogue, resource identity and version, index digest, content digest and canonical digest. The policy supplies the physical installation and release. A file can offer each native address once.

Startup runs the files after topology, built-ins and enrollment policy preparation. ResourceGraph first uses available native resources and the composition's pinned declarations. Only a missing exact dependency in the active scope can trigger an offer. The selected policy is checked before AEP discovery. A signed SharedKeyFile announcement and its configured catalogue credential can open a provisional read session automatically. PairingCode installations need an operator to complete trust setup before this headless path can use them. If `connectionPrerequisites` lists native addresses, those exact resources must already be present in the destination. Their revisions are recorded before opening the catalogue and checked at execution. Resources that need the catalogue remain in the ResourceGraph closure. A missing connection prerequisite blocks discovery without invoking another executor.

The normal Bootstrap preview freezes only the discovered dependency closure. An approval ties the native plan fingerprint to the policy UID, generation, ETag, connection prerequisites, effects budget and deadline. It is persisted as a startup Bootstrap application. Multiple provisional installations enter the same journal as separate enrollment actions. Each confirmed action records its installed pin and previews the remaining approved effects against that pin. Resource effects can start after every enrollment has a confirmed, compatible mapping. A restarted worker uses the existing journal and its pinned authority. A lost provisional session requires a fresh approval, while a confirmed native enrollment can be reconciled by its exact receipt and installation identity. Changing a policy, connection resource, release or proposed effect stops execution at the next effect boundary.

An example definition permits one required dependency and permits the selected installation to enroll.

```json
{
  "extensionId": "extension.example",
  "instanceId": "4431ffe4-64a3-4f13-8e50-4595e2178930",
  "declarativeProvisioning": {
    "targetLevel": "/tenants/example/workspaces/operations",
    "extensionVersion": "1.2.3",
    "endpoint": "https://example.extension.test/",
    "catalogue": {
      "namespace": "operations",
      "version": "2.0.0",
      "digest": "sha256:cb979cf3f16cedc418de784431a0700895a13db30a1338283665529609949ae6"
    },
    "allowAutomaticEnrollment": true,
    "connectionPrerequisites": [
      { "namespace": "default", "kind": "Vault", "name": "existing-extension-vault" }
    ],
    "requiredDependencies": [
      { "namespace": "default", "kind": "Parameter", "name": "operation-timeout" }
    ],
    "maximumEffects": 2,
    "timeoutSeconds": 60
  }
}
```

For later provisioning under a named policy, send `declarativePlanOptions.aepPolicy` in an `explicit` Bootstrap preview and Apply. Select the exact already enrolled release and profile or units at its destination. The profile decision is checked against its exact name, version, locale and digest. A separately selected unit needs its own native address grant under the same policy. The exact policy decision contributes to the preview fingerprint, and the same journal checks its revision again before effects and until its timeout measured from application admission. Existing manually approved compositions continue through the existing API.

## Deployment and migration

The new policy fields are additive on the native policy resource. Operators can continue their legacy deployment configuration during provider migration. Exact declarations for the new path are explicit administrator inputs, and the same resource stores and scope resolution apply across SQLite and PostgreSQL.
