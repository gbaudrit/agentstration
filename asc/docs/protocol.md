# ASC content profile 1.0

## Contract and authority

ASC is a provider-neutral storage contract exposed over MCP as
`agentstration.storage.contracts.mcp.v1` (`ASC.mcp.v1`). The unreleased contract is
`1.0`, profile `asc.content/1`; this revision directly replaces `asc_read` and
`asc_write` with text and binary session methods. There are no legacy aliases.
Provider and NuGet versions are independent dimensions. Clients validate exact
schemas, mappings, profile and optional provider pins before execution.

AEP mappings explicitly declare `contract`, `revision: "1.0"` and
`mcpProtocolVersion: "2026-07-28"` for each Storage Type version. These are separate
from provider and package versions. See the [identity replacement procedure](../../docs/reference/asc-identity-migration.md).

Every call has `{ store: { storeId, bindingId, revision }, arguments: {...} }`.
The exact logical StoreRef selects a configured binding; it grants no authority
and contains no physical location or credential. The host reauthorizes every
initial call, continuation, replay and control call. Effective grants intersect
the configured maximum policy. Providers independently enforce that trusted
context, including logical key prefix and inclusive/exclusive key interval.
Changed subject, authorization revision, policy or binding revision cannot reuse
sessions, object references, cursors or receipts.

