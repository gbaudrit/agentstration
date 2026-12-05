# Nantes — RSS, OpenAPI and Knowledge

Select **Nantes - RSS, OpenAPI and Knowledge** in **System → Bootstrap profiles**
and apply `rss-2-0-complete` to the Instance. The profile installs both
structured Data Sources, their published default Queries and Tools, and the
Knowledge Source in one application.

| Resource | Published configuration |
| --- | --- |
| `rss-2-0-actualites` | Google News RSS. Its XML adapter and materialization write one record per item to `RssItems`. |
| `nantes-metropole-alertes` | Nantes Métropole OpenAPI. Its materialization writes one record per entry in `results` to `NantesAlerts`. |
| `nantes-metropole-knowledge` | The Knowledge Source combines the two materialized sources and writes snapshots to `nantes-metropole-knowledge-content`. |

Both Data Spaces share the profile's PostgreSQL JSONB Storage. Bootstrap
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
3. Open **Nantes - Alertes et actualités** under **Knowledge Sources** and
   start a projection. The projection uses recent successful acquisitions from
   both bindings. When an input is missing or stale, it requests a refresh.
   Inspect the resulting snapshot and its provenance in the Knowledge Source.

Reapplying the same inputs skips the installed resources and active Query
exposures. The catalogue key is unchanged, so an installation of the earlier
RSS-only profile can preview and apply the missing Nantes and Knowledge
resources under the same profile.
