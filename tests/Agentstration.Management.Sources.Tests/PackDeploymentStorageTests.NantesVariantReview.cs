using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private static async Task AssertNantesVariantReviewAsync(IServiceProvider native, RequestContext actor,
        BootstrapProfileSelection currentSelection, BootstrapDeclarativeExecution applicationA, BootstrapDeclarativeExecution applicationB,
        CancellationToken cancellationToken)
    {
        var management = native.GetRequiredService<BootstrapProfileManagementService>();
        var deployments = native.GetRequiredService<PackDeploymentService>();
        var contexts = native.GetRequiredService<IRequestContextScopeFactory>();
        var ownerA = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var workspaceB = applicationB.CreatedWorkspace!.WorkspaceId!.Value;
        var ownerB = ResourceScopeRef.Workspace(workspaceB);
        var archive = applicationA.ApprovedPlan.PackDeployments!.Single().Archive;
        var beforeA = await deployments.GetAsync(ownerA, archive.Identity, cancellationToken);
        var beforeB = await ReadSiblingAsync();
        Assert.IsNotNull(beforeA);
        Assert.IsNotNull(beforeB);

        var requested = currentSelection with { Variant = "foundry" };
        var preview = await management.PreviewAsync(requested, actor.PrincipalId, cancellationToken);
        var plan = preview.DeclarativePlan!;
        Assert.IsFalse(plan.CanApprove);
        Assert.IsTrue(plan.Issues.Any(issue => issue.Code == PackDeploymentService.VariantReconfigurationRequired));
        var review = plan.PackDeployments!.Single();
        Assert.AreEqual(archive, review.Archive);
        Assert.AreEqual(beforeA.Value.Uid, review.DeploymentUid);
        Assert.AreEqual(beforeA.ETag, review.ETag);
        var comparison = review.VariantComparison!;
        Assert.AreEqual(applicationA.ApplicationId, comparison.ActiveApplicationUid);
        Assert.AreEqual("ollama", comparison.ActiveVariant);
        Assert.AreEqual("foundry", comparison.RequestedVariant);
        Assert.HasCount(2, comparison.ModelChanges!);
        foreach (var binding in comparison.ModelChanges!)
        {
            var before = binding.ActiveModel;
            var after = binding.RequestedModel;
            Assert.IsNotNull(before);
            Assert.IsNotNull(after);
            Assert.AreEqual("qwen3:1.7b", before.Model);
            Assert.AreEqual(binding.Role == BootstrapModelRole.ToolChat ? "fixture-tool-chat" : "fixture-json-classifier", after.Model);
            Assert.AreEqual("bootstrap-ollama", before.ProviderRevision?.Address.Name);
            Assert.AreEqual("foundry", after.ProviderRevision?.Address.Name);
            Assert.IsNotNull(before.ProfileRevision);
            Assert.AreEqual(ownerA, before.ProfileRevision.Address.ScopeRef);
            Assert.IsNotNull(before.ModelRevision);
            Assert.IsNotNull(after.ModelRevision);
            Assert.IsNotNull(before.ExtensionRevision);
            Assert.IsNotNull(after.ExtensionRevision);
            Assert.IsTrue(before.SupportsRole);
            Assert.IsTrue(after.SupportsRole);
            Assert.AreEqual("notDeclared", after.Processing);
        }

        var affected = comparison.AffectedConsumers!.ToDictionary(consumer => consumer.Address.Name);
        foreach (var agent in new[] { "nantes-item-classifier", "nantes-veille-memoire", "nantes-corpus-classe" })
        {
            Assert.IsTrue(affected.ContainsKey(agent), $"Missing {agent}. Observed consumers: {string.Join(", ", affected.Keys)}.");
            Assert.AreEqual(ownerA, affected[agent].Address.ScopeRef);
            Assert.IsNotNull(affected[agent].Publication);
            Assert.AreEqual("AgentRevision", affected[agent].Publication?.Address.Kind);
            Assert.AreEqual("2", affected[agent].ProposedPublicationVersion);
        }
        foreach (var flow in new[] { "nantes-classification", "nantes-classification-projection" })
        {
            Assert.IsTrue(affected.ContainsKey(flow), $"Missing {flow}. Observed consumers: {string.Join(", ", affected.Keys)}.");
            Assert.AreEqual(ownerA, affected[flow].Address.ScopeRef);
            Assert.AreEqual("1.0.0", affected[flow].Publication?.Revision.Version);
            Assert.AreEqual("1.0.1", affected[flow].ProposedPublicationVersion);
        }
        Assert.AreEqual("Projection", affected["nantes-classified-records"].Address.Kind);
        Assert.IsTrue(affected["nantes-classified-records"].RequiresReferenceUpdate);

        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            management.StartAsync(new([], preview.Digest, requested.Target, RequestId: Guid.NewGuid())
            {
                Variant = requested.Variant,
                Composition = requested.Composition,
                DeclarativePlanOptions = requested.DeclarativePlanOptions
            }, actor.PrincipalId, cancellationToken));
        Assert.AreEqual("bootstrap_plan_blocked", failure.Message);
        var afterA = await deployments.GetAsync(ownerA, archive.Identity, cancellationToken);
        var afterB = await ReadSiblingAsync();
        Assert.AreEqual(beforeA.ETag, afterA?.ETag);
        Assert.AreEqual(beforeB.ETag, afterB?.ETag);
        Assert.AreEqual("foundry", afterB?.Value.Definition.Active?.Variant);

        async Task<StoredResource<PackDeploymentResource>?> ReadSiblingAsync()
        {
            using var sibling = contexts.Push(actor with { WorkspaceId = workspaceB });
            return await deployments.GetAsync(ownerB, archive.Identity, cancellationToken);
        }
    }
}
