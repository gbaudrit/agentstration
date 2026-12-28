# Impact of versioned Knowledge Queries on milestone 22

The [implementation validation](knowledge-memory-implementation-validation.md#additional-implementation-tasks) records the delivered contract and the regression evidence for #1970 and #1991. The findings below describe the candidate before implementation.

## Decision and baseline

[ADR-0323](../../decisions/0323-knowledge-versions-govern-snapshot-queries-and-tools.md)
adds work to [#1991](https://github.com/gbaudrit/agentstration/issues/1991), the third required Task in [#1733](https://github.com/gbaudrit/agentstration/issues/1733). **Keep the 22 completed
Tasks and seven completed implementation Stages closed.** The new requirement
is absent from the candidate. None of the original acceptance criteria
required a published Query to prove a retained Snapshot member or to follow
a Knowledge major. Two independent reads cannot prove this new behavior.

This assessment compares the [validated product at c7dd3f35](https://github.com/gbaudrit/agentstration/commit/c7dd3f352060b2241cc68e6c1dafb8a37fd8935f)
with [the synchronized candidate at c4494ef3](https://github.com/gbaudrit/agentstration/commit/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b)
on [PR #1614](https://github.com/gbaudrit/agentstration/pull/1614), including
[main at 52324dbb](https://github.com/gbaudrit/agentstration/commit/52324dbb684f5383dcef8aa44d10ec7af373b624).
The trees under `src`, `tests` and `deploy` match. The synchronization changed
governance and documentation. The native hierarchy and 33 checklists were
checked before extending [#1991](https://github.com/gbaudrit/agentstration/issues/1991). The [original evidence matrix](knowledge-memory-implementation-validation.md)
and issue histories remain the baseline. This is a source and requirements
comparison. All checks below describe **future verification** on the
implementation revision.

## Existing contracts and gaps

1. **Publication.** [KnowledgeVersion](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Knowledge.Contracts/KnowledgeDefinitionContracts.cs#L32-L44)
   records units and a digest. [Snapshot and Artifact records](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Knowledge.Contracts/ProjectionExecutionContracts.cs#L394-L436)
   identify the Projection, source generation, inputs and content. They do
   not establish one exact Knowledge release shared by the Query, Tools and
   Snapshot. Preserve producer ownership and bind evidence at production.
   A source generation or the current instance cannot fill this gap.
2. **Selection.** The [published Query request](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.DataSources.Contracts/DataSourceQueryContracts.cs#L59-L83)
   accepts an acquisition and a continuation. The separate
   [Knowledge reader](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Knowledge/KnowledgeAccessService.Documents.cs#L117-L170)
   can resolve a structured member. A unique structured Artifact alone
   does not establish direct single-source provenance. Apply the stricter
   rule in the new Query path, including fixed Tool calls. Keep ordinary
   Knowledge reads and existing acquisition selectors working.
3. **Version ordering.** [Data Source Query selection](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.DataSources/DataSourceQueryService.cs#L97-L104)
   uses publication time. The [named Query test](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.NamedQueries.cs#L94-L107)
   expects 1.0.0 published after 9.0.0 to win. A global semantic sort would
   break that test. Use the Knowledge manifest for `1.x` and exact resolution.
4. **Adoption and authority.** [Instance resolution](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Knowledge/KnowledgeInstanceService.cs#L54-L67)
   keys reuse on the owner, binding and context. Its
   [adoption checks](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Knowledge/KnowledgeInstanceService.cs#L134-L148) protect retained targets.
   The [reviewed offer](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Knowledge/KnowledgeToolOfferService.cs#L40-L55) includes
   the binding generation, exact version and selected operations. Preserve
   that evidence in [admission](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Infrastructure/Knowledge/RuntimeKnowledgeAdmission.cs#L122-L168).
   Reusing the same key across releases cannot redirect active material.
   Compare selector policy and permissions even when schema digests match.
5. **Distribution.** The [Pack installer](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Infrastructure/Packs/AgentPackInformationBindings.cs#L52-L77)
   and [Bootstrap planner](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/src/Agentstration.Infrastructure/Bootstrap/AgentBootstrapInformationBindings.cs#L119-L159)
   compare exact versions. Preserve those inputs. A portable follow policy
   must resolve locally with equivalent authority. A fixed local Snapshot
   cannot become an unrestricted choice during export or reapplication.

## Stage and Task impact

AC numbers refer to each original Task in checklist order. Each row gives the
reason to retain its current disposition and the regression boundary for
[#1991](https://github.com/gbaudrit/agentstration/issues/1991). Run each affected Task's regression clause as well.

| Implementation Stage | Native status and completed Tasks | Impact on original criteria |
| --- | --- | --- |
| [#1699](https://github.com/gbaudrit/agentstration/issues/1699) Store management | In progress, 6/7 | [#1571](https://github.com/gbaudrit/agentstration/issues/1571) and [#1572](https://github.com/gbaudrit/agentstration/issues/1572) keep the ASC and native contracts. [#1574](https://github.com/gbaudrit/agentstration/issues/1574) and [#1575](https://github.com/gbaudrit/agentstration/issues/1575) keep exact profiles, allocation keys and reuse. Recheck [#1573](https://github.com/gbaudrit/agentstration/issues/1573) AC1–2 for Store, model and publication identity and [#1576](https://github.com/gbaudrit/agentstration/issues/1576) AC2,5,7 for borrowing, scope and concurrent cleanup. [#1970](https://github.com/gbaudrit/agentstration/issues/1970) remains Todo for the separate collection retirement. Include the new reader in its AC2–5 inventory and exact-read controls. |
| [#1719](https://github.com/gbaudrit/agentstration/issues/1719) Data acquisition and Projections | Done, 3/3 | [#1577](https://github.com/gbaudrit/agentstration/issues/1577) AC1,3,5 must preserve input and output receipts through recovery. For [#1578](https://github.com/gbaudrit/agentstration/issues/1578) AC2–5 isolate private enrichment, reauthorize each page and retain independent evidence. For [#1579](https://github.com/gbaudrit/agentstration/issues/1579) AC1–4,6 preserve producer freshness and concurrent work. Historical or missing exact evidence cannot start a refresh. Direct results and standalone mappings remain valid. |
| [#1726](https://github.com/gbaudrit/agentstration/issues/1726) Shared Knowledge | Done, 3/3 | [#1580](https://github.com/gbaudrit/agentstration/issues/1580) AC2–3 must keep unit identities and old digests retrievable across releases. [#1581](https://github.com/gbaudrit/agentstration/issues/1581) AC3,6 must reject incompatible bindings and silent redirection. If resolution changes, rerun [#1582](https://github.com/gbaudrit/agentstration/issues/1582) AC2–6 with concurrent 1.x and 2.x consumers and restart. Check isolation, stable reuse and no duplicate provisioning. |
| [#1733](https://github.com/gbaudrit/agentstration/issues/1733) Governed Knowledge operations | In progress, 2/3 | [#1583](https://github.com/gbaudrit/agentstration/issues/1583) AC2–5 protect dispatch, target validation and diagnostics. [#1584](https://github.com/gbaudrit/agentstration/issues/1584) AC1–5, especially AC3, protect reviewed contracts. Record the approved follow policy and its limits. Test fixed-target override, wider grants, revocation and no generated catalog resources. [#1991](https://github.com/gbaudrit/agentstration/issues/1991) is Todo. The Stage still needs delivery and verification of the new contract. |
| [#1740](https://github.com/gbaudrit/agentstration/issues/1740) Agent information bindings | Done, 3/3 | [#1586](https://github.com/gbaudrit/agentstration/issues/1586) AC1–2,4–5 retain per-Agent subsets, names, collisions and exact admitted targets. [#1588](https://github.com/gbaudrit/agentstration/issues/1588) AC4,6–7 require restart, Worker change and revocation tests. Include AC5 if assignment material changes. [#1587](https://github.com/gbaudrit/agentstration/issues/1587) private identity and persistence remain independent unless the shared resolution key or lifecycle changes. |
| [#1710](https://github.com/gbaudrit/agentstration/issues/1710) Context Providers | Done, 2/2 | [#1585](https://github.com/gbaudrit/agentstration/issues/1585) AC1–2,4–5 cover a Data Source or Store operation. No direct Projection provider is required. If the operation is shared, verify mapping bounds, approvals and fixed inputs. For [#1589](https://github.com/gbaudrit/agentstration/issues/1589) AC1–6 keep one preparation per invocation, the admitted version on resume and the barrier before inference. No replacement acquisition for a historical read. |
| [#1747](https://github.com/gbaudrit/agentstration/issues/1747) Portable Knowledge Packs | Done, 1/1 | [#1748](https://github.com/gbaudrit/agentstration/issues/1748) AC1–5 cover two installations, review, archive contents and upgrade. Test exact and following policies, equal schemas with different selector rights and no exported local identifiers or content. Structured Projection output requiring a local Store and EntitySet remains outside this Task. |
| [#1754](https://github.com/gbaudrit/agentstration/issues/1754) Declarative Knowledge Bootstrap | Done, 1/1 | [#1755](https://github.com/gbaudrit/agentstration/issues/1755) AC1–5 require validation before effects, repeat apply and restart. Introduce 1.1 and 2.0 between applies. Keep exact publications and Storage choices stable. Only a new authorized admission may follow 1.x. |
| [#1759](https://github.com/gbaudrit/agentstration/issues/1759) Hindsight storage | Done, 1/1 | [#1760](https://github.com/gbaudrit/agentstration/issues/1760) AC1–4 govern bank lifecycle independently. Native `recall` is separate from structured Snapshot selection. If shared admission or offers change, rerun AC5–7 for two banks, approval, isolation and restart. |

## Invocation consistency and historical discovery

[ADR-0324](../../decisions/0324-snapshot-discovery-and-current-reads.md)
adds five checks to [#1991](https://github.com/gbaudrit/agentstration/issues/1991) on top of the original
fourteen. At [aee8e4ba](https://github.com/gbaudrit/agentstration/commit/aee8e4ba6abe4d42e031b86753716b14c5486916), the
[operational Snapshot endpoint](https://github.com/gbaudrit/agentstration/blob/aee8e4ba6abe4d42e031b86753716b14c5486916/src/Agentstration.Knowledge.Api/KnowledgeSnapshotEndpoints.cs#L18-L42)
checks Run access. Its [listing service](https://github.com/gbaudrit/agentstration/blob/aee8e4ba6abe4d42e031b86753716b14c5486916/src/Agentstration.Knowledge/KnowledgeSnapshotService.cs#L69-L91)
requests up to 1,000 Workspace Snapshots before filtering by Projection and
sorting by publication time. It cannot establish complete, authorized history
for an Agent. The [existing description path](https://github.com/gbaudrit/agentstration/blob/aee8e4ba6abe4d42e031b86753716b14c5486916/src/Agentstration.Knowledge/KnowledgeAccessService.Contributions.cs#L39-L50)
already limits operations to assigned Tools. Keep its metadata-only boundary.

| Original guarantee | Additional evidence required in #1991 |
| --- | --- |
| #1577 AC3 and #1578 AC2–5, retained evidence and isolation | Seed unrelated Snapshots before the eligible results, including a match beyond the first 1,000 Workspace entries. Check completeness, equal publication times, mixed direct and derived members and zero provider calls during discovery. |
| #1583 AC2–4 and #1584 AC1–4, authorized operations and reviewed offers | Use two Agents on one instance with different offers. Test discovery and historical read permissions separately. Exclude hidden members before counting and paging. Reject an unapproved operation and a forged selection. |
| #1586 AC1–2,4–5 and #1588 AC4,6–7, admitted targets and recovery | Race the first two Current calls. Count on S1, publish S2, suspend and resume on a different Worker. Titles still come from S1. A new search can discover S2 and an authorized Exact call can read it. Recheck Current, then revoke access and deny pending delivery. |
| #1589 AC2,4,6, prepared context | If the same execution material changes, verify that a new history search cannot rerun provider preparation or replace a retained contribution. |

Use focused policy and pagination tests first. Extend the existing
[Tool assignment](https://github.com/gbaudrit/agentstration/blob/aee8e4ba6abe4d42e031b86753716b14c5486916/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.KnowledgeToolsets.cs#L219-L249)
and [recovery](https://github.com/gbaudrit/agentstration/blob/aee8e4ba6abe4d42e031b86753716b14c5486916/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.ContextPreparationRecovery.cs#L27-L54)
fixtures only where they exercise the changed execution path. These
obligations extend #1733. The existing operational listing and earlier
single-Query cursor tests supply no proof of the new behavior.

## Verification on the implementation revision

- Start with deterministic manifest, lifecycle, policy and continuation tests.
  Exercise both directions within 1.x, a 2.x refusal despite equal schemas,
  missing lineage, mixed direct and derived members, an empty member, and
  retirement or revocation before delivery. Keep
  [DataSourceNamedQueryTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Infrastructure.Tests/DataSourceNamedQueryTests.cs), [ProjectionPublicationTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Infrastructure.Tests/ProjectionPublicationTests.cs)
  and [KnowledgeHistoryMaintenanceTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Infrastructure.Tests/KnowledgeHistoryMaintenanceTests.cs) as controls.
- Extend the smallest retained-read fixture using
  [structured Knowledge](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.StructuredKnowledge.cs) and
  [retained Relay](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.RetainedQueryRelay.cs) coverage.
  Run the same S1/news selection through a named Query and one approved Agent
  or published Flow. Require A then B across refresh, compatible adoption
  and restart. Reject alerts X, successor C, cursor exchange and target
  substitution. Verify the exact lineage and absence of unauthorized output.
- Use two Agents sharing an instance. Approve `1.x` for one and pin the
  other to `1.0.0`. After 1.1.0, only a new admission of the first can use
  the new sort. Verify that neither the shared target nor a suspended
  invocation was redirected.
- Recheck [KnowledgeDefinitionApiTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Knowledge.Integration.Tests/KnowledgeDefinitionApiTests.cs), [KnowledgeInstanceApiTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Knowledge.Integration.Tests/KnowledgeInstanceApiTests.cs),
  [KnowledgeBindingSafetyTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Infrastructure.Tests/KnowledgeBindingSafetyTests.cs) and [governed Query authoring](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.GovernedQueryAuthoring.cs).
  For changed consumers use [KnowledgeContextMappingTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Infrastructure.Tests/KnowledgeContextMappingTests.cs),
  [Worker context preparation](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Runtime.Integration.Tests/RuntimeWorkerAssignmentTests.ContextPreparation.cs),
  [PortableInformationPackApiTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Knowledge.Integration.Tests/PortableInformationPackApiTests.cs), [OfflineKnowledgeBootstrapTests](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Api.Execution.Tests/OfflineKnowledgeBootstrapTests.cs)
  and [Hindsight approval](https://github.com/gbaudrit/agentstration/blob/c4494ef3f7f35c7ed4e42e5e6f47af27d0535b5b/tests/Agentstration.Stores.Integration.Tests/StorageApiTests.HindsightApproval.cs). Avoid duplicating
  full integration scenarios for rules covered at the contract level.
- Record Fast, Integration, required CI and applicable desktop and mobile
  smokes at the delivered SHA. Check the Query editor, unit Tool offer and
  changed binding or lifecycle surfaces. Show the effective version, allowed
  and fixed choices, and safe refusals. [#1612](https://github.com/gbaudrit/agentstration/issues/1612) covers offers but omits these
  choices. Link independent coverage under [#1698](https://github.com/gbaudrit/agentstration/issues/1698) or justify equivalent
  coverage before a UX implementation PR.

## Delivery and independent reviews

[#1991](https://github.com/gbaudrit/agentstration/issues/1991) is ready to implement. Its native prerequisites [#1577](https://github.com/gbaudrit/agentstration/issues/1577) and [#1584](https://github.com/gbaudrit/agentstration/issues/1584) are
Done. [#1733](https://github.com/gbaudrit/agentstration/issues/1733) AC1–3 still need the Task, integrated revision and regression
evidence. Keep Security [#1734](https://github.com/gbaudrit/agentstration/issues/1734) and UX [#1737](https://github.com/gbaudrit/agentstration/issues/1737) in Backlog until [#1733](https://github.com/gbaudrit/agentstration/issues/1733) closes.
[#1699](https://github.com/gbaudrit/agentstration/issues/1699) independently gates [#1700](https://github.com/gbaudrit/agentstration/issues/1700) and [#1716](https://github.com/gbaudrit/agentstration/issues/1716). The eleven other eligible
qualification Stages remain Todo. No new qualification becomes executable
through this decision.

When the implementation lands, compare its actual diff with the tested
revision. Under the [governance rules](../../contributing/github-governance.md),
reopen a Task and affected ancestors if an original guarantee fails. For
example, silently changing an approved exact Tool would invalidate [#1584](https://github.com/gbaudrit/agentstration/issues/1584) AC3.
Reassess affected reviews on the new SHA and preserve independent work.

[#1708](https://github.com/gbaudrit/agentstration/issues/1708) retains cross-Feature preparation. Reconcile fixtures and reapplication
in [#1593](https://github.com/gbaudrit/agentstration/issues/1593), history, suspension and revocation in [#1594](https://github.com/gbaudrit/agentstration/issues/1594), and implemented
contracts, diagrams and documentation checks in [#1595](https://github.com/gbaudrit/agentstration/issues/1595). Record the candidate
and results for [#1708](https://github.com/gbaudrit/agentstration/issues/1708) AC2–5. This assessment grants no review acceptance,
Feature validation or [#1709](https://github.com/gbaudrit/agentstration/issues/1709) integration decision.
