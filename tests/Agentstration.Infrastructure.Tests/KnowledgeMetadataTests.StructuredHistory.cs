using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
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
        var publication = content.DataSpace!;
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
            Artifacts = [artifact with { Content = content with { Key = newer.PublicationId, Version = newer.PublicationDigest, DataSpace = newer } }]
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