Physical configuration is opaque provider-owned JSON, configured separately from
content calls. The optional `Asc.Aep` package supplies protected, subject-bound
configuration leases; see [product integration](../../docs/reference/storage-execution.md).
AEP discovery, typed StorageTypes and backend differences belong to the extension.
Product Tool relays belong to Agentstration (#1044), not this SDK. Direct authorized
Agent calls use the same generic Tools. No backend enum or OpenDAL dependency is
introduced into ASC.

## Operations and schemas

One Tool group serves all targets. A service prefix `P` maps to:

| Tool | Arguments | Success data |
| --- | --- | --- |
| `P_describe` | `requestId` | versions, StoreRef, effective policy/capabilities, transfer capabilities, session limits, provider configuration schema |
| `P_list` | `requestId, prefix, limit, cursor?` | `objects, cursor?` |
| `P_stat` | `requestId, reference` | object metadata |
| `P_read_text` / `P_read_blob` | initial selection or continuation below | session, sequence, final, item, byte positions, content |
| `P_write_text` / `P_write_blob` | initial options or continuation below | session, sequence, final, cumulative writtenBytes, optional receipt |
| `P_close_read` | `requestId, sessionRef` | session state |
| `P_abort_write` | `requestId, sessionRef` | session state, original receipt if already finalized |
| `P_write_status` | `requestId, sessionRef` | session state, original confirmed receipt if available |

All wire names are camelCase. [Canonical schemas](schemas/) define closed objects,
required fields and initial/continuation alternatives. Unknown fields, null required
values, wrong types and physical destination overrides fail. Every response is
`{ascVersion, requestId, data? , error?}`, with exactly one of data/error and matching
MCP `isError`. Structured content is authoritative; text content mirrors the JSON.
Errors contain bounded technical `code, message, sessionRef?`, never backend traces
or credentials. The client exposes `AscException.Code` and `.SessionRef`.

Objects contain `key, version, length, sha256, reference` and optional `eTag, metadata`.
Length is bytes. Version and SHA-256 may explicitly be null when unavailable;
ETag and requested content metadata are optional. No metadata is fabricated.
Keys are relative logical names, maximum 256 characters, with no empty, dot or dot-dot
components, backslashes or control characters. Keys do not imply a filesystem.
Versions/ETags are opaque identities. References and cursors are signed, scoped
and expire after 15 minutes; process restart invalidates them. References with a
version/ETag require that exact identity, otherwise fail `version_unavailable`.
References without either identity cannot promise immutable reads.

List is an ordinal lexical walk, bounded by effective page size. It is not a
snapshot. Cursors bind prefix and page size; continuation must be strictly after
the last returned key, with no empty continuing page.

## Implicit reads

The first call uses `requestId`, `sequence: 0`, `notAfter` and
`selection: {reference, range?: {offset, length?}, preferredChunkSizeBytes?, encoding?}`.
The range is fixed in **bytes**: omitted length means through EOF; excessive length
is clipped to EOF; offset exactly EOF yields a final empty result; offset beyond
EOF fails. Negative positions/lengths fail. No continuation changes the selection.

The result contains `sessionRef, sequence, final, item, offset, byteLength,
selectedOffset, selectedLength` plus `content` (text) or `contentBase64` (binary).
Offsets and lengths describe bytes actually returned, not requested preferences.
`preferredChunkSizeBytes` is advisory; provider read behavior and UTF-8 boundaries
can produce smaller or larger chunks, within the effective hard byte bound.
Continuation uses only `requestId, sessionRef, sequence`. Final means all selected
bytes have been returned and the provider stream has been released.

Text defaults to strict UTF-8. `encoding: "utf-8"` is the only supported explicit
encoding, fixed on the initial call. Characters, combining sequences, existing BOM
and line endings are preserved. The SDK adds no BOM or normalization. Invalid bytes,
invalid .NET text or byte ranges beginning/ending inside a character fail. Text
chunks never split a UTF-8 character; an insufficient hard bound fails explicitly.
Binary uses canonical base64 without text decoding. Both use the same byte-oriented
provider read handle, not separate physical implementations.

## Implicit writes and exact evidence

The first call uses `requestId, sequence: 0, notAfter, options, final` and `content`
or `contentBase64`. Text additionally accepts initial `encoding: "utf-8"`.
`options` fixes `key, mode` (`create` default, `replace`, optional `append`), optional
`expectedVersion, ifMatch, ifNoneMatch, metadata, expectedLength, expectedSha256`.
Expected length and SHA-256 describe transferred bytes, including in append mode.
Metadata includes contentType/contentEncoding/contentDisposition/cacheControl and
opaque string userMetadata. Unsupported options fail before transfer execution.
Providers must enforce conditions at publication; a stat followed by an unprotected
write cannot implement a conditional write.

A continuation supplies `requestId, sessionRef, sequence, final` and its chunk only.
`final: false` acknowledges accepted bytes, not a successful object write. A small
write can be one initial `final: true` call. An empty final chunk is valid. Only
successful explicit finalization returns a receipt with exact commit evidence:
`{item, writtenBytes, sha256}`. The SDK computes the transferred-byte digest and
validates provider evidence; it never stats a potentially newer object to manufacture
an original receipt. For append, item metadata describes the resulting object while
receipt length/digest describe the appended bytes.

`IAscObjectWriter.OpenWriteAsync` returns one byte-oriented `IAscWriteHandle` with
`Content`, `CompleteAsync` and `AbortAsync`. Dispose/abort releases resources and
**does not promise rollback**. Atomic publication, progressive transfer, conditions,
metadata, empty/create/replace/append support and maximum object bytes are independent
provider capabilities. Restart recovery, retained versions and durable Snapshot
retention are not provided by this SDK. No global data file, object index or storage
quota is imposed by session management.

## Identity, sequencing and uncertainty

Request identities are nonblank, at most 128 characters. Sessions have an absolute
`notAfter`, strictly future and at most five minutes from initial acceptance.
Retain the exact original request, identity, sequence, deadline and representation
for retry. Initial, intermediate and final chunks can all be replayed: an identical
live request returns the original result without touching the provider. A changed
argument at the same sequence, or reuse of a live request identity at another
sequence, fails `idempotency_conflict`. Skipped/future sequences fail
`sequence_conflict`; receipts already expired fail `request_expired`. Initial
options/deadline cannot be supplied on continuation.

The default in-process receipt window is 30 seconds per chunk, bounded by the
session deadline. Describe publishes configurable limits: 64 open sessions,
8,192 retained session/receipt entries, 64 MiB decoded read replay budget. Live
entries are never silently evicted. Capacity refusal occurs before advancing I/O;
the unchanged call can be retried when expired receipts free capacity. Session
expiry releases open handles, independently of another content call, through a
TimeProvider timer. Restart does not recover sessions or guarantee exactly-once
publication. Retention of a receipt is not retention of object content.

Close-read and abort-write are idempotent cleanup actions. Status reports `open`,
`closed`, `aborted`, `finalized` or `unknown`; only `finalized` carries confirmed
success evidence. Cancellation, timeout, failed completion or lost transport can
leave publication uncertain. An uncertain execution is never repeated as fresh I/O
by replay and never produces a success receipt. Use the returned error sessionRef
for status or replay the exact original call while valid. Transport failure before
a sessionRef is received can be reconciled by that initial replay. Abort cannot
prove an already performed physical side effect was undone.

## Limits and client Streams

Profile ceilings remain 100 objects/page, 65,536 decoded bytes/chunk, 100,000
characters/arguments, 200,000 characters/result, 4,096 characters/reference and JSON
depth 32. Effective policy may reduce these. Serialized JSON and HTTP body limits
also apply, particularly for escaped text/metadata. Hosts must bound transport
bodies before JSON parsing. Text reads use an additional 24,576-byte ceiling to
keep escaped results bounded. Object limits come from each provider; they are
independent of chunk and replay limits. The memory sample alone has a 1 MiB/128
object quota; the disk conformance fixture transfers 9 MiB with fixed buffers.

`AscClient` owns no transport and automatically retries no mutations. The supplied
MCP connection must already be authenticated. Operation timeouts default to 30
seconds; server execution and session deadlines propagate cancellation to providers.
Providers must honor cancellation without releasing native resources still in use.

`client.OpenReadStream(selection, requestId, notAfter)` is an async, non-seekable
binary Stream over bounded MCP chunks; use `ReadAsync`/`CopyToAsync` and async dispose
to close an unfinished read. `OpenWriteStream(options, requestId, notAfter)` buffers
one policy-sized chunk. `FlushAsync` sends a non-final chunk; **CompleteAsync**
explicitly finalizes and returns the receipt. Async disposal aborts unfinished work,
never silently completes it. Synchronous disposal leaves server expiry responsible
for session cleanup. Preserve the original logical operation after an uncertain
Stream failure; do not blindly repeat partially consumed caller buffers.

Common errors include `invalid_request`, `invalid_range`, `invalid_text`,
`unsupported_encoding`, `character_boundary`, `forbidden`, `invalid_reference`,
`unsupported_operation`, `unsupported_option`, `limit_exceeded`, `capacity_exceeded`,
`not_found`, `version_unavailable`, `conflict`, `idempotency_conflict`,
`sequence_conflict`, `request_expired`, `integrity_mismatch`, `unknown_outcome`, and
`invalid_result`. Description/schema mismatches use `incompatible_version`,
`incompatible_schema`, `incompatible_provider` or `unsupported_capability`.
Product consumers localize presentation at their boundary.

## Optional native structured ingestion

An `asc.documents/1` host can enable four additional mappings. Existing logical
document mappings keep their closed schemas. Every call repeats the exact Store
and adopted entity set. The host resolves the authorized publication binding
again, including subject, authorization revision, policy and effective
definitions. This extension accepts a single immutable publication. Append,
replace and upsert belong to separately negotiated Store writes.

1. `describe_inputs` returns the admitted combinations of media type, encoding,
   mode, conversion pin, logical source digest, structural mapping digest and
   materializer profile. Select one complete profile. Replacing any pin or
   choosing a mode that was never granted fails admission. The host registers
   immutable adapters and retains accepted revisions while retries are valid.
2. `ingest_native` supplies the exact profile, publication ID, request ID,
   deadline, original byte length and lowercase SHA-256. Supply exactly the
   matching source below. No published object or prepared document exists as
   a consequence of a chunk acknowledgement alone.
3. The server verifies all bytes before conversion. It validates logical input
   through the existing materializer and prepares one immutable publication.
   The receipt binds the input and conversion evidence to logical, source,
   mapping, ingestion profile, model, publication and member fingerprints.
   The effective receipt byte limit includes this wrapper. Authorize and call
   `seal` against the exact returned ID and digest before reading any member.

| Mode | Source and authority |
| --- | --- |
| `inline` | `contentBase64` is canonical base64 of the original bytes. Both the decoded limit and the wire budget including base64 overhead apply. |
| `progressive` | `sessionRef` selects a completed private upload. The header, subject, Store, selection, grant and policy must match the upload. |
| `retained` | `retained` contains an exact content Store, key, version and protected ASC object reference. The configured content host verifies its signature, authority and lease, opens the pinned read, checks key, version, ETag when present, total extent and digest, and resolves the current binding and authorization again before handing over the bytes. A URL cannot select a reader. Receipt identity covers Store, key and version without the bearer reference. |

The initial adapters accept UTF-8 JSON or bounded XML validated against one
standalone XSD and projected by a declared child/attribute mapping. DTDs,
external resolution, schema imports, includes, redefinitions and patterns
are prohibited. An XML profile digest covers the declaration, its ID and
version, exact rules, XSD and engine revision. The provider receives logical
JSON through the same admission path in every mode. Empty arrays are valid.

### Upload lifetime and replay

`stage_input` takes the immutable ingestion header in `input` without any source
field. Supply a distinct chunk request ID, zero-based sequence, exact byte
offset, `final` flag and nonempty canonical `contentBase64`. Start at sequence
and offset zero. For each continuation include the returned `sessionRef` and
use the previous cumulative `writtenBytes` as the next offset. Only the chunk
ending exactly at the declared length can be final. Repeat the original
header with the completed session reference in `ingest_native`.
`abort_input` takes its own request ID, header and session reference, and
releases an unfinished upload.

The upload host owns a separate `AscTransfers` pool. The default 64 KiB
chunk cap, 64 open sessions, 8,192 receipt/session entries and 30-second
chunk replay window apply. `MaximumReplayBytes` bounds all reserved private
input buffers together, including completed uploads, at 64 MiB by default.
The first chunk reserves its acknowledgement and private buffer together.
A saturated receipt budget refuses the new upload before allocating its
buffer. A failed initial write returns the slot and bytes immediately.
An explicit abort releases an unfinished upload. A periodic timer removes
expired sessions even without another transfer. New transfers also collect
expired sessions. Neither path removes prepared or sealed publications. Use the same host clock for uploads and
documents. The original deadline is bounded by the document validity window
and the five-minute content session maximum.

Chunk retries reuse their session and sequence with identical arguments.
A conflicting replay fails. The publication retry key is the effective
document authority and ingestion request ID in the provider's preparation
namespace. Retry with the same publication, profile and original bytes while
valid. The stable preparation evidence excludes ephemeral session tokens and
content leases. Reusing the request with different content conflicts.
After a host restart, retransmit the bytes or obtain a new authorized
reference to the same retained version. A persistent provider can recover
the prepared receipt. Process-local staging and the sample memory provider
offer no restart durability. Clients perform no automatic mutation retries.
