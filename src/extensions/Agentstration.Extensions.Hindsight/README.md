# Hindsight Storage extension

This optional extension contributes a Hindsight ConnectedServiceType, a StorageType and an independent bank StoreType. It uses the Hindsight 1.3.2 REST API.

Authenticated AEP clients can read catalogue `hindsight@1.0.0`. Its neutral `hindsight-types@1.0.0` profile selects the native Connected Service and Storage type manifests. Bootstrap resolves installation authority and applies approved selections. Store lifecycle and business operations use their existing ASC and MCP contracts.

Catalogue `hindsight@1.1.0` includes `hindsight-connection@1.0.0`. Supply the Hindsight API origin in the Connected Service unit's `endpoint` slot and an exact Instance Secret reference in its `token` slot. The Storage unit maps the resulting service exports to the Hindsight requirements.

With `Hindsight:RetainEnabled` enabled, catalogue `hindsight@1.2.0` offers `hindsight-memory@1.0.0`. It adds the `hindsight-memory` read-write Store profile draft. After approval creates or retains the draft, publish its exact version. Materialize `recall` and `retain` from the exact enrolled installation when needed, then activate them using the published Store profile. Each step uses its own [approved Bootstrap operation](../../../docs/reference/declarative-bootstrap.md).

Catalogue `hindsight@1.3.0` offers `hindsight-recall@1.0.0` in every configuration. It uses `hindsight-bank-recall` and keeps the existing Instance Store profile address `default/hindsight-recall`.

With `Hindsight:ReflectEnabled` enabled, catalogue `hindsight@1.4.0` offers `hindsight-reflect@1.0.0`. It uses `hindsight-bank` with both `recall` and `reflect`. Both catalogues reuse the connection inputs above. Publish the selected draft and activate its Tools through the separate approved operations.

## Migrate an installation to catalogue delivery

For a new installation, select **Enroll only** to establish authenticated AEP discovery. Use the resulting exact installation pin for subsequent Bootstrap approvals. A dependency-only composition can select the Connected Service unit and offer the ConnectedServiceType unit as its exact prerequisite. Approve a complete profile separately to add the Storage and the selected Store profile draft. Review the additional publication and Tool effects before approving them. [Bootstrap catalogue and approval contracts](../../../docs/reference/declarative-bootstrap.md)

For an existing installation, keep its registration, owning scope, protected credentials and bank identity key. Retain the existing exact Store profile publications and Storage that current Stores already adopted. Review any new catalogue selection against those native identities before approval. An explicit compatible migration can change a mutable selection, while existing Stores continue to use their adopted publication and bank locator. [Store profile adoption](../../../docs/decisions/0311-store-profiles-select-storage-and-store-type.md)

## Develop with Aspire

```sh
dotnet run --project src/Agentstration.AppHost --launch-profile https-Hindsight
```

The profile opts into managed Hindsight and shared-key enrollment. Aspire runs the Hindsight 1.3.2 API container on port `18888`, enables its built-in Bearer authentication, and starts the extension after the server passes its health check. Hindsight uses embedded PostgreSQL with `pgvector` and a named volume scoped to the AppHost instance and slot. The extension's bank identity key is stored under the slot data directory.

Initial bootstrap enrolls the extension and creates the `hindsight-development` Connected Service and Storage, then publishes the `hindsight-recall` Store Profile version `1.0.0` and enables its governed `recall` Tool. Use that version to provision a Store. The profile provides local embeddings and can start without a generative model or hosted API key.

`Agentstration:Bootstrap:ExtensionDependencyTimeout` bounds the wait for enrollment and required contributions and defaults to ten minutes. The Console uses the following settings for AEP descriptor discovery across extensions. Configure them on AppHost or directly on the Console.

| Setting | Default | Purpose |
|---|---|---|
| `Agentstration:Aep:Discovery:Timeout` | `00:05:00` | Timeout for each AEP descriptor request. |
| `Agentstration:Aep:Discovery:RetryCount` | `2` | Additional attempts after an HTTP timeout. Set `0` for a single attempt. |

If `aep_discovery_timeout` persists, check the Hindsight extension and restart AppHost on the same slot to reuse completed Bootstrap resources.

The AEP extension listens on HTTP port `5191` by default. When enabled with a launch profile using pairing codes, Aspire announces the pairing page on the extension's endpoint. Use a stable port for an enrollment that must survive AppHost restarts. `Agentstration:DynamicApplicationPorts=true` also applies to the Hindsight extension.

