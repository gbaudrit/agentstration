# Nantes - Alertes

Opt-in **Instance** profile, available under **System > Bootstrap profiles**
(`/settings/bootstrap`). Select **Nantes - Alertes**, choose its PostgreSQL document
connection, preview, satisfy any missing input, review again, then apply. The default Development profile does not select it.
No PowerShell resource-creation script is needed.
The profile supports both manual application and initial Bootstrap. Initial
Bootstrap opens authenticated Worker communications after topology creation,
materializes built-in resources and required extension contributions, then runs
discovery before creating its consumers. A compatible AWP Worker must be able to
connect while the authority is still initializing; discovery waits are bounded
by `Agentstration:Bootstrap:DiscoveryTimeout`.

## Prerequisites

- Enrolled, available `Agentstration.Extensions.OpenApi` and
  `agentstration.extensions.postgresql` contributions, version `1.0.0`.
- Configure the enrolled OpenAPI installation with `AllowedDomains` containing
  `data.nantesmetropole.fr`, using `ExtensionConfiguration` before Nantes (PR #1406),
  or its normal installation-options screen/startup settings. Keep destination
  policy enforced. Extension launch/enrollment remains external to this profile.
- An available AWP Worker capable of the discovered acquisition/discovery Flows.
- An available PostgreSQL Connected Service selected through the required
  `documents-database` binding. Its protected exports must satisfy the PostgreSQL
  JSONB Storage contract. The profile does not create a Vault, Secret or database
  connection and does not read another copy of the database password.
- For local standalone use, select **Nantes - Local PostgreSQL connection**
  (`nantes-postgresql`) before Nantes. That optional infrastructure profile retains
  the existing `NantesPostgreSql*` configuration inputs and provisions no database.
- In a managed preview, select `preview-postgresql-documents` first and bind its
  same-named connection. The preview recipe supplies the private credentials;
  `NantesPostgreSqlPassword` is unnecessary.

Optional `Agentstration:Bootstrap:Parameters:*` inputs and defaults:

| Suffix | Default |
| --- | --- |
| `NantesOpenApiUrl` | `https://data.nantesmetropole.fr` |
| `NantesNewsUrl` | Full Google News Nantes RSS request URL in the manifest |
| `NantesAlertsLimit` | `20` (integer) |

Nonempty configured values take precedence over authored defaults. Invalid types
are rejected. `Agentstration:Bootstrap:DiscoveryTimeout` defaults to ten minutes
and accepts one second through thirty minutes.

## Composition and limits

Ten ordered declarations publish the original Alertes Schema, configure JSONB
Storage against the selected connection, configure local content Storage, configure Nantes OpenAPI and Google News HTTP services, discover and
activate the two explicitly selected operations, create their Data Sources, then
create the aggregating Data Projection. No model or transformation Flow is added.

The supplied published Schema retains its `$defs`, `$ref` and nullable `anyOf`.
The explicit acquisition Schema represents nullable geolocation with the equivalent
`type: [object, null]` declaration supported by the bounded acquisition validator.
Content is unchanged: Nantes retains `{total_count, results}`; RSS retains the
builtin `{mediaType, content}` envelope and original XML.

Nantes responses and RSS use local Storage with a 10 MiB bound. The Projection
publishes a retained Snapshot to `nantes-alertes-content` for the retrieval Flow.
The JSONB Storage is available
as infrastructure for a Store.
Structured ingestion requires a Store with an adopted model and a mapping
confirmed in the Data Source. The HTTP/Data Source
limits delivered in #1218 are reused. No truncation, splitting or RSS parsing is
performed. If a real response exceeds an existing limit, the normal acquisition
reports its failure.

The first preview does not contact upstream services; discovery-dependent checks
are marked deferred. Apply shows discovery/Worker waits and the Flow Run link.
Successful prerequisites remain after a failure. Retry preserves existing resources
and Secret values; operator edits and disabled operations require explicit review.

After successful application, open the two Data Sources and run their normal
acquisition actions, then publish a Knowledge Snapshot from **Nantes - Alertes**.
Profile application itself does not fetch content or install refresh schedules.

After a Release build, an opt-in isolated live check is available from the
repository root:

```powershell
./scripts/bootstrap/test-nantes-alertes.ps1 -Live -Acquire
```

The smoke starts an isolated authority, extensions and Worker, applies the
**catalogue** twice, then verifies that the combined Projection's Knowledge
Snapshot records both live acquisitions and their exact local publications.
The smoke stops its own processes. It supplies a disposable password for
the configured PostgreSQL connection unless given a secure string explicitly.

The structured ingestion change in [PR #1511](https://github.com/gbaudrit/agentstration/pull/1511)
superseded direct JSONB storage of raw Nantes responses. Both acquisitions
publish to local content Storage. This smoke cannot establish a PostgreSQL
write. Testing structured publication through a Store requires a separate
scenario with an adopted model and a confirmed mapping.

## Composition migration

Existing installations can keep their `nantes-alertes-postgresql` connection; it
is the binding's default target and is never silently recreated or retargeted.
For a fresh local instance, compose `nantes-postgresql`, then `nantes-alertes`.
A preview can instead compose `preview-postgresql-documents`, then Nantes with an
explicit binding. Existing Vaults and Secrets are retained when upgrading; this
change neither deletes them nor rotates their values.

## Authoring RSS transformations

`nantes-alertes` retains the raw RSS response. It does not publish a content XSD or
configure transformations. To use the supplied generic RSS examples, explicitly
apply `rss-2-0-schemas`, then `rss-2-0-functions`, at Instance scope.

On the RSS Connected Service, open the discovered operation's **Content contract**
action. The operation's dedicated section provides a full-width adoption form.
Select the published `rss-2-0-xml` version, XML/RSS media type and `/content`
boundary, then adopt explicitly. The XSD validates XML, while the operation's JSON
transport envelope remains separate. Return to the Data Source configuration and
explicitly adopt the new operation revision before saving; existing pins are not
silently changed.

Acquire one sample and use **Recalculate preview** after editing transformations.
Selecting a left card inspects its already calculated intermediate value; it does
not reacquire content. Failed transformations retain the raw sample. During the
Console session, returning to the saved source restores its sample reference and
rechecks authorization. Samples still expire after 15 minutes and are lost when
the server restarts; **Replace sample** deliberately fetches a fresh response.

After `json.explode`, add `json.project` and choose **Properties to keep**, for example
`title`, `description`, `publishedAt` and `link`. This preserves every article and
its order while projecting each record's contract. Use the activation switch to
exclude a draft step without losing its configuration, and recalculate on the same
sample. Collapsing a card does not change the selected preview.

The unreleased `json.project` 1.0.0 descriptor changed for this assistant. Use fresh,
disposable Development state (or perform the intended local reseed) before applying
the profiles; keep prior data intact. Published versions are not silently rewritten.

To retain one Artifact per news item directly in this Data Source, append
`artifact.explode` after `json.project`, select the declared root collection (`$`,
empty JSON Pointer) and keep `arrayItems`. The preview returns one inline Artifact
per projected item without publishing. A production acquisition prepares and seals
the existing Storage record set, then registers each item independently. Knowledge
consumes these item Artifacts directly; do not add a second explosion there.
Reseed disposable Development state explicitly for the unreleased updated
`artifact.explode@1.0.0` descriptor as well. Existing user publications are immutable.

To reuse the complete sequence as one Flow, apply the optional
[`rss-2-0-flow`](../rss-2-0-flow/README.md) profile after the two RSS profiles.
It publishes the editable `rss-2-0-items@1.0.0` Flow with `title`, `description`,
`publishedAt` and `link` retained per article. Select this exact Flow in place of
the equivalent direct function calls; profile application does not modify existing
Data Sources or perform an acquisition.
