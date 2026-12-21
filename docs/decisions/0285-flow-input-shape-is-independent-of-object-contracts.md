# ADR-0285: Flow input shape is independent of object contracts

## Status

Proposed

## Context

The maintainer clarified #1373 and PR #1453 after the RSS Bootstrap example:
manual Designer execution still required an object, and an absent schema was
ambiguous. Authors need an explicit Text or JSON object choice, with an optional
business contract for objects. Object input must also be usable when calling a
text-consuming child Flow. The prototype is unreleased; no compatibility layer
for old authoring definitions is required.

## Decision

Reuse the existing JSON Schema value declaration to record the base shape:
`type: string` or `type: object`. The Designer exposes this as an input type,
independently of the optional object Schema binding. Removing the business
contract retains the object shape. The common effective-input resolver adds the
object type to an untyped object contract and defaults an otherwise undeclared
input to object. Explicit technical value schemas remain executable; the ordinary
authoring chooser offers Text and JSON object. There is no new invocation wrapper,
new engine interface or sample-derived authority.

Draft, published and child admission resolve the same effective input schema.
Draft execution also reuses publication contract preparation and the existing
function compiler; the Worker receives accepted invocation steps, not authoring-only
Transform nodes. It retains the saved draft revision and its compiled snapshot hash.
Manual execution accepts text directly in a bounded multiline editor; object
forms and raw JSON retain their existing shared validation and defaults. The run
dialog is bounded to the viewport and provides wider desktop editing and mobile
scrolling. Strings require neither JSON quotes nor escaping in the text editor.

At child admission only, an object supplied to a text-consuming Flow is serialized
as JSON text. Strings remain unchanged; text is never implicitly parsed into an
object. The accepted child input is stored as that adapted value and checked
against the exact child contract. Apply the same adaptation in permitted Source
previews and allow it during Source composition/compatibility analysis. A declared
text shape proves only the value type; content-specific XSD validation remains
with the declared converter. Selecting an envelope property such as `.content`
is explicit. There is no function-ID or RSS-specific branch in core.

Flow call mapping validation accepts selected scalar expressions and serializable
object mappings for text inputs; object contracts retain required/unknown-property
checks. The authoritative child validator checks the mapped/adapted value at
execution. Existing authorization, exact-version pins, Workspace isolation, payload
budgets, worker messages and publication governance remain in use.

## Consequences

- Root shapes are known even without a business Schema. The default previously
  unconstrained prototype input is now an object; no automatic state reset or
  persisted version rewrite is performed. New draft/publication hashes follow
  the existing graph serialization.
- AWP continues to carry JsonElement inputs. An XML string remains XML text,
  whereas an object serialized for a child becomes JSON text. These are distinct
  from the native engine invocation arguments, which stay internal.
- Tests must cover Designer submission, type changes, removal of an object
  contract, child admission/serialization, mapping validation, incompatible roots,
  bounded values and actual RSS execution from the desktop/mobile run dialog.
- The deferred reusable UX scenario remains #1374 and stays gated on implemented
  UX approval and merge. Existing regressions and implementation smoke are required.
