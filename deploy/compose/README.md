# Docker Compose topologies

Run these commands from the repository root. The deterministic `base.yml` topology publishes Agentstration on `http://localhost:5080`. Ollama, llama.cpp and LocalAI default to `http://localhost:5100`. Run one provider topology at a time unless you configure separate projects and ports.

## SQLite

Canonical deterministic extension topology without inference servers:

```powershell
docker compose -f deploy/compose/base.yml up -d --build --remove-orphans
```

Every topology also starts `runtime-worker-1` as a separate
`Agentstration.Runtime.Worker.MicrosoftAgentFramework` process. Compose provisions an isolated
shared-key volume and identity for that Worker; it never runs inside the authoritative server.

Ollama:

```powershell
docker compose -f deploy/compose/ollama.yml up -d --build --remove-orphans
docker compose -f deploy/compose/ollama.yml exec ollama ollama pull qwen3:1.7b
docker compose -f deploy/compose/ollama.yml exec ollama ollama run qwen3:1.7b
```

llama.cpp requires a GGUF model in the ignored `.models/llama-cpp` directory:

```powershell
New-Item -ItemType Directory -Force .models/llama-cpp
Copy-Item C:\path\to\model.gguf .models/llama-cpp/model.gguf
docker compose -f deploy/compose/llama-cpp.yml up -d --build --remove-orphans
```

LocalAI:

```powershell
docker compose -f deploy/compose/localai.yml up -d --build --remove-orphans
docker compose -f deploy/compose/localai.yml exec localai local-ai models install <model>
```

Microsoft Foundry is an opt-in overlay on the deterministic base. Copy the example only when the extension needs an operator-approved private-network host, then start both files:

```powershell
Copy-Item deploy/compose/.env.foundry.example deploy/compose/.env.foundry
docker compose --env-file deploy/compose/.env.foundry -f deploy/compose/base.yml -f deploy/compose/foundry.yml up -d --build --remove-orphans
```

The overlay adds only the Foundry extension, its own generated AEP shared key, the allowlisted internal host and the Bootstrap catalog. It does not deploy models or enable Foundry by default. Project endpoints, authentication mode and credentials belong to Model Provider Value Bindings, never Compose environment. Apply the `foundry` tenant Bootstrap profile from **Settings → Bootstrap**, or bind the extension manually in **Extensions → Model providers**; then choose a discovered deployment in a Model Profile. See [Foundry integration](../../docs/foundry-integration.md).

## Unattended Bootstrap example

The optional overlay creates the Development topology, enrolls a separately
started OpenAPI extension, waits for its contributed Tool and DataSourceProfile,
and creates a ToolSet, DataSource and a Workspace Flow/Entry:

```sh
docker compose -f deploy/compose/base.yml -f deploy/compose/bootstrap.yml up -d --build
curl --fail http://localhost:5080/health/ready
```

Use the public disposable Development account `admin / admin`. Extension keys
remain isolated in generated volumes and mounted read-only; installation state
has its own writable volume. Keep these volumes across restarts. The extension
process is owned by Compose. See the [Bootstrap reference](../../docs/reference/declarative-bootstrap.md#complete-local-bootstrap-with-an-external-extension)
for scoped applications, readiness, Aspire configuration and recovery.

## Ollama provider, model and Agent Bootstrap

Use `bootstrap-ollama.yml` with `ollama.yml` after pulling `qwen3:1.7b` into the
Ollama service. It creates the `dev/default` topology, an instance Model Provider,
a Tenant Model Profile and a Workspace Agent, including their explicit access
grants. See the [Ollama Bootstrap example](../../docs/reference/declarative-bootstrap.md#ollama-instance-tenant-and-workspace-example)
for complete startup commands and the disposable Development credentials.

## PostgreSQL

Create the ignored environment file once, then replace its disposable development password:

```powershell
Copy-Item deploy/compose/.env.postgresql.example deploy/compose/.env.postgresql
```

Canonical deterministic extension topology:

```powershell
docker compose --env-file deploy/compose/.env.postgresql -f deploy/compose/base.yml -f deploy/compose/postgresql.yml up -d --build --remove-orphans
```

Ollama:

```powershell
docker compose --env-file deploy/compose/.env.postgresql -f deploy/compose/ollama.yml -f deploy/compose/postgresql.yml up -d --build --remove-orphans
```

llama.cpp:

```powershell
docker compose --env-file deploy/compose/.env.postgresql -f deploy/compose/llama-cpp.yml -f deploy/compose/postgresql.yml up -d --build --remove-orphans
```

LocalAI:

```powershell
docker compose --env-file deploy/compose/.env.postgresql -f deploy/compose/localai.yml -f deploy/compose/postgresql.yml up -d --build --remove-orphans
```

Foundry can use the same PostgreSQL overlay: include `.env.foundry`, `base.yml`, `foundry.yml` and `postgresql.yml` in that order. The default remains SQLite.

## Operations

Use the same file selection that started the topology. For example, with Ollama and SQLite:

```powershell
docker compose -f deploy/compose/ollama.yml ps
docker compose -f deploy/compose/ollama.yml logs -f
docker compose -f deploy/compose/ollama.yml down
```

For a PostgreSQL variant, include both the environment file and `postgresql.yml` in operational commands as well.

Named volumes preserve Agentstration, PostgreSQL, Ollama, and LocalAI data across container recreation. Do not add `--volumes` to `down` unless that persisted data should be deleted explicitly.
