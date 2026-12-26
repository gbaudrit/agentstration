# Deployable containers and processes

The [interactive C4 L2 view](../interactive.mdx) shows the processes and persistent stores that make up Agentstration. The server hosts the [application components](server-components.md). A separate Runtime Worker executes each assigned Run.

| C4 container | Executable | Responsibility |
| --- | --- | --- |
| Authoritative server and API | `Agentstration.Web` | Owns APIs, application services, background processing, durable assignments, storage composition and the embedded Console. |
| Independent Runtime Worker | `Agentstration.Runtime.Worker.MicrosoftAgentFramework` | Claims a direct Agent Run or root Flow Run over AWP. Constructs transient agents and workflows and requests governed model and Tool calls through the server. |
| Operations Console host | `Agentstration.Console.Web` | Independently hostable Console UI and BFF. It consumes authoritative Management, Work, Flow, and Runtime APIs and owns no business store or worker. |
| Workplace host | `Agentstration.Workplace.Web` | Independently hostable end-user UI. It consumes Entry, Work, interaction, and realtime APIs and owns no business store or worker. |

The server owns [module persistence](../data/persistence.md). The control plane records Knowledge publications, bindings and Store allocations. Runtime data holds assignments, protected admission receipts, checkpoints and prepared context. A compatible Worker can resume a suspended assignment through AWP without access to the server databases or provider credentials.

SQLite uses separate local database files by default. Optional PostgreSQL infrastructure preserves module ownership. File-backed state includes local secrets, data-protection keys, Packs, Source snapshots and caches, and Work artifacts. Console supervision uses the public Work API. Workplace consumes only the server APIs.

Optional AEP extensions run outside the Agentstration system boundary. They enroll with the server and adapt provider-specific services. A Store profile can select a compatible StoreType such as a Hindsight bank. The extension maps the Store UID to its provider allocation.

`Agentstration.AppHost` orchestrates development deployments. See [standalone placement](../deployment/standalone.md), [ADR-0168](../../decisions/0168-runtime-execution-is-placed-on-independent-awp-workers.md) and [ADR-0311](../../decisions/0311-store-profiles-select-storage-and-store-type.md).
