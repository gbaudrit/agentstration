using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task DescriptionsFollowTheOwnerAcrossVersionsAndDraftRestorationWithoutChangingExecutableEvidence()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var service = fixture.Service;
        var drafts = new FlowDraftService(fixture.Repository, service, new AlwaysValidFlowValidator(), TimeProvider.System);
        var owner = ResourceScopeRef.Tenant(TestScope.TenantId);
        var workspace = TestScope.WorkspaceId;
        var id = new FlowId("daily", new ResourceNamespace("reports"));
        var configuration = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "datasource.acquisition/v1" };
        var created = await drafts.CreateExactAsync(workspace, owner, new(id.Value, "Daily", null, configuration, "Empty")
        {
            Namespace = id.Namespace,
            DescriptiveMetadata = new(new Dictionary<string, string> { ["team"] = "accounts" },
                new Dictionary<string, string> { ["note"] = "old" })
        }, default);
        Assert.AreEqual(id, created.Value.FlowId);
        var first = await drafts.PublishExactAsync(workspace, owner, id, "1.0.0", null, true, default);
        var changed = new Dictionary<string, string>(configuration) { [FlowMetadataKeys.DeferredTools] = "true" };
        var draft = await drafts.SaveExactAsync(workspace, owner, id,
            new("Daily", null, changed, created.Value.Definition, "author"), created.ETag, default);
        var second = await drafts.PublishExactAsync(workspace, owner, id, "2.0.0", null, true, default);
        var before = await drafts.GetOwnerExactAsync(owner, id, default);
        var patch = new FlowMetadataPatch(Annotations: new Dictionary<string, string> { ["note"] = "current" });
        var edited = await service.UpdateMetadataExactAsync(owner, id, patch, before.Value.MetadataETag, default);
        Assert.AreEqual(before.ETag, edited.ETag);
        Assert.AreEqual(before.UpdatedAt, edited.UpdatedAt);
        Assert.AreNotEqual(before.Value.MetadataETag, edited.Value.MetadataETag);
        Assert.AreEqual("accounts", edited.Value.ResourceMetadata.Tags["team"]);
        Assert.AreEqual("current", edited.Value.ResourceMetadata.Annotations["note"]);
        Assert.AreEqual("2.0.0", edited.Value.ActiveVersion);

        var reloaded = await drafts.GetExactAsync(workspace, owner, id, default);
        Assert.AreEqual(draft.ETag, reloaded!.ETag);
        Assert.AreEqual(draft.Value.Revision, reloaded.Value.Revision);
        var versions = await service.ListVersionsExactAsync(owner, id, default);
        Assert.HasCount(2, versions);
        foreach (var original in new[] { first, second })
        {
            var stored = versions.Single(version => version.Value.Version == original.Value.Version);
            Assert.AreEqual(original.ETag, stored.ETag);
            Assert.AreEqual(original.Value.DefinitionHash, stored.Value.DefinitionHash);
            Assert.AreEqual(original.Value.PublishedAt, stored.Value.PublishedAt);
            Assert.AreEqual(edited.Value.Uid, stored.Value.ResourceUid);
            Assert.AreEqual(configuration[FlowMetadataKeys.Contract], stored.Value.Metadata[FlowMetadataKeys.Contract]);
            Assert.IsFalse(stored.Value.Metadata.ContainsKey("team"));
            Assert.IsFalse(stored.Value.Metadata.ContainsKey("note"));
        }

        // Exercise both reconstruction branches, with and without a pre-existing workspace draft.
        foreach (var caller in new[] { workspace, WorkspaceId.New() })
        {
            var restored = await drafts.CreateFromVersionExactAsync(caller, owner, id, "1.0.0", "author", default);
            Assert.AreEqual(configuration[FlowMetadataKeys.Contract], restored.Value.Configuration[FlowMetadataKeys.Contract]);
            Assert.IsFalse(restored.Value.Configuration.ContainsKey(FlowMetadataKeys.DeferredTools));
            var current = await drafts.GetOwnerExactAsync(owner, id, default);
            Assert.AreEqual("current", current.Value.ResourceMetadata.Annotations["note"]);
            Assert.AreEqual(edited.Value.MetadataETag, current.Value.MetadataETag);
        }
    }

    [TestMethod]
    public async Task DescriptiveConflictsDoNotTouchDraftOrHomonymsAndAnOldTokenCannotTargetAReplacement()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var service = fixture.Service;
        var repository = fixture.Repository;
        var drafts = new FlowDraftService(repository, service, new AlwaysValidFlowValidator(), TimeProvider.System);
        var workspace = TestScope.WorkspaceId;
        var owner = ResourceScopeRef.Instance;
        var id = new FlowId("same-name");
        var otherNamespace = new FlowId(id.Value, new ResourceNamespace("another"));
        var otherOwner = ResourceScopeRef.Workspace(workspace.Value);
        var draft = await drafts.CreateExactAsync(workspace, owner, new(id.Value, "Original", null, null, "Empty"), default);
        var create = new CreateFlowCommand(id.Value, null, "1.0.0", true, new DirectFlowDefinition(new(FlowTargetKind.Agent, "agent")));
        await service.CreateExactAsync(owner, create, otherNamespace.Namespace, default);
        await service.CreateExactAsync(otherOwner, create, id.Namespace, default);
        var original = await drafts.GetOwnerExactAsync(owner, id, default);
        var patch = new FlowMetadataPatch(Tags: new Dictionary<string, string> { ["status"] = "new" });
        var changed = await service.UpdateMetadataExactAsync(owner, id, patch, original.Value.MetadataETag, default);
        var staleDraft = new UpdateFlowDraftCommand("Updated", null, null, draft.Value.Definition, "author")
        {
            ExpectedMetadataETag = original.Value.MetadataETag
        };
        var stale = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            drafts.SaveExactAsync(workspace, owner, id, staleDraft, draft.ETag, default));
        Assert.AreEqual("flow_metadata_conflict", stale.Code);
        Assert.AreEqual(draft.ETag, (await drafts.GetExactAsync(workspace, owner, id, default))!.ETag);
        await drafts.SaveExactAsync(workspace, owner, id, staleDraft with { ExpectedMetadataETag = null }, draft.ETag, default);

        var staleWrite = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            repository.UpdateMetadataAsync(original.Value, original.Value.MetadataETag, default));
        Assert.AreEqual("flow_metadata_conflict", staleWrite.Code);
        var saved = await repository.UpdateAsync(original.Value with { DisplayName = "Changed" }, original.ETag, default);
        Assert.AreEqual(changed.Value.MetadataETag, saved.Value.MetadataETag);
        Assert.AreEqual("new", saved.Value.ResourceMetadata.Tags["status"]);
        Assert.AreEqual("new", (await repository.GetByUidAsync(original.Value.Uid, default))!.Value.ResourceMetadata.Tags["status"]);
        var page = await repository.ListExactAsync(owner, 0, 10, default);
        Assert.HasCount(2, page.Items);
        Assert.IsEmpty(page.Items.Single(item => item.Value.Id == otherNamespace).Value.ResourceMetadata.Tags);
        Assert.IsEmpty((await drafts.GetOwnerExactAsync(otherOwner, id, default)).Value.ResourceMetadata.Tags);
        var namespaced = await repository.ListExactAsync(owner, id.Namespace, 0, 10, default);
        Assert.AreEqual("new", namespaced.Items.Single().Value.ResourceMetadata.Tags["status"]);

        await repository.DeleteExactAsync(owner, id, saved.ETag, default);
        Assert.IsNull(await drafts.GetExactAsync(workspace, owner, id, default));
        var recreated = await service.CreateExactAsync(owner, create, id.Namespace, default);
        Assert.AreNotEqual(original.Value.Uid, recreated.Value.Uid);
        Assert.IsEmpty(recreated.Value.ResourceMetadata.Tags);
        await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            repository.UpdateMetadataAsync(saved.Value, saved.Value.MetadataETag, default));
        Assert.IsEmpty((await drafts.GetOwnerExactAsync(owner, id, default)).Value.ResourceMetadata.Tags);
    }
}
