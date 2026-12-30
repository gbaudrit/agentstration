# ADR-0368: AEP publishes frozen declarative catalogues

## Status

Accepted

## Context

Extension releases need to distribute independently versioned native resource manifests and optional Bootstrap profiles. Technical AEP operations and operational configuration have separate lifecycles from declarative publication.

## Decision

AEP peers can advertise `aep.declarative-catalogue` version `1.0` under `agentstration.io/v1`. `GET /aep/declarative-catalogue` returns the authenticated extension identity and the catalogue release inventory. Each release has its own namespace and version and can contain a regular unit manifest index and zero or more Bootstrap profiles. A profile identifies its name, version and locale and pins its complete set of files, including inert attachments. Inventory responses are limited to 1 MiB. File and release limits apply additionally.

`GET /aep/declarative-catalogue/content` selects a published file by catalogue namespace, catalogue version, relative path and exact SHA-256 digest. The client also verifies the byte count and hash. Metadata and content routes require the existing AEP workload authorization policy. Clients recognize capability absence as a legacy peer and reject unsupported capability versions and endpoints. The SDK freezes publication inputs at registration and serves those bytes without calling provider runtime operations. Generated documents are prepared before registration and changes require a new version. Retain the relevant release when older exact selections must remain readable.

Core authorizes catalogue access from the consumer scope and binds the connection to the exact available AEP enrollment, registration and authenticated extension revision. The release fingerprint commits to the advertised file and profile pins. Core uses the generic manifest catalogue reader to validate native indexes and units. It reads pinned Bootstrap files in memory through the existing native profile parser and preserves the profile's authored logical resource references. Catalogue calls carry only the transport credential used by AEP authentication. Publication evidence contains the native origin and public metadata, never resolved binding values.

Versioned Bootstrap preview accepts `aep` as one origin on a profile or unit selector. The catalogue pin contains the enrollment and registration revisions, extension identity and version, and exact catalogue namespace, version and release digest. A profile selector also pins the selected name, version, locale and profile digest. The consumer target comes from the composition. Preview uses the same native root normalization, cumulative limits and conflict checks as Local, Source and Pack selections. The evidence records the selected AEP profile's file pins or the native unit's content pins. AEP selections use the read-only preview entry point.

A published profile can declare a logical unit root from its own release. The descriptor supplies the same provider-qualified catalogue and native unit identities, the index digest and both unit digests used by an ordinary unit pin. The composition supplies the concrete installation and the enclosing catalogue release digest. Core verifies the selected profile release before using that origin for a root with the release's exact manifest index. The native catalogue reader verifies the declared catalogue name and unit pins. For third-party roots the caller includes the matching concrete unit in the composition's `unitRoots`.

## Deployment and migration

Extensions opt in by registering a frozen declaration before serving AEP endpoints. Providers can ship raw JSON or YAML native units, a generic unit index and ordinal profile file trees in their release artifacts. Development peers that lack the capability continue to use their existing technical operations and legacy resource-delivery path. This increment exposes catalogue data for reading. Applying the new publications belongs to the reviewed Bootstrap effect path. Operators continue to use the established enrollment workflow for an installation. No database migration or mandatory provider is introduced.
