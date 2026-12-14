# Hindsight Storage extension

This optional extension contributes a Hindsight ConnectedServiceType, a StorageType and an independent bank StoreType. It uses the Hindsight 1.3.2 REST API.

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
