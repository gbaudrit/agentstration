# Nantes preview composition

Select `7f70bd4d-9c7b-4c95-a679-208a38566c07` in the PR's visible Preview configuration section and select the
OpenAPI, Foundry and PostgreSQL preview extension labels. The core remains SQLite;
local inference is unnecessary. Foundry is enrolled but Nantes needs no model.

The ordered references initialize topology, create the preview-owned PostgreSQL
connection, apply OpenAPI operational options (`data.nantesmetropole.fr`), and
apply Nantes using that existing connection. Database credentials and the unique
administrator initializer are generated privately on the target by the existing
preview tooling. No production credential belongs in these files.

This profile performs live public OpenAPI/RSS discovery during Bootstrap and
requires its enrolled extensions plus an available MAF Worker. Ordinary offline
functional tests use local fixtures; selecting this preview is an explicit live
integration opt-in. Applying the catalogue does not acquire the two Data Sources
or publish a Knowledge Snapshot; those remain explicit normal product actions.

Wait for full Bootstrap readiness. Inspect its resource progress for bounded
contribution/discovery failures. Restart or preserving update must keep the same
connection, Secret and consumer identities. Explicit reset removes preview data.
