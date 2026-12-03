# RSS 2.0 materialization

For a single application that also declares the RSS schemas, PostgreSQL Storage
and Data Source, use [RSS 2.0 complete structured ingestion](../rss-2-0-complete/README.md).

Apply `rss-2-0-schemas`, the PostgreSQL profile `preview-postgresql-documents` with its configured connection, then this opt-in profile. The plan declares the effective model and mapping and the proposed DataSpace adoption. A second apply skips the published definition and adopted model. Applying these profiles does not acquire a feed or run an LLM.

## Bind a Data Source

A producer declaration can follow the existing Connected Service operation discovery and the two manifests above. The example uses an operation with the symbolic discovery and output names `rss-fixture-operations` and `rss`. Substitute the names of the configured discovery in your deployment.

```yaml
apiVersion: agentstration.io/v1
kind: DataSource
metadata:
  name: rss-item-source
definition:
  displayName: RSS item source
  materializationBinding:
    materialization:
      name: rss-items-mapping
      version: 1.0.0
    dataSpace:
      name: rss-items
    modelVersion: 1.0.0
    technicalAdaptation:
      name: rss-2-0-mapping
      version: 1.0.0
  dataset:
    rule: {}
    acquisition:
      parameters: {}
      operation:
        resourceRef:
          name: rss-fixture-operations
          output: rss
```

The `BootstrapMaterializationAndDataSpaceCanBePlannedAndReappliedBeforeRssAcquisition` integration test exercises the three declarations using a synthetic local RSS response and a disposable PostgreSQL provider. Set `AGENTSTRATION_TEST_ASC_POSTGRES` to a disposable database connection when running the test. The acquisition itself runs only once the repeat application has been verified.

## Console

Choose **Définition → Stockage** from a Data Source. In automatic mode review the proposed mapping; select a root explicitly when several collections are eligible. Open customization to deselect an embedded collection or change supported correspondences and names. The sample action captures an ephemeral response for design review. Saving the Data Source applies its binding to the confirmed publication and adoption.

The **Matérialisations** collection is available from **Storages**. Open a definition's **Versions** section to inspect a historical mapping. The YAML section exports the selected effective version with inline logical definitions. Bootstrap and a Pack can use that declaration without regenerating the model or the mapping.
