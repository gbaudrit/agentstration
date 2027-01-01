---
title: Secrets and Vaults
sidebar_position: 7
---

# Secrets and Vaults

Agentstration resources never store credentials directly. A consumer such as a Model Provider stores a reference to a `Secret`; the Secret stores a key and a reference to a `Vault`; only the Vault provider stores the value.

Secrets and Vaults may belong to the instance, a tenant, or a workspace. Their ownership scope determines where they are stored. A separate local access-policy overlay determines which descendants may discover or use them. No descendant receives access by default, and changing access does not mutate the Secret or Vault resource definition.

```mermaid
flowchart LR
    Consumer["Model Provider, Tool, Agent, Flow or MCP"] -->|Secret reference| Secret["Secret resource"]
    Secret -->|Vault reference and key| Vault["Vault resource"]
    Vault --> Provider["Vault provider"]
    Provider --> Value["Encrypted value"]
```

## Initialize a Local Vault from the Console

1. Open **Vaults**, create a Vault with provider **Local**, and save it.
2. Open the Vault details page. An unavailable Local Vault displays **Initialize Local Vault**.
3. Confirm **Generate master key**.
4. Record and back up the file path displayed by the Console.

The browser does not generate, receive, or display the master key. The authenticated administrator request only tells the server to initialize the Vault. The server generates 32 cryptographically random bytes, Base64-encodes them, and creates the key file using create-only semantics. A concurrent or repeated request cannot overwrite an existing key.

By default the generated file is `secrets/master.key` under the configured `Data:Directory`. For example, with the default Web data directory it is under `src/Agentstration.Web/.agentstration/secrets/master.key`. If `AGENTSTRATION_MASTER_KEY_FILE` is set, that exact path is used instead.

The operation is available only to the `Administrator` policy. Its response contains the status and absolute key-file path, never the key material.

:::warning
Back up the master-key file separately from the encrypted secret payloads. If the key is lost, existing Local Vault values cannot be decrypted. If the key is copied, anyone with both the key and encrypted payloads may decrypt them.
:::

## Configure the master key outside the Console

Production deployments should normally mount a protected file and set:

```text
AGENTSTRATION_MASTER_KEY_FILE=/run/secrets/agentstration-master-key
```

The file must contain exactly one Base64-encoded 32-byte key. `AGENTSTRATION_MASTER_KEY` accepts the same value directly for development and bootstrap scenarios, but environment variables are more likely to be exposed through process inspection or deployment diagnostics and are not the preferred production mechanism.

If either a configured key file already exists or `AGENTSTRATION_MASTER_KEY` is present, Console initialization returns a conflict and does not modify anything.

## Create and use a Secret

1. Open **Secrets** and create a Secret.
2. Enter the human-readable **Display name** first. The Console derives **Name** and **Vault key** automatically.
3. Select the Vault and keep type **opaque**.
4. Review the generated identifiers and customize them only when the Vault requires a different storage key.
5. Save the Secret resource.
6. Use **Set value** or **Replace value**. The field is cleared after saving.
7. In a consuming resource, use the Secret selector. Only the Secret resource reference is persisted.

To use a Vault owned by an ancestor scope, first add a use grant on the Vault for the Secret's scope. The Console then offers that Vault in the Secret editor. To let a descendant consumer use an ancestor Secret, add a separate grant on the Secret. A grant to a tenant can optionally include its workspaces. Grants cannot target another tenant's branch, siblings, or ancestors.

An ancestor resource reference must name its exact `scopeRef`; an omitted scope means the consumer's own scope for Secret resolution. Names are never searched through parent scopes. Access is administered through `/api/resource-access-policies/{resourceUid}` with the overlay's own ETag. The current Secret and Vault endpoints still accept `usePolicy.grants` as a compatibility bridge for the Console and translate them into `discover` plus `use` overlay grants. For example:

One-use AEP Secret capabilities retain the exact consumer scope. After the host validates and consumes a capability, it opens a bounded internal system context only to load the exact Secret and Vault metadata. Their descendant-use grants are then re-evaluated against that retained consumer scope before the value is returned. This internal lookup does not grant the extension or the descendant caller permission to read ancestor resources through the Management API.

