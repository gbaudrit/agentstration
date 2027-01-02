# ADR-0386 — Pack profile indexes pin explicit archive content

## Status

Proposed

## Context

Pack archives can already list resources for direct installation through `definition.resources`. A Pack that distributes Bootstrap profiles needs an explicit immutable inventory for each profile, with independent profile versions and a separate distribution and application lifecycle. This is the index validation boundary of #2943 under the identity and authority decision in #2029.

## Decision

- An archive opts in with `definition.profiles`. Each entry specifies `name`, `namespace`, `version`, the descriptor `path`, and the ordered `resources` paths. Paths are relative to the ZIP root and must name the exact members. Each claimed file is a single UTF-8 JSON or YAML native document. The descriptor uses kind `BootstrapProfile` and declares the indexed name, namespace and `X.Y.Z` version. The underlying Bootstrap profile format governs its target scope and bindings.
- The reader retains the publisher, Pack name and version, archive SHA-256, exact descriptor path and raw SHA-256, and the ordered native resource identities, paths and raw SHA-256 digests. It verifies duplicate profile identities, descriptor paths, and file and native resource claims within each profile. Multiple profiles may explicitly claim an identical resource file. Unclaimed attachments are counted toward archive limits and remain inert. A profile cannot select another profile, Pack, Pack installation or unit catalogue as a resource.
- The archive reader caps compressed input at 17 MiB and retains the existing limits of 128 files, 4 MiB per file and 16 MiB expanded. The explicit index and its claimed documents also use the existing 1 MiB strict manifest limit. There are at most 256 descriptor and resource claims across the index. The ZIP reader bounds actual reads as well as advertised sizes.
- Compare a candidate with trusted prior indexes before publication. An already published Pack publisher, name and version identify the exact archive bytes. A repeated profile namespace, name and version within the same Pack must retain the descriptor path and bytes and the ordered resource claims. This lets a new Pack version carry unchanged profiles alongside independently versioned changes. Byte differences count even when the parsed content is equivalent.
- The verified profile index is separate from the existing flat installation resource list. Reading an archive assigns no management authority and performs no operational writes. Core admission owns authorization, management intent and native receipts. Authored resource dependencies continue to use the catalogue reference contract. #2944 owns verified profile exposure and fixed selections for older archives. #2946 owns reviewed imports and supplies the historical index at the publication boundary.
- A profile entry may declare a canonical BCP 47 `locale`, with `neutral` as its default. Exact reads require the selected profile namespace, name, version, locale and descriptor path. A legacy archive provides one neutral fixed selection under the Pack namespace, name and version, using its manifest path and the existing ordered flat list. Source reads verify the complete Snapshot through the same stream used to open it and retain the Source selection, Snapshot and archive member path. Direct Pack reads use an archive stream from the calling boundary and select the same verified profile content.
- Versioned Bootstrap composition preview and registration accept an exact `pack` profile selection. A direct PackProject build requires the target Workspace owner, Project UID, Build UID and the native read permission for that Workspace. Source distribution requires a verified Source Pack catalogue selection and its Snapshot evidence. Both origins use the same profile revision digest across equivalent selected files, preserve ordered resource claims and record the selected origin in composition evidence.
- Pack profile history retains each immutable build or Source Snapshot distribution separately. An unchanged profile may keep its version and digest in a later distribution while retaining both exact provenance records.
- Pack import preview reads the existing Instance catalogue and verifies the uploaded archive or exact Source member. Explicit import rechecks the reviewed proof, retains the content-addressed archive and appends the first verified origin with a native conditional write. Competing imports recheck the winning history, including profile pins across archive versions. Workspace deployments keep their selected versions on import.
- An approved Workspace Pack profile supplies definitions under its verified `publisher.pack` namespace. A second profile can borrow an exact resource reference, while a second supply claim for that address is a conflict. Reconciliation derives authority from the exact stored Workspace Pack deployment UID, its enabled profile UID and the approved running application for the pinned archive. Resource origin identifies the Pack release, management authority identifies the Workspace deployment and supplying profile, and application provenance retains the Bootstrap application that created the definition.
- Pack declarations for connected-service operation discovery and data-source query exposure retain the same exact archive and profile proof. Their native families supply durable receipts for the operations and published exposures they produce.

## Example

```yaml
apiVersion: agentstration.io/v1
kind: Pack
metadata:
  publisher: example
  name: operations
  version: 3.0.0
definition:
  profiles:
    - name: onboarding
      namespace: example.operations
      version: 2.0.0
      path: profiles/onboarding/profile.yaml
      resources:
        - profiles/onboarding/10-parameter.yaml
        - profiles/onboarding/20-flow.yaml
    - name: maintenance
      namespace: example.operations
      version: 1.1.0
      path: profiles/maintenance/profile.yaml
      resources:
        - profiles/maintenance/10-flow.yaml
```