If a pending pairing request still shows an old port, stop the AppHost and move the extension's unpaired state file `aep-pairing/hindsight-extension.json` out of the selected slot data directory. On restart, pair the newly announced instance with a fresh code. Keep the `hindsight-bank-identity` directory and the Hindsight database so existing banks keep their identity.

| AppHost setting | Purpose |
|---|---|
| `Hindsight:Enabled` | Opt into Hindsight when using another Aspire launch profile. |
| `Hindsight:Port` | Stable host port for the managed API. Set a distinct port per concurrent AppHost slot. |
| `Hindsight:ExtensionPort` | Stable HTTP port for the AEP extension and its pairing page. Defaults to `5191`. |
| `Hindsight:DatabaseUrl` | Optional PostgreSQL URL for the managed server, supplied as a secret. The database must support `pgvector` with the default server configuration. |
| `Hindsight:Llm:Provider` | Managed generative LLM provider. The default `none` publishes the recall-only StoreType. A configured LLM also publishes the StoreType with `reflect`. |
| `Hindsight:Llm:Model`, `Hindsight:Llm:BaseUrl`, `Hindsight:Llm:ApiKey` | Settings forwarded to the managed Hindsight container when a provider is configured. Use an endpoint reachable from the container and supply the key as a secret if required by the provider. |
| `Hindsight:Provisioning=External` | Start the extension and use an existing API. Set `Hindsight:Endpoint` to its HTTPS origin or a loopback HTTP origin. Set `Hindsight:ReflectEnabled=true` when that server supports `reflect`. |
| `Hindsight:Bootstrap` | Defaults to true in managed mode and false in external mode. External bootstrap requires `Hindsight:ApiToken`. With initial bootstrap disabled, apply the profile or configure the resources explicitly. |

Use .NET user secrets or environment variables to supply secret AppHost settings. The OCI catalogue publishes the AEP extension image as `extension-hindsight`. CI builds the image and verifies authenticated discovery, restart, and enrollment with the recall-only contribution.

Run the extension with `dotnet run --project src/extensions/Agentstration.Extensions.Hindsight`. Use the AEP enrollment configuration and supply the following extension settings.

| Setting | Purpose |
| --- | --- |
| `Hindsight__AllowedClients__0` | Exact authorized AEP client identity |
| `Hindsight__AllowPairedClient` | Permit authenticated paired clients in PairingCode enrollment mode |
| `Hindsight__AllowedHosts__0` | Allowed Hindsight API hostname |
| `Hindsight__AllowLoopbackWithoutTls` | Enable plain HTTP on an explicitly allowed loopback host for local testing |
| `Hindsight__BankIdentityKey` | A base64-encoded random 32-byte key obtained from the deployment secret store |

Preserve the bank identity key across extension restarts and restoration. Only the extension requires it. Each configured Storage selects a protected ConnectedService exporting the API endpoint and a bearer token. Use a dedicated managed API namespace. Reserve the `agentstration-` bank identifier prefix for this extension.

`store.ensure` derives a protected bank identifier from the installation, owning scope and Store UID. A retry resolves the same bank. The extension sends an empty create body to Hindsight 1.3.2. The database inserts missing rows conditionally, and the empty body leaves the existing profile fields intact. `store.inspect` reads the bank's configuration and reports a missing bank or conflicting overrides. The Store profile options set the budgets for `recall` and `reflect`.

The current contribution offers `recall` and `reflect` as governed reads. The Hindsight retain endpoint can create a missing bank and the server API has no retirement fence for a pending write. Policies requiring managed deletion therefore fail capability validation before allocation. The bank locator is held in protected allocation evidence.

The in-process conformance tests exercise the defined REST requests with a deterministic HTTP boundary. Live-provider qualification uses a disposable dedicated Hindsight deployment. See the [provider integration issue](https://github.com/gbaudrit/agentstration/issues/1592).

Managed development also publishes `hindsight-bank-memory@1.0.0` and the
`hindsight-memory@1.0.0` Store Profile. The retain operation accepts bounded
text and uses the protected Core operation UID for Hindsight's asynchronous
submission and document identity. It reports whether Hindsight stored the
text or accepted it for processing. The AppHost enables an operation validator
on Hindsight that requires a lifecycle proof to create an Agentstration bank.
Missing banks therefore cannot be created by an ordinary write. Keep
`Hindsight:RetainEnabled` disabled on standalone extensions unless the
Hindsight server enforces the same bank creation policy. Managed deletion is
outside this profile.
