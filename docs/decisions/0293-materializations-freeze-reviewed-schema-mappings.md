# ADR-0293 — Materializations freeze reviewed schema mappings

## Status

Proposed

## Context

[#1471](https://github.com/gbaudrit/agentstration/issues/1471) makes structured storage configurable from the Data Source and through Bootstrap. The existing ingestion plans already pin DataSpace adoptions, entity sets and logical input evidence. The Console formerly orchestrated publication and model adoption itself.

## Decision

`DataMaterialization` is a scoped, versioned authoring resource. It carries a logical input schema, a target model and entity set, a structural selection and its explicit effective mapping. Its versions are immutable. They retain the converter version, mapping profile, options and schema evidence. The resource uses the standard scope and `Use` policy. A Data Source binds the exact publication to an exact DataSpace adoption and technical adaptation. One definition selects one materialization root. The provider continues to receive resolved definitions through ASC.

At design time, a schema-based recommendation suggests one queryable record for each member of an unambiguous supported collection. The designer can select an enclosing object. Each selected nested collection remains a typed property of its record. The designer reviews the mapping before publishing it. Raw sample acquisition stays an explicit, bounded authoring command under [ADR-0295](0295-source-authoring-keeps-contracts-and-raw-samples-separate.md). Previewing a captured sample calls the in-memory CSDL materializer. It never writes a publication or re-executes the source.

The confirmation service can create a DataSpace and adopt the exact effective model, or bind to an existing adoption whose definition and entity set match. A generated model can be adopted inline. Sharing the model as a Schema is an explicit choice. A confirmation retry uses the same named version, definition fingerprint and destination; it resumes any steps already committed with the same evidence. The producer saves its returned binding through its own lifecycle. Published definitions remain independently discoverable and reusable.

Bootstrap uses symbolic names and versions at planning time and resolves the actual identities during application. It skips an already published version with the same declaration digest and reports a conflict for a changed declaration. An effective portable definition can also be installed from a Pack. It carries the reviewed model and mapping with its converter provenance. Installation validates its consistency. Runtime admission rechecks current authorizations and exact destination compatibility before passing the persisted definitions to ASC. Existing inline Data Source and Tool plans remain executable. Changes to a draft or to the converter do not republish a version or alter a retained publication.

## Consequences

Storage, DataSpace and DataMaterialization retain separate lifecycles. The mapping has no physical Storage address or credentials. An acquisition and its publication continue to use existing ASC receipts and historical references. There is no automatic conversion of existing producer configuration. The complete original payload need not be retained to inspect an authoring sample or publish records. Pack-installed definitions retain their published versions when downstream bindings may still depend on them.