```json
{
  "usePolicy": {
    "grants": [
      { "scopeRef": "/tenants/11111111-1111-1111-1111-111111111111", "includeDescendants": true }
    ]
  }
}
```

This compatibility fragment shows the policy fields inside `properties`; a complete PUT also includes the resource's other required properties. The authoritative overlay is stored outside the resource document, so its changes do not alter the resource generation, integrity, or provenance. Management reads expose grant metadata, never the Secret value. Removing a grant immediately prevents subsequent resolutions through that path.

Workspace Secrets and Vaults use same-scope references without descendant grants. When no overlay exists, descendant discovery and use are denied. Resources with the same name at different scopes remain distinct, including their Local Vault encrypted values. The access overlay, master key, and encrypted payloads are stored separately from resource metadata; none belongs in a resource export.

For example, the Display name `Clé OpenAI — Production` produces:

```text
Name:      cle-openai-production
Vault key: cle-openai-production
```

**Name** identifies the Agentstration Secret resource and is used in its resource reference. **Vault key** identifies the entry inside the selected Vault. They are identical by default but remain separate because an external Vault may require a path such as `applications/agentstration/prod/openai/api-key`.

While creating the Secret, changing **Display name** updates both generated identifiers. Changing **Name** manually also updates **Vault key** until the Vault key itself is edited. After a field is customized manually, the Console preserves that customization. Existing Secret names are immutable when editing their metadata.

Secret values are write-only in the Management Plane. Resource reads, lists, YAML exports, Console state, and usage references contain only metadata and status such as `Configured` or `Missing`. There is deliberately no reveal action and no `GET` value endpoint.

The Pack Composer represents a workspace Secret as an installation binding to a Secret selected at installation time. It does not copy the Secret or its value into the Pack; Vaults cannot be selected for Pack export. Bootstrap account credentials are supplied from configuration, separately from managed Secrets. Backups or snapshots of Management resource metadata do not include Local Vault payload files or the master-key file; restore those protected files separately when values must survive a move.

The value operations are:

```text
PUT    /api/secrets/{name}/value
DELETE /api/secrets/{name}/value
```

Local Vault payloads use AES-256-GCM with a fresh nonce for every write. The encryption format, ciphertext, nonce, and authentication tag are stored separately from Management resource metadata. Runtime components resolve a Secret as late as possible through `ISecretResolver` and the provider registered for its Vault.

## Select a protected binding at Tool invocation

A published Tool Relay can declare a binding of kind `selection` at a JSON
Pointer in the source Tool's input contract. Each entry in `choices` has an
`alias` and an exact scoped `parameter` or `secret` reference. The caller
sees only the allowed markers, for example `[[p:standard]]` or
`[[s:production]]`. An alias uses up to 63 lowercase ASCII letters, digits,
periods, hyphens or underscores and starts with a letter. A marker must be
the entire value of its declared input field. Escaping, placing it inside
other text or moving it to a different field cannot select a binding.

The relay pins the chosen resource identity at publication. At invocation, a
Parameter keeps its declared JSON type and the source Tool validates the complete
business input. A Secret must target a string field and is resolved by the
protected Tool adapter under the current access policy. Rotation applies to
later invocations of the same relay version. The live Runtime replacement
switch has no effect on authorized Tool bindings.

## Operational rules

- Never commit `master.key`, `*.secret`, or a real exported credential.
- Back up the master key and encrypted payloads through separate protected procedures.
- Restore the same master key when restoring encrypted payloads.
- Replacing the master key does not re-encrypt existing values; they become unreadable.
- Deleting a Secret value removes its Vault payload. Deleting the Secret resource never reveals the old value.
- Logs, telemetry, exceptions, audit payloads, and SignalR messages must not contain key material or Secret values.
- Vault bootstrap credentials are platform credentials, not ordinary Agentstration Secrets; this avoids recursive Vault dependencies.

V1 does not implement reveal, rotation, version history, leasing, dynamic credentials, PKI, cloud Vault providers, or complete RBAC.
