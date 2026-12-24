# ADR-0287: DataSpaces replace Storage-owned document collections

## Status

Accepted

[ADR-0348](0348-dataspaces-and-storage-collections-during-transition.md)
supersedes the timing of collection removal.
[ADR-0350](0350-structured-tools-declare-operations-and-selectors.md)
records the scope of direct Tool ingestion.

## Context

[#1457](https://github.com/gbaudrit/agentstration/issues/1457) introduces an independently governed DataSpace. The Storage-owned collection model in [ADR-0222](0222-logical-document-collections-remain-storage-configuration.md) ties collection changes to the Storage binding and couples document targets to that Storage configuration.

## Decision

A DataSpace owns a stable UID, scope, namespace, permissions and Use rights, an independent lifecycle, and a reference to a Storage. The DataSpace explicitly adopts a versioned model. The adopted model supplies the entity sets, and a structured Data Source targets the DataSpace. Several Tenant or Workspace DataSpaces can share a Storage Instance. Adding a DataSpace or adopting its model changes neither the shared Storage binding nor the identity and pins of its other consumers.

Remove Storage-owned document collections and their specific contracts in the coordinated structured cutover, including affected provider bindings and operational targets. Inventory the API, Tool and other consumers and record the DataSpace/ASC path for each adapted usage, or the functional reason and scope of its deferral. Preserve pertinent authorization, isolation and publication guarantees through the new paths. Nonstructured content keeps its appropriate content-storage mechanisms.

The initial write path publishes immutable publications. The DataSpace/ASC boundary must be extensible for Append, Replace, Upsert and single-record mutations. Those modes and direct, governed Tool ingestion by an agent are later capabilities. A future agent Tool must be able to target the DataSpace directly without requiring a Data Source. These use cases share the DataSpace model and its authorization boundary.

## Consequences

[ADR-0222](0222-logical-document-collections-remain-storage-configuration.md) is superseded. The coordinated cutover retains the existing versions of unreleased ASC contracts. It removes obsolete contracts directly. A disposable development environment may be explicitly reseeded. Startup never deletes historical data. The provider owns physical layout, and generic contracts stay independent of model and storage technologies.
