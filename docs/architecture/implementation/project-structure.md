# Project structure

The solution groups domain contracts, use cases, adapters, storage, and hosts into explicit projects:

```text
src/
  Agentstration.Application/          Work and Workplace use cases
  Agentstration.Infrastructure/       Local adapters and composition support
  Agentstration.Resources/            Generic resource identity, metadata, scope and references
  Agentstration.ResourceManagement*/  Generic resource lifecycle ports, use cases and storage
  Agentstration.Agents/               Agent definitions, revisions, deployments and provisioning
  Agentstration.Triggers/             Trigger configuration, occurrences, firing and history
  Agentstration.Models/               Model provider and profile resources
  Agentstration.Tools/                Tool resources, definitions, hooks and governance
  Agentstration.Secrets/              Vault and Secret resource model
  Agentstration.Identity*/            Identity, authorization, PAT and audit boundaries
  Agentstration.Extensions*/          Extension registration, inventory and AEP enrollment
  Agentstration.Packs*/               Pack installation, authoring and composition
  Agentstration.Sources*/             Source and Source Registry resources and use cases
  Agentstration.Artifacts*/           Staged and durable Artifact lifecycle and API
  Agentstration.DataSources*/         Governed origins, profiles, acquisitions and API
  Agentstration.Storage*/             Storage configurations, contracts and API
  Agentstration.Stores*/              Store profiles, lifecycle, bindings and API
  Agentstration.Knowledge*/           Releases, units, Projections, Snapshots and retrieval
  Agentstration.Parameters*/          Scoped nonsecret Parameter resources
  Agentstration.Schemas*/             Format-neutral Schema drafts and immutable versions
  Agentstration.ResourcePlanning*/    Resource Plan lifecycle and relational storage
  Agentstration.Runtime.*/            Runtime contracts, Core, persistence and Worker adapters
  Agentstration.Tools.SourceRegistry/ Offline Source Version validation and digest .NET tool
  Agentstration.Flows.*/               Flow model, use cases, contracts and SQLite
  Agentstration.Work*/                Work model, contracts, API and SQLite
  Agentstration.Console.*/            Operations Console typed clients and Razor presentation
  Agentstration.Api/                  Server REST, OpenAPI, MCP, SignalR and HTTP security transport
  Agentstration.Web*/                 Standalone composition root, Flow Designer and shared UI components
  Agentstration.Workplace.*/          End-user client, components and host
  Agentstration.AppHost/              Aspire development orchestration
tests/
  Agentstration.*.Tests/              MSTest behavior and architecture checks
docs/
  ...                                 Version-controlled product documentation
```

See [Architecture: current implementation](current-state.md#solution-tree) for the wider project inventory. The independent
`Agentstration.Runtime.Worker.MicrosoftAgentFramework` process executes assignments
over AWP. The optional `Agentstration.Extensions.Hindsight` process supplies
Storage and Store types over AEP.

## Storage resource family

`Agentstration.Storage.Contracts`, `Agentstration.Storage` and
`Agentstration.Storage.Api` own selectable Storages and governed immutable types.
See [the Storage vertical](storage-vertical.md) for project dependencies and
composition. Infrastructure connects the provider adapters to
`Agentstration.Stores`, which owns Store profiles, allocation, producer rules
and retirement. [Service registration](service-registration.md) wires these
services into the server.
