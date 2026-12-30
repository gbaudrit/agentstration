# ADR-0366: Versioned Bootstrap compositions select profile revisions and unit roots

## Status

Accepted

## Context

Bootstrap files and installed Source snapshots already have immutable content pins. The existing profile preview accepts local profiles or one Source profile. A reusable profile also needs to select versioned resource manifests that can be used independently and by multiple profiles.

## Decision

The existing profile preview endpoint accepts an optional `composition` with format `agentstration-bootstrap-composition-v1`. Its target uses the existing Bootstrap target and has one exact Instance, Tenant or Workspace scope. It contains an ordered list of profile selectors and an ordered list of direct unit roots. A profile selector carries its expected version and profile content digest with either the local profile name or the complete Source profile selection. A composition can contain direct unit roots without selecting profiles.

A profile descriptor can add `definition.unitRoots`. Each entry carries a `pin` and optional profile-level `bindings`. A pin identifies the logical catalog and exact unit kind, namespace, name, version and locale. It also specifies the index, raw manifest and canonical digests and either the local installation UID or the exact Source Version and Channel Snapshot evidence. Operator choices are supplied as composition selections for the exact unit pin.

The loader preserves the profile order and places each profile's ordinal native files and their documents before its declared unit roots. Direct unit roots follow the profiles. Inert attachments remain covered by the original profile content digest. An unchanged catalog unit can be selected from several profiles and directly. The first occurrence supplies the normalized root. Peer profile choices merge when compatible. Operator selections override those choices, which override the immutable unit defaults. An incompatible pin for the same target address or a second inline supplier is a composition conflict.

The combined limits are 512 declarations and 32 MiB of expanded content, including profile attachments and repeated unit declarations. A canonical composition fingerprint records the ordered immutable revisions and roots with exact target and binding evidence. The unit reader and owning family continue to validate native shapes. Separate native family planning follows normalization.

Platform-authorized in-process version registration records the exact profiles and their immutable unit declarations in existing Bootstrap version storage. Local versions retain their existing protected profile archive. Source versions retain the exact Source provenance. Preview reads and validates revisions without recording a version or applying resources.

Existing local profile files, descriptorless profiles, the Source-only selection and legacy per-profile topology targets continue to use their existing entry points. Adopt the versioned preview when a profile descriptor supplies unit roots, or when combining Local, Source and direct unit roots. Existing documents and databases require no migration. Application of this composition format follows the later planning and execution increments.
