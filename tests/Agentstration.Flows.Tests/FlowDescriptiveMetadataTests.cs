using System.Text.Json;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowDescriptiveMetadataTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private static readonly FlowId Id = new("daily", new ResourceNamespace("reports"));

    private static StoredFlow Existing() => new(new FlowResource(Owner, Id, Id.Value, null, "1.0.0", true, null,
        new DirectFlowDefinition(new(FlowTargetKind.Agent, "reporter")),
        new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "datasource.acquisition/v1" },
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
    {
        MetadataETag = "current",
        ResourceMetadata = new()
        {
            Namespace = Id.Namespace,
            Name = Id.Value,
            Tags = new Dictionary<string, string> { ["unit"] = "accounts" },
            Annotations = new Dictionary<string, string> { ["owner-note"] = "draft", [ResourceProvenanceAnnotations.Origin] = "seed" }
        }
    }, "config", DateTimeOffset.UnixEpoch);

    [TestMethod]
    public void FunctionalDocumentDoesNotContainCurrentDescriptionMapsOrMetadataRevision()
    {
        var stored = Existing();
        var serialized = JsonSerializer.Serialize(stored.Value);
        Assert.DoesNotContain("accounts", serialized);
        Assert.DoesNotContain("owner-note", serialized);
        Assert.DoesNotContain("MetadataETag", serialized);
        var restored = JsonSerializer.Deserialize<FlowResource>(serialized)!;
        Assert.AreEqual(Id.Namespace, restored.ResourceMetadata.Namespace);
        Assert.AreEqual(Id.Value, restored.ResourceMetadata.Name);
        Assert.AreEqual("datasource.acquisition/v1", restored.Metadata[FlowMetadataKeys.Contract]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OnlyTheMatchingManagerMayReplaceDescriptions(bool fromPack)
    {
        var manager = fromPack ? ResourceGovernance.Pack("install-a", "stats", "1.0") :
            ResourceGovernance.Extension("install-a", "stats", "1.0");
        var governance = new ResourceGovernanceContext();
        var existing = Existing();
        var managed = existing with { Value = existing.Value with { Governance = manager } };
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(r => r.GetExactAsync(Owner, Id, default)).ReturnsAsync(managed);
        repository.Setup(r => r.UpdateMetadataAsync(It.IsAny<FlowResource>(), "current", default))
            .ReturnsAsync((FlowResource owner, string _, CancellationToken _) => managed with { Value = owner with { MetadataETag = "saved" } });
        var service = new FlowService(repository.Object, TimeProvider.System, [], null!, governanceContext: governance);
        var patch = new FlowMetadataPatch(Annotations: new Dictionary<string, string> { ["review"] = "approved" });
        Task<StoredFlow> Save() => service.UpdateMetadataExactAsync(Owner, Id, patch, "current", default);
        await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(Save);
        using (governance.Push(ResourceGovernance.Pack("another", "stats", "1.0")))
            await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(Save);
        using (governance.Push(manager))
        {
            var result = await Save();
            Assert.AreEqual("saved", result.Value.MetadataETag);
            Assert.AreEqual("config", result.ETag);
            Assert.AreEqual("accounts", result.Value.ResourceMetadata.Tags["unit"]);
            Assert.AreEqual("seed", result.Value.ResourceMetadata.Annotations[ResourceProvenanceAnnotations.Origin]);
            Assert.AreEqual("approved", result.Value.ResourceMetadata.Annotations["review"]);
            Assert.IsFalse(result.Value.ResourceMetadata.Annotations.ContainsKey("owner-note"));
        }
        repository.Verify(r => r.UpdateMetadataAsync(It.IsAny<FlowResource>(), "current", default), Times.Once);
    }

    [TestMethod]
    public async Task AReconciliationCannotWriteOperatorOwnedDescriptions()
    {
        var existing = Existing();
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(r => r.GetExactAsync(Owner, Id, default)).ReturnsAsync(existing);
        var governance = new ResourceGovernanceContext();
        using var reconciliation = governance.Push(ResourceGovernance.Pack("install-a", "stats", "1.0"));
        var service = new FlowService(repository.Object, TimeProvider.System, [], null!, governanceContext: governance);
        var error = await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(() =>
            service.UpdateMetadataExactAsync(Owner, Id, new(Tags: new Dictionary<string, string>()), "current", default));
        Assert.AreEqual("resource_governance_adoption_forbidden", error.Code);
    }

    [TestMethod]
    public async Task AnImportReplacingOnlyTheDescriptionsPreservesTheConfigurationRevision()
    {
        var existing = Existing();
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(r => r.GetExactAsync(Owner, Id, default)).ReturnsAsync(existing);
        repository.Setup(r => r.GetVersionExactAsync(Owner, Id, "1.0.0", default)).ReturnsAsync((StoredFlowVersion?)null);
        repository.Setup(r => r.UpdateMetadataAsync(It.IsAny<FlowResource>(), "current", default))
            .ReturnsAsync((FlowResource owner, string _, CancellationToken _) => existing with { Value = owner with { MetadataETag = "saved" } });
        var service = new FlowService(repository.Object, TimeProvider.System, [], null!);
        var update = new UpdateFlowCommand(null, "1.0.0", true, existing.Value.Definition)
        {
            DescriptiveMetadata = new(Tags: new Dictionary<string, string>()),
            ExpectedMetadataETag = "current"
        };
        var result = await service.UpdateExactAsync(Owner, Id, update, existing.ETag, default);
        Assert.IsEmpty(result.Value.ResourceMetadata.Tags);
        Assert.AreEqual("draft", result.Value.ResourceMetadata.Annotations["owner-note"]);
        Assert.AreEqual(existing.ETag, result.ETag);
        Assert.AreEqual("saved", result.Value.MetadataETag);
        repository.Verify(r => r.UpdateAsync(It.IsAny<FlowResource>(), It.IsAny<string>(), default), Times.Never);
    }

    [TestMethod]
    public async Task InvalidOrStaleMixedWritesLeaveBothDomainsUntouched()
    {
        var existing = Existing();
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(r => r.GetExactAsync(Owner, Id, default)).ReturnsAsync(existing);
        var service = new FlowService(repository.Object, TimeProvider.System, [], null!);
        var update = new UpdateFlowCommand("changed", "2.0.0", true, existing.Value.Definition)
        {
            DescriptiveMetadata = new(Tags: new Dictionary<string, string>()),
            ExpectedMetadataETag = "current"
        };
        await Assert.ThrowsExactlyAsync<FlowConcurrencyException>(() =>
            service.UpdateExactAsync(Owner, Id, update, "stale", default));
        var metadataConflict = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            service.UpdateExactAsync(Owner, Id, update with { ExpectedMetadataETag = "stale" }, "config", default));
        Assert.AreEqual("flow_metadata_conflict", metadataConflict.Code);
        var preflight = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            service.UpdateExactAsync(Owner, Id, update with { DescriptiveMetadata = null, ExpectedMetadataETag = "stale" }, "config", default));
        Assert.AreEqual("flow_metadata_conflict", preflight.Code);
        var invalid = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            service.UpdateExactAsync(Owner, Id, update with
            {
                DescriptiveMetadata = new(Tags: new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "invalid" })
            }, "config", default));
        Assert.AreEqual("invalid_flow_metadata", invalid.Code);
        repository.Verify(r => r.UpdateAsync(It.IsAny<FlowResource>(), It.IsAny<string>(), default), Times.Never);
        repository.Verify(r => r.UpdateMetadataAsync(It.IsAny<FlowResource>(), It.IsAny<string>(), default), Times.Never);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MixedUpdateRequiresConfigurationSuccessBeforeMetadata(bool failConfiguration)
    {
        var existing = Existing();
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(r => r.GetExactAsync(Owner, Id, default)).ReturnsAsync(existing);
        repository.Setup(r => r.GetVersionExactAsync(Owner, Id, "2.0.0", default)).ReturnsAsync((StoredFlowVersion?)null);
        var order = new List<string>();
        repository.Setup(r => r.UpdateAsync(It.IsAny<FlowResource>(), "config", default))
            .Returns((FlowResource owner, string _, CancellationToken _) =>
            {
                order.Add("configuration");
                if (failConfiguration) throw new FlowConcurrencyException("Concurrent update.");
                return Task.FromResult(existing with { Value = owner, ETag = "config-2" });
            });
        repository.Setup(r => r.UpdateMetadataAsync(It.IsAny<FlowResource>(), "current", default))
            .Returns((FlowResource owner, string _, CancellationToken _) =>
            {
                order.Add("metadata");
                Assert.AreEqual("2.0.0", owner.Version);
                Assert.IsEmpty(owner.ResourceMetadata.Tags);
                Assert.AreEqual("datasource.acquisition/v1", owner.Metadata[FlowMetadataKeys.Contract]);
                return Task.FromResult(existing with { Value = owner, ETag = "config-2" });
            });
        var service = new FlowService(repository.Object, TimeProvider.System, [], null!);
        var update = new UpdateFlowCommand("changed", "2.0.0", true, existing.Value.Definition)
        {
            DescriptiveMetadata = new(Tags: new Dictionary<string, string>()),
            ExpectedMetadataETag = "current"
        };
        if (failConfiguration)
            await Assert.ThrowsExactlyAsync<FlowConcurrencyException>(() => service.UpdateExactAsync(Owner, Id, update, "config", default));
        else
            await service.UpdateExactAsync(Owner, Id, update, "config", default);
        CollectionAssert.AreEqual(failConfiguration ? new[] { "configuration" } : new[] { "configuration", "metadata" }, order);
    }
}
