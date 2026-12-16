# Nantes — RSS, OpenAPI and Knowledge

Select **Nantes - RSS, OpenAPI and Knowledge** in **System → Bootstrap profiles**
and apply `rss-2-0-complete` to the Instance. The profile installs both
structured Data Sources, their published default Queries and Tools, and the
Knowledge Source in one application.

| Resource | Published configuration |
| --- | --- |
| `rss-2-0-actualites` | Google News RSS. Its XML adapter and materialization write one record per item to `RssItems`. |
| `nantes-metropole-alertes` | Nantes Métropole OpenAPI. Its materialization writes one record per entry in `results` to `NantesAlerts`. |
| `nantes-metropole-knowledge` | The Knowledge Source retains the two sealed acquisitions as separate contributions in each Snapshot. |

Both Stores share one PostgreSQL JSONB Storage. Bootstrap publishes the
`get` Query against each adopted model and exposes it as a Tool in the source's
managed ToolSet. Each producer binding reserves its EntitySet and configures a
one-hour freshness window with on-demand refresh. Feed retrieval and Knowledge
projection run when requested.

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
   **Definition → Storage** shows that the projection retains existing publications.
   Start a projection under **Projections**, then inspect both contributions and
   their provenance under **Snapshots**. A missing or stale input can trigger a refresh.
4. Under **Consultation**, select `actualites` and run
   `{"$select":"title,publishedAt","$orderby":"publishedAt desc"}`.
   Select `alertes` to query `titre` and order by `debut desc`. Publish the Knowledge
   access Tools from **Tools** to use these same contributions from an Agent.

A Snapshot activates only after the projection has resolved its output. Each
contribution retains its exact entity set, adopted revision and publication.
Knowledge references both publications without writing or combining their rows.
Open the global Flow from **Projections** to follow refresh and publication.
Reused acquisitions appear under provenance. Applying this revised profile to a
fresh database installs the Store configuration. Bootstrap skip behavior on
already-installed resources does not change their definitions.
