# Nantes Workspace Pack qualification

The fixture builds one reproducible agentstration/nantes distribution at version 1.0.1. Its Nantes profile at version 1.0.1 has 31 shared roots and two model roots per active variant. The archive contains four model documents, two for Ollama and two for Foundry. Selecting the qualification-marker profile at version 1.0.0 adds one independent schema. The original Instance profiles remain available as separate qualification inputs.

The archive uses the publisher namespace agentstration.nantes. Workspace references between packaged resources use that namespace and resolve in the application target. The separate nantes-postgresql Instance profile provides the borrowed connection, Vault and Secret. The provider and runtime are authorized at their owning scopes. The Workspace model documents select them by exact reference. The Secret value is supplied by the owning deployment.

The Instance profile `rss-2-0-complete@1.1.1` declares the exact AEP catalogue prerequisites for startup. The qualification fixture takes its business roots from that version and verifies their continuity with the historical distribution described below.

| Historical declaration in rss-2-0-complete@1.1.0 | Target and authority | Reference or capability |
| --- | --- | --- |
| Schema rss-2-0-xml | Workspace, Pack | RSS 2.0 XML representation |
| Schema rss-2-0-json | Workspace, Pack | RSS 2.0 JSON representation |
| Schema rss-2-0-mapping | Workspace, Pack | Exact XML and JSON schemas and built-in XML transformation |
| Schema nantes-metropole-alertes-response | Workspace, Pack | Nantes OpenAPI response |
| Vault rss-2-0-postgresql-vault | Instance, borrowed | nantes-alertes-vault |
| Secret rss-2-0-postgresql-password | Instance, borrowed | nantes-alertes-postgresql-password under the Vault |
| ConnectedService rss-2-0-postgresql | Instance, borrowed | nantes-alertes-postgresql and native credential exports |
| Storage rss-2-0-postgresql | Workspace, Pack | PostgreSQL JSONB storage type and borrowed connection |
| DataMaterialization rss-items-mapping | Workspace, Pack | Published RSS JSON schema |
| Store rss-2-0-articles | Workspace, Pack | Workspace storage and RSS materialization |
| ConnectedService rss-2-0-google-news | Workspace, Pack | Exact Instance `default/http-endpoint@1.0.0` type |
| ConnectedServiceOperationDiscovery rss-2-0-google-news-operations | Workspace, verified Pack command | Google News service and exact RSS operation output |
| DataSource rss-2-0-actualites | Workspace, Pack | RSS operation, materialization, Store and technical adaptation |
| ConnectedService nantes-metropole-openapi | Workspace, Pack | Nantes Metropole OpenAPI contribution |
| ConnectedServiceOperationDiscovery nantes-metropole-operations | Workspace, verified Pack command | OpenAPI service and exact alerts operation output |
| DataMaterialization nantes-metropole-alertes-mapping | Workspace, Pack | Nantes response schema |
| Store nantes-metropole-alertes | Workspace, Pack | Workspace storage and Nantes materialization |
| DataSource nantes-metropole-alertes | Workspace, Pack | Alerts operation, materialization and Store |
| DataSourceQueryExposure rss-2-0-actualites | Workspace, verified Pack command | Exact RSS DataSource query and tool exposure |
| DataSourceQueryExposure nantes-metropole-alertes | Workspace, verified Pack command | Exact Nantes DataSource query and tool exposure |
| StoreProducerBinding nantes-alerts-producer | Workspace, Pack | Alerts DataSource and corresponding Store |
| StoreProducerBinding rss-articles-producer | Workspace, Pack | RSS DataSource and corresponding Store |
| Schema nantes-classified-records | Workspace, Pack | Classified record output |
| DataMaterialization nantes-classified-records-mapping | Workspace, Pack | Classified record schema |
| Store nantes-classified-records | Workspace, Pack | Workspace storage for classified records |
| Knowledge nantes-metropole-knowledge | Workspace, Pack | Alert, news and classified corpus requirements |
| KnowledgeBinding nantes-metropole-knowledge-local | Workspace, Pack | Knowledge units, two DataSources and the classified Store |
| ModelProvider nantes-ollama | Instance, borrowed | bootstrap-ollama or the Instance foundry administration profile |
| ModelProfile nantes-ollama-chat | Workspace, active Pack variant | nantes-tool-chat with tool support |
| Agent nantes-veille-memoire | Workspace, Pack | Tool chat, built-in runtime, query tools and per-initiator Hindsight memory |
| ModelProfile nantes-ollama-classifier | Workspace, active Pack variant | nantes-json-classifier with JSON object output |
| Agent nantes-item-classifier | Workspace, Pack | JSON classification role and exact runtime |
| Flow nantes-classification | Workspace, Pack | Published classifier revision and Knowledge binding |
| Flow nantes-classification-projection | Workspace, Pack | Exact classification Flow, built-in function and classified schema |
| Projection nantes-classified-records | Workspace, Pack | RSS and alerts data, projection Flow and output binding |
| StoreProducerBinding nantes-classified-records-producer | Workspace, Pack | Projection and classified Store |
| Agent nantes-corpus-classe | Workspace, Pack | Tool chat and published corpus query |

Workspace A uses the existing target and selects Ollama. Workspace B selects Foundry and starts as a symbolic name under the authorized Tenant. Acquisition uses deterministic model inventories and data fixtures by default. Live provider and acquisition runs retain their own evidence. The separate nantes-alertes profile remains the historical raw-acquisition witness with its own local publication and PostgreSQL evidence.

The NantesPackQualificationTests fixture builds the same verified ZIP twice and compares the bytes. Setting AGENTSTRATION_TEST_NANTES_PACK_OUTPUT to a file path writes that exact archive for import qualification. The archive includes the independent qualification-marker profile.

Setting `AGENTSTRATION_TEST_NANTES_UPGRADE_PACK_OUTPUT` writes the verified 1.0.2 archive. It retains the Nantes profile and the marker schema and adds a model profile to `qualification-marker`. Select `Agentstration:Bootstrap:Parameters:NantesQualificationUpgradeModel` for `qualification-marker` when planning the upgrade.

`InspectCanonicalNantesDeclarativePlansWithNativeHandlersOffline` runs both approved plans with SQLite-backed journals and native extension descriptors. Set `AGENTSTRATION_TEST_NANTES_CANONICAL_PACK` to the verified ZIP. `AGENTSTRATION_TEST_NANTES_DISCOVERY_FIXTURE=1` supplies deterministic typed operation manifests while keeping all outbound HTTP disabled. `AGENTSTRATION_TEST_NANTES_STORAGE_FIXTURE=1` also exposes the PostgreSQL descriptor through an in-process handler and runs the PostgreSQL provider’s CSDL validation locally. The test records the approved roots, native receipts and the steps that stop in the offline environment.

With both fixtures enabled, `AGENTSTRATION_TEST_NANTES_DOCUMENT_FIXTURE=1` exercises Core’s protected Storage binding and native ASC document description through an in-process transport. The provider describes the exact adopted CSDL with the PostgreSQL implementation. The fixture uses a non-redeemed loopback callback, opens no database connection, and exercises producer registration and query publication independently of live acquisition or PostgreSQL queries.
