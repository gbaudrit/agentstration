using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task HistoryStatusUsesTheLastAuthorizedProjectionAcrossWorkspacePages()
    {
        var fixture = new Fixture(structured: true);
        using var scope = fixture.Push();
        var (_, other) = CreateAutonomousProjection(fixture, new HistoryClock());
        for (var index = 0; index < 1000; index++)
            fixture.Store.Add(other with { Uid = Guid.NewGuid(), Metadata = new() { Name = $"unrelated-{index}" } });

        var source = fixture.Source;
        var latest = other with
        {
            Metadata = new() { Name = "after-first-page" },
            KnowledgeSourceUid = source.Uid,
            KnowledgeSourceName = source.Name,
            KnowledgeSourceNamespace = source.Namespace,
            KnowledgeSourceGeneration = source.Generation,
            Projection = null,
            DestinationEvidence = null,
            SnapshotName = null,
            State = KnowledgeProjectionState.Failed,
            ErrorCode = "input_unavailable"
        };
        fixture.Store.Add(latest);
        fixture.Store.Add(latest with
        {
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "foreign" },
            CreatedAt = latest.CreatedAt.AddSeconds(1),
            CreatedBy = Guid.NewGuid(),
            Projection = other.Projection,
            ErrorCode = "foreign_error"
        });
        var status = await fixture.Access.GetStatusAsync(fixture.Id, new(fixture.Snapshot.Name), default);
        Assert.AreEqual(latest.Name, status.ProjectionId);
        Assert.AreEqual(latest.ErrorCode, status.ErrorCode);
        Assert.AreEqual(fixture.Snapshot.Name, status.ActiveSnapshotId);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task HistoryResolvesTheLatestAndExactSnapshotBeyondTheFirstPersistencePage()
    {
        var fixture = new Fixture(structured: true);
        using var scope = fixture.Push();
        var original = fixture.Snapshot;
        for (var index = 1; index < 1000; index++)
            fixture.Store.Add(original with { Uid = Guid.NewGuid(), Metadata = new() { Name = $"historical-{index}" } });
        var latest = original with
        {
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "after-first-page" },
            PublishedAt = original.PublishedAt.AddSeconds(1)
        };
        fixture.Store.Add(latest);
        var page = await fixture.Store.ListExactAsync<KnowledgeSnapshotResource>(latest.ScopeRef!.Value, latest.Kind, 1000, 1, default);
        Assert.AreEqual(latest.Uid, page.Single().Value.Uid);
        var history = await fixture.Snapshots.ListAsync(fixture.Id, default);
        Assert.HasCount(1001, history);
        Assert.AreEqual(latest.Uid, history[0].Snapshot.Uid);
        var comparison = await fixture.Access.GetStatusAsync(fixture.Id, new(latest.Name), default);
        Assert.AreEqual(original.Name, comparison.ActiveSnapshotId);
        Assert.AreEqual(latest.Name, comparison.ComparedSnapshotId);
        Assert.AreEqual(latest.Name, comparison.LatestPublishedSnapshotId);
        var first = await fixture.Access.QueryDocumentsAsync(fixture.Id, new()
        {
            SnapshotId = latest.Name,
            Query = JsonSerializer.SerializeToElement(new { })
        }, default);
        Assert.AreEqual(latest.Name, first.SnapshotId);
        Assert.IsNotNull(first.NextCursor);
        var next = await fixture.Access.QueryDocumentsAsync(fixture.Id, new() { Cursor = first.NextCursor }, default);
        Assert.AreEqual(latest.Name, next.SnapshotId);
        Assert.IsNull(next.NextCursor);
        Assert.HasCount(2, fixture.Documents.Queries);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task StructuredContinuationChecksLiveAccessAndKeepsTheOriginalAdoption()
    {
        var fixture = new Fixture(structured: true);
        using var scope = fixture.Push();
        var clock = new HistoryClock();
        var access = fixture.CreateAccess(clock: clock);
        var original = fixture.Snapshot;
        var artifact = original.Artifacts.Single();
        var content = artifact.Content!;
        var publication = content.Store!;
        var page = await access.QueryDocumentsAsync(fixture.Id, new()
        {
            SnapshotId = original.Name,
            PublicationId = publication.PublicationId,
            Profile = fixture.Documents.Profile,
            Query = JsonSerializer.SerializeToElement(new { })
        }, default);
        Assert.IsNotNull(page.NextCursor);
        Assert.IsNotNull(page.CursorExpiresAt);

        var newer = publication with { PublicationId = "publication-b", PublicationDigest = "digest-b", ModelRevisionUid = Guid.NewGuid() };
        var successor = original with
        {
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "snapshot-b" },
            PublishedAt = original.PublishedAt.AddSeconds(1),
            Artifacts = [artifact with { Content = content with { Key = newer.PublicationId, Version = newer.PublicationDigest, Store = newer } }]
        };
        fixture.Store.Add(successor);
        fixture.Store.Add(fixture.Observed with { ActiveSnapshotName = successor.Name, ActiveSnapshotUid = successor.Uid });
        fixture.Authorization.Denied.Add(AuthorizationPermissions.RunsExecute);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => access.QueryDocumentsAsync(fixture.Id, new() { Cursor = page.NextCursor }, default));
        fixture.Authorization.Denied.Clear();
        var overrideError = await Assert.ThrowsAsync<KnowledgeAccessException>(() => access.QueryDocumentsAsync(fixture.Id,
            new() { Cursor = page.NextCursor, PublicationId = newer.PublicationId }, default));
        Assert.AreEqual("knowledge_access_cursor_parameters", overrideError.Code);
        Assert.HasCount(1, fixture.Documents.Queries);

        var next = await access.QueryDocumentsAsync(fixture.Id, new() { Cursor = page.NextCursor }, default);
        Assert.AreEqual(original.Name, next.SnapshotId);
        Assert.HasCount(2, fixture.Documents.Queries);
        Assert.IsTrue(fixture.Documents.Queries.All(actual => actual == publication));
        clock.Now = page.CursorExpiresAt.Value;
        var expired = await Assert.ThrowsAsync<KnowledgeAccessException>(() => access.QueryDocumentsAsync(fixture.Id,
            new() { Cursor = page.NextCursor }, default));
        Assert.AreEqual("knowledge_access_cursor_expired", expired.Code);
        Assert.HasCount(2, fixture.Documents.Queries);
    }
}
