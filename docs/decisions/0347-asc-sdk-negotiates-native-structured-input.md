# ADR-0347 — The ASC SDK negotiates native structured input

## Status

Accepted

## Context

[ADR-0289](0289-structured-ingestion-adapts-native-input-through-pinned-profiles.md)
separates technical adaptation from structural mapping.
[#1459](https://github.com/gbaudrit/agentstration/issues/1459) asks where to
invoke the adapter. An independent ASC client must be able to submit an XML
document without running Agentstration or embedding a converter in every
storage provider.

## Decision

The standalone ASC SDK supports three ways to supply the original content to
structured ingestion. The client and host negotiate the combination of media
type, transfer mode and adaptation profile before accepting input.

| Mode | Required evidence and checks |
| --- | --- |
| Inline | Check the bounded payload and its digest. |
| Progressive | Bind bounded chunks to one authorized session. Check offsets, size, expiry and the final digest before accepting the complete input. |
| Retained reference | Read the exact version through a pinned authorized read or a protected provider grant. Verify the digest and reject arbitrary fetch URLs. |

Use one shared adapter for all three modes. A host can supply that adapter
independently of Agentstration Core. A provider can consume validated logical
JSON and advertise only combinations it supports. A missing capability or
incompatible profile fails explicitly. The generic contract stays independent
of XML parsing, EDM and the physical backend.

For the initial profiles, validate logical JSON directly or adapt native XML
to it using the declared bounded conversion. The RSS fixture needs no special
provider rule or author-supplied conversion step. Apply the same logical schema,
selection, mapping and adopted model in every mode. A valid empty selection
can seal an empty publication.

## Consequences

The original digest, adaptation declaration and version, profile digest and
effective engine revision travel with the logical validation, mapping and model
evidence. Equivalent inputs can yield the same selected records while retaining
different original digests. A retry of one accepted request must reuse its
original evidence. A conflicting retry fails.

Interrupted, cancelled, expired or unauthorized transfers expose no partial
publication. Reject late chunks. Cleanup may reclaim expired staging without
removing sealed content. A lost acknowledgement permits an identical retry
to recover the same receipt.

Standalone MCP conformance must exercise each mode with the same fixture.
The content profile's transfer tests and the application's XML conversion
alone do not establish this structured path. See the [implementation status](../reference/structured-documents.md#structured-ingestion-decisions).
