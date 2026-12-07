# Nantes — RSS, OpenAPI and Knowledge

Select **Nantes - RSS, OpenAPI and Knowledge** in **System → Bootstrap profiles**
and apply `rss-2-0-complete` to the Instance. The profile installs both
structured Data Sources, their published default Queries and Tools, and the
Knowledge Source in one application.

| Resource | Published configuration |
| --- | --- |
| `rss-2-0-actualites` | Google News RSS. Its XML adapter and materialization write one record per item to `RssItems`. |
| `nantes-metropole-alertes` | Nantes Métropole OpenAPI. Its materialization writes one record per entry in `results` to `NantesAlerts`. |
| `nantes-metropole-knowledge` | The Knowledge Source combines the two materialized sources and writes each snapshot to the `nantes-snapshots` collection in `nantes-metropole-knowledge-content`. |

Both Data Spaces share one PostgreSQL JSONB Storage. The Knowledge collection
uses a separate PostgreSQL JSONB Storage on the same connection. Bootstrap
publishes the `get` Query against each adopted model and exposes it as a
Tool in the source's managed ToolSet. Feed retrieval and Knowledge projection
run when requested.

## Inputs

Use a provisioned PostgreSQL database and role, an enrolled PostgreSQL
extension with its PostgreSQL and JSONB contributions available, an enrolled
OpenAPI extension and a connected AWP Worker. Allow `data.nantesmetropole.fr`
in the OpenAPI extension's destination configuration. If you override the
origin, allow the configured host instead.

The database needs the extension's `asc_jsonb` layout. For an empty development
database, enable `PostgreSqlDocuments:ProvisionSchema` on the extension with a
role that may create the layout. Supply
`Agentstration:Bootstrap:Secrets:PostgreSqlDocumentsPassword` through the
Bootstrap secret input or private configuration.

Optional keys under `Agentstration:Bootstrap:Parameters` have the following defaults.

| Key | Default |
| --- | --- |
| `PostgreSqlDocumentsHost` | `localhost` |
| `PostgreSqlDocumentsPort` | `5432` |
| `PostgreSqlDocumentsDatabase` | `agentstration_documents` |
| `PostgreSqlDocumentsUsername` | `agentstration` |
| `RssNewsQuery` | `Nantes when:1d` |
| `NantesOpenApiUrl` | `https://data.nantesmetropole.fr` |
| `NantesAlertsLimit` | `20` |

## Run the example

1. Preview and apply the profile. Bootstrap discovers the Google News RSS and
   Nantes Métropole OpenAPI operations through the Worker. It creates and
   publishes both `get` Queries and their Tools using the adopted Data Space
   models, before any acquisition is needed.
2. Start an acquisition from **Actualités RSS 2.0** and from
   **Nantes - Alertes Métropole**. After each acquisition succeeds, open its
   **Queries** section and preview `get` on that acquisition. Open the Query's
   Tool and execute it with the default input to read the latest retained
   publication.
3. Open **Nantes - Alertes et actualités** under **Knowledge Sources**.
   **Definition → Storage** shows the JSONB destination and collection. Start a
   projection under **Projections**, then inspect the snapshot and its provenance
   under **Snapshots**. The projection uses recent successful acquisitions from
   both bindings and requests a refresh when an input is missing or stale.

Knowledge publishes both inputs together in one JSONB publication. The default
limit is 10,000 documents per publication, subject to the applicable byte and
execution budgets. If the combined result exceeds the count limit, the Snapshot
retains the first documents in the order received. The projection is published
with a warning that shows how many documents were omitted. Configure `Agentstration:StructuredIngestion:MaximumRecordsPerPublication`
on the authority and PostgreSQL extension. Under **Projections**, open the
global Flow as soon as the projection is admitted. It shows new acquisitions,
transformation, projection and publication. Reused acquisitions appear under
provenance. Where the provider reports counts, the publication step shows the
documents prepared while sealing and Snapshot activation complete. Reapplying the same inputs skips installed resources and
active Query exposures. Use a fresh seed to apply the JSONB Knowledge destination
if this profile was previously installed with local Knowledge output.
