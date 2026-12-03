# Nantes local PostgreSQL connection

Optional Instance infrastructure for standalone Nantes usage. Apply this profile
before `nantes-alertes`, or select another existing PostgreSQL Connected Service
in the consumer binding. Existing installed `nantes-alertes-postgresql` resources
are preserved on replay.

Provision PostgreSQL and its role independently. The default connection uses
`localhost:5432`, database `agentstration_documents`, user `agentstration`.
Configure these optional values under `Agentstration:Bootstrap:Parameters`:
`NantesPostgreSqlHost`, `NantesPostgreSqlPort` (integer),
`NantesPostgreSqlDatabase`, `NantesPostgreSqlUser`.
Supply `Agentstration:Bootstrap:Secrets:NantesPostgreSqlPassword` through a private
configuration provider. Never commit it. The profile creates its local Vault,
Secret and Connected Service through the normal resource services.

The PostgreSQL extension must authorize its AEP caller. For an explicitly local
disposable database without TLS, its operator may set
`PostgreSqlDocuments:AllowLoopbackWithoutTls=true`; schema creation requires the
normal `ProvisionSchema` policy. This profile does not change extension policies.

Managed previews should use `preview-postgresql-documents` instead: it uses the
password generated on the target and requires no Nantes-specific secret alias.
