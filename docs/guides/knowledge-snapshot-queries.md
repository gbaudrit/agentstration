# Query retained Snapshot contributions

An analyst can reproduce a report by recording the Snapshot ID, contribution and exact release in the Query response. A Knowledge release defines the available operations. Each Snapshot identifies the release that produced it. A refresh creates another Snapshot without changing that contract.

## Author a Query

1. Save a Knowledge definition, its unit and the Projection with a direct structured source. Record the two resource names and UIDs in their owning scope and namespace. Recreating a resource under the same name changes its identity.
2. In **Data Sources → Queries**, create a named Query on that source. Select the returned fields and any optional filter or sort capabilities. Open **Knowledge Snapshots** and enable **Read retained Snapshots**. Enter the Knowledge, unit, major version, Projection and permitted direct contribution names. Select Current, Exact or both. Listing is optional and requires Exact.
3. Save and publish the Query. Include its exact revision in a [Knowledge release](knowledge-releases.md). Associate the saved Projection with the exact producing version and refresh. Snapshots which predate producing evidence remain available through their existing access paths. This selector refuses them.
4. In the Query preview, select a published version. Leave the Snapshot identifier blank for Current only when offered. For Exact, select a retained reference from the authorized history or enter its ID. Specify a contribution when more than one eligible member remains. The optional Artifact ID must identify that same member.
5. Check the returned release and Snapshot evidence. An authorized empty member returns zero records. Missing, ambiguous, retired or unrelated evidence stops the read. A refusal never retries against another member or a successor.

A direct contribution must have one proven source and a sealed publication. Derived and mixed-source outputs cannot be queried through this selector. Use their existing Knowledge read operations where permitted.

## Publish and bind Tools

From preview, open **Publish a Snapshot Tool**. Supply a declared logical Tool, its version, the reviewed Knowledge version and the permitted selection. A fixed Tool requires one contribution and a Snapshot ID. Its caller cannot supply a replacement. Review filter and sort rights separately from the returned fields.

Bind the read Tool and the discovery Tool separately on the unit. Publish and select each reviewed operation independently. The Agent's exact-version option restricts the choice to the release reviewed for that Tool. A following selection may adopt a compatible minor or patch on a new admission. Newly selected Tools, new field rights and a different major require explicit approval. Published Flows retain the exact contract they reference.

Two Current reads in one Agent invocation share a single reference per Projection and Knowledge release. The first successful conditional write decides concurrent selections. The Runtime execution state holds the logical Snapshot name and UID. It contains no records. Reassignment rechecks the exact reference and live authorization. Exact and fixed reads leave that reference unchanged.

## Call the API

For a Query named `headlines`, send this body to `POST /api/datasourcequeries/headlines/execute?scopeRef=%2Finstance&version=1.0.0`. Replace the illustrative IDs with the authorized references.

```json
{
  "knowledgeVersion": "1.0.0",
  "snapshotId": "report-s1",
  "contribution": "news",
  "pageSize": 1
}
```

A published Tool accepts its permitted controls under `request`. The release, reviewed modes, scope and Tool identity come from the trusted relay and admission. Never send an acquisition selector alongside a Snapshot selection. To continue, send only `{"cursor":"<nextCursor>"}` to the same operation. The service rechecks the exact Query, authorization, Snapshot, publication and read model. An expired or altered cursor requires a new search or read.

For metadata discovery, send a publication-time range to `POST /api/datasourcequeries/headlines/snapshots?scopeRef=%2Finstance&version=1.0.0`.

```json
{
  "publishedFrom": "2026-11-17T00:00:00Z",
  "publishedBefore": "2026-11-18T00:00:00Z",
  "pageSize": 10
}
```

This finds a Snapshot published on 17 November even when its records describe 15 November and acquisition ran on 16 November. Use the Query's business-date field to filter the records. Listing reads retained metadata only. It keeps stable membership through pagination and checks authorization again before each page. A new search can discover a successor without changing Current.

See [ADR-0323](../decisions/0323-knowledge-versions-govern-snapshot-queries-and-tools.md) and [ADR-0324](../decisions/0324-snapshot-discovery-and-current-reads.md) for the version and selection contracts.
