# RSS 2.0 item transformation Flow

This opt-in Instance Bootstrap profile creates the ordinary, editable
`default/rss-2-0-items` Flow and publishes/activates version `1.0.0`.
It is not a system-managed builtin and is not included in Development startup.

## Apply

In **System > Bootstrap profiles**, compose these profiles in this order at
Instance scope, preview the plan, then apply it:

1. `rss-2-0-schemas`
2. `rss-2-0-functions`
3. `rss-2-0-flow`

The first two profiles provide the exact published XML/JSON/mapping contracts and
`rss-2-0-xml-to-json@1.0.0`. Native JSON and Artifact functions are provisioned by
the product. This profile uses their existing `1.0.0` versions and changes no
function contracts. Reapplying skips an existing Flow; it does not overwrite its
edits or immutable versions. Use the normal Designer and explicit publication for
later changes.

## Content sequence

```text
Acquired RSS XML string
  → rss-2-0-xml-to-json
  → json.explode (/items)
  → json.project (/title, /description, /publishedAt, /link)
  → artifact.explode (root collection, arrayItems)
  → one JSON Artifact per article
```

The authored Flow receives the XML string directly. The first function validates
it against the exact published RSS XSD, then validates the converted JSON contract.
There is no authored `value`/`parameters` input envelope. Item and projected output
contracts are derived from the exact declared contracts during publication;
optional absent properties stay absent. No sample supplies schema authority.
The existing limits apply, including at most 100 records and 64 KiB per record
collection; the Flow does not truncate or fetch additional pages. An empty item
collection is rejected by `json.explode`.

For **Nantes - Actualités des dernières 24 heures**, follow the operation content
contract adoption in the [Nantes profile](../nantes-alertes/README.md#authoring-rss-transformations),
then explicitly adopt the new operation revision in the Data Source. Replace the
four equivalent direct function calls with the published `rss-2-0-items@1.0.0`
Flow in its transformation sequence. Do not retain both sequences: that would
transform the same content twice. The Data Source supplies the acquired XML content
to the Flow; acquisition remains outside it.

Inspect the same raw sample with **Recalculate preview**. Preview prepares inline
Artifacts only. An explicit production acquisition publishes one independent JSON
Artifact per article through the Data Source's configured content Storage.
For structured ingestion, map the four fields to an EntitySet in the selected
Store's adopted model. Applying this profile
neither calls the RSS endpoint nor acquires, publishes content, schedules refresh,
changes existing Data Sources, nor activates a Knowledge Snapshot. Knowledge
consumes the resulting item Artifacts without repeating the upstream conversion.

## Run from the Designer

Open the Flow's draft in the Designer. The Input step uses **Text** as its input
type. Choose **Run draft**, paste RSS XML directly into **Input text** (without
JSON quotes or escaping), then run the saved revision. The wider dialog remains
bounded on desktop and mobile. The first conversion validates the RSS XSD.

For other Flows, **JSON object** input can have an optional object contract. With
no business contract the input still has to be an object. When an object is passed
to a text-consuming child Flow it is serialized to JSON text; choose `.content`
explicitly when the required text is an envelope's XML content.
