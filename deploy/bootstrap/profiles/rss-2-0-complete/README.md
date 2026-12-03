# RSS 2.0 complete structured ingestion

Select **RSS 2.0 - Complete structured ingestion** in **System → Bootstrap profiles**
and apply it to the Instance. A single selection declares the XML and JSON
schemas, the XML-to-JSON adapter, a protected PostgreSQL connection and JSONB
Storage, the versioned RSS mapping, a DataSpace with the adopted model, and the
RSS operation and Data Source. The DataSpace and its Storage have dedicated
resource names. The published RSS schemas and mapping use the same names and
declarations as the reusable RSS profiles.

## Inputs

Use a provisioned PostgreSQL database and role, an enrolled PostgreSQL
extension with its PostgreSQL and JSONB contributions available, and a
connected AWP Worker for operation discovery. The database needs the extension's
`asc_jsonb` layout. For an empty development database, explicitly enable
`PostgreSqlDocuments:ProvisionSchema` on the extension with a role that may create
the layout. Supply
`Agentstration:Bootstrap:Secrets:PostgreSqlDocumentsPassword` through the
Bootstrap secret input or private configuration. The profile uses the same
PostgreSQL connection keys as the preview deployment recipe.

Optional keys under `Agentstration:Bootstrap:Parameters` have the following defaults.

| Key | Default |
| --- | --- |
| `PostgreSqlDocumentsHost` | `localhost` |
| `PostgreSqlDocumentsPort` | `5432` |
| `PostgreSqlDocumentsDatabase` | `agentstration_documents` |
| `PostgreSqlDocumentsUsername` | `agentstration` |
| `RssNewsQuery` | `Nantes when:1d` |

## Run the RSS scenario

1. Preview and apply the profile. Bootstrap discovers the governed Google News
   RSS operation from its request shape and binds the Data Source to
   `rss-2-0-articles`. The application progress shows discovery while the Worker runs.
2. Open **Actualités RSS 2.0** (`rss-2-0-actualites`), then start an acquisition.
   One logical RSS item becomes one independently queryable record in
   `RssItems`. Structured ingestion uses the pinned XML-to-JSON adapter and mapping.
3. After the first successful publication, use the Data Source's **Queries**
   and **Tools** sections to publish a Query against the acquired records and
   expose it as a governed Tool. Query publication validates an available
   acquisition. The Bootstrap application configures the resources and leaves
   feed acquisition to the explicit runtime action.

Reapplying the same inputs skips the resources already installed. An installed
Data Source can be edited in the Console. Review resource changes separately
from a replay of the profile.
