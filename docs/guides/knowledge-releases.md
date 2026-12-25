# Publish a Knowledge release and manage its lifecycle

Use a release when a named Query needs to read a direct structured contribution from a retained Snapshot. A release fixes the contract of the Knowledge, its Queries and its logical Tools. A refresh produces new evidence under that contract. The two choices are independent.

## Prepare a release

1. Save a Knowledge definition with an `articles` unit that declares the `query` operation. The local Knowledge now has an identity. Existing definitions with an empty manifest keep their original publication format and exact bindings.
2. Choose the authorized Data Source and Projection. Publish the named Query `titles` in the same scope and namespace as the Knowledge. Its Snapshot policy must identify this Knowledge and Projection by name and UID, major `1`, unit `articles` and member `news`. For this example allow both Current and Exact, disable discovery and authorize returning only the `title` field.
3. In the Console, open the Knowledge definition, edit its configuration and enter the following **Snapshot Query manifest**. Use the actual Query revision and the same fields, members and selection policy as the Query publication.

```json
{
  "operations": [
    {
      "unit": "articles",
      "query": "titles",
      "queryVersion": "1.0.0",
      "fields": [
        { "name": "title", "return": true, "filter": false, "sort": false }
      ],
      "members": ["news"],
      "current": true,
      "exact": true,
      "tools": [
        { "name": "SearchArticles", "version": "1.0.0", "current": true, "exact": true }
      ]
    }
  ]
}
```

4. Save the draft, open **Versions** and publish `1.0.0`. Expand the version to inspect the release digest and the manifest. The server verifies each referenced immutable Query and calculates omitted component digests. A supplied digest must match. A failed component check leaves the release unpublished. Repeating an unchanged successful publication returns the existing version.
5. In **Data Projections**, open the saved Projection, edit its configuration and choose **Choose a Knowledge release**. Select the intended Knowledge and exact `1.0.0` release. Save the Projection before producing the first governed Snapshot. The list includes active releases for this exact Projection. An unavailable saved reference remains visible until changed explicitly. Updating the producer for future Snapshots leaves previous evidence unchanged.
6. Review the local binding and the Tool exposure independently. The operator must authorize the local target, permitted operations, members, field rights and modes. The logical Tool name in the manifest alone grants no execution right. For a fixed Tool, enable `fixed` and disable `current`, `exact` and `discovery` on that Tool. Its underlying Query must permit Exact. Supply the actual fixed selection during local review. A discovery Tool requires its own selection and discovery permission.

The Knowledge manifest contains logical references. The immutable local publication records the exact Query identities as supporting evidence. Keep local mappings, Snapshot IDs and provider credentials out of the portable manifest. A Bootstrap or Pack plan requesting publication checks the target installation for its own Knowledge and exact Query revisions. If they are absent, save the local draft and publish the Queries before requesting the release. Retained publications with different field or selection rights conflict even when their unit lists are identical. Reapplying an exact Bootstrap declaration after another release has been published preserves both releases. A local unpublished change to the definition still conflicts.

## Approve discovery independently

To offer discovery, allow Exact and set `discovery` to `true` on both the Query policy and the corresponding manifest operation. Add a logical Tool to that operation's `tools` list, for example `{"name":"ListSnapshots","version":"1.0.0","current":false,"exact":false,"discovery":true}`. Publish its matching local Tool relay separately.

In the local binding, select the Data Source and enable **List Snapshots by publication date**. Enter the published discovery Tool name. Enable `query` and enter a different content Tool only if the binding should also support reading. Save the binding and review each proposed operation. Include only the desired operations in the published offer. Each Agent still selects its own operations from that offer.

The `list_snapshots` operation returns authorized metadata. Discovery by publication date is independent of the business dates stored in records. The `query` operation reads only the authorized members in the adopted major. Removing discovery from a binding requires reviewing the changed binding and publishing the remaining operations again. An Agent may keep a separately reviewed content path. A newly discovered Snapshot does not change Current for an invocation already using an older Snapshot.

## Choose a version and content

In the Agent editor, select a reviewed operation. Check its release, allowed contributions and selection mode. If the Tool follows a major, enable **Pin this operation to Knowledge 1.0.0** to restrict this Agent to the original approved version. The version number comes from the approved offer. A Tool already pinned by its publisher offers no broader choice. Two Agents using the same binding can therefore use different adoption policies without changing their shared instance.

A new consumer can follow a chosen major or pin an exact approved release. Following `1.x` chooses the highest compatible semantic version at new admission. Publishing `1.2.0` after `1.10.0` leaves `1.10.0` higher. A consumer pinned to `1.0.0` keeps that contract. A new admission must revalidate the local binding. In-flight executions keep their original exact evidence and remain subject to current authorization.

For example, publish a Query revision with optional sorting on `title`, then update the manifest's Query revision and field declaration and publish Knowledge `1.1.0`. A following consumer can sort only if its earlier approval already included the sort right. Permission to return a title alone does not grant that right. A patch preserves the observable contract. A changed field type, removed Tool or changed selection contract requires a new major. Adopt that major explicitly.

Current resolves the authorized current Snapshot for the major. Exact selects retained evidence under the same major. A fixed Tool pins a permitted exact selection and callers cannot override it. The selected contribution must carry direct, single-source evidence. A missing or retired target stops the read. The product cannot silently use a sibling contribution or another major.

A Bootstrap binding selecting `list_snapshots` must declare a separate `publishedDiscoveryTool` with its exact scope, namespace and name. The matching Knowledge release and local relay must already exist. Declaring a `publishedQueryTool` alone cannot enable discovery.

For Bootstrap and Pack Agents, `pinKnowledgeRelease: true` on one selected operation requests this restriction. It applies only to a following Tool. A Pack checks the reviewed Tool's adoption policy, modes, member choices and field rights in addition to its schemas. A fixed choice requires a local fixed choice. The Pack never carries the local Snapshot or Artifact identifier.

## Change a major's state

Open **Versions**, expand a version in the intended major, check the displayed major number and confirm the change. The state applies to every release in that major. Publishing a second major leaves the first unchanged.

| State | Behavior |
| --- | --- |
| Active | Permit authorized feeding, refresh and reads. |
| Historical | Stop feeding. Retained evidence remains readable. Current requires the retained Snapshot still designated current. |
| Retired | Deny use and delivery, including pending reads. The administrative publication record remains available. |

An administrator can resume feeding a Historical major. Retirement is final. Retention and deletion remain separate decisions. The state change does not transfer ownership or producer reservations.

The API accepts `PUT /api/knowledge/{name}/majors/{major}?scopeRef=...` with the definition's current `If-Match` ETag and a JSON body such as `{"state":"Historical"}`. Use the returned definition ETag for the next change. Refresh the definition after a conflict and review its current state before retrying.

See [ADR-0323](../decisions/0323-knowledge-versions-govern-snapshot-queries-and-tools.md) and [ADR-0324](../decisions/0324-snapshot-discovery-and-current-reads.md).
