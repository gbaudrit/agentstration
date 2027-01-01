using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private async Task<BootstrapDeclarativeExecution> AssertNantesVariantSuccessorsAsync(IServiceProvider native, RequestContext actor, BootstrapProfileSelection current,
        BootstrapDeclarativeExecution applicationA, BootstrapDeclarativeExecution applicationB, TestClock clock, CancellationToken token)
    {
        var management = native.GetRequiredService<BootstrapProfileManagementService>();
        var deployments = native.GetRequiredService<PackDeploymentService>();
        var resources = native.GetRequiredService<IResourceStore>();
        var agents = native.GetRequiredService<AgentManagementService>();
        var contexts = native.GetRequiredService<IRequestContextScopeFactory>();
        var flows = native.GetRequiredService<IFlowRepository>();
        var runs = native.GetRequiredService<FlowRunService>();
        var workspaceA = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var workspaceB = applicationB.CreatedWorkspace!.WorkspaceId!.Value;
        var archive = applicationA.ApprovedPlan.PackDeployments!.Single().Archive;
        var beforeA = await deployments.GetAsync(workspaceA, archive.Identity, token);
        var beforeB = await SiblingAsync();
        Assert.IsNotNull(beforeA);
        Assert.IsNotNull(beforeB);
        var opts = current.DeclarativePlanOptions! with
        {
            MaximumEffects = 16,
            PackVariantSwitch = new(beforeA.Value.Uid, applicationA.ApplicationId, archive)
        };
        var selection = current with { Variant = "foundry", DeclarativePlanOptions = opts };
        var stale = selection with { DeclarativePlanOptions = opts with { PackVariantSwitch = opts.PackVariantSwitch! with { ActiveApplicationUid = Guid.NewGuid() } } };
        Assert.IsFalse((await management.PreviewAsync(stale, actor.PrincipalId, token)).CanApply);
        var preview = await management.PreviewAsync(selection, actor.PrincipalId, token);
        Assert.IsTrue(preview.CanApply, string.Join(", ", preview.DeclarativePlan!.Issues.Select(issue => issue.Code)));
        var expected = preview.DeclarativePlan!.PackDeployments!.Single().VariantComparison!;
        var classifier = expected.AffectedConsumers!.Single(item => item.Address.Name == "nantes-item-classifier");
        var oldAgent = await resources.GetExactAsync<AgentResource>(classifier.Address, token);
        var oldAgentRevision = await resources.GetExactAsync<AgentRevision>(classifier.Publication!.Address, token);
        Assert.IsNotNull(oldAgent);
        Assert.IsNotNull(oldAgentRevision);
        var classification = new FlowId("nantes-classification", archive.Identity.Namespace);
        var oldFlow = await flows.GetVersionExactAsync(workspaceA, classification, "1.0.0", token);
        Assert.IsNotNull(oldFlow);
        var now = clock.GetUtcNow();
        var runScope = FlowRunScope.Workspace(actor.TenantId, new(actor.WorkspaceId), actor.PrincipalId);
        var priorRun = await flows.CreateRunAsync(new()
        {
            Id = "nantes-before-pack-variant",
            WorkspaceId = runScope.WorkspaceId,
            Scope = runScope,
            FlowId = classification,
            FlowVersion = oldFlow.Value.Version,
            DefinitionScopeRef = workspaceA,
            DefinitionSnapshot = oldFlow.Value,
            DefinitionHash = oldFlow.Value.DefinitionHash,
            Trigger = FlowRunTrigger.Manual,
            Status = FlowRunStatus.Succeeded,
            Input = JsonSerializer.SerializeToElement(new { }),
            Output = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = now,
            StartedAt = now,
            CompletedAt = now
        }, token);

        var approval = NantesApproval(selection, preview);
        var application = await management.StartAsync(approval, actor.PrincipalId, token);
        var concurrent = await agents.PutAgentAsync(oldAgent.Value with
        {
            Metadata = oldAgent.Value.Metadata with { Name = "nantes-variant-concurrent-consumer" },
            Uid = Guid.Empty,
            Governance = ResourceGovernance.User
        }, null, true, token);
        var concurrentRevision = await agents.EnsureExecutionRevisionAsync(concurrent.Value.Namespace, concurrent.Value.Name,
            workspaceA, concurrent.Value.Generation, token);
        Assert.AreEqual(oldAgentRevision.Value.Definition.ModelProfilePin, concurrentRevision.Value.Definition.ModelProfilePin);

        for (var index = 0; index <= preview.DeclarativePlan.Actions.Count && application.Definition.Status == BootstrapApplicationStatus.Running; index++)
        {
            Assert.IsTrue(await management.ProcessNextAsync(token));
            application = await management.GetApplicationAsync(application.Name, actor.PrincipalId, token)
                ?? throw new AssertFailedException("The approved variant application disappeared.");
        }
        var result = application.Definition.DeclarativeExecution!;
        var diagnostics = string.Join("; ", result.Steps.Select(step => $"{step.Id}={step.State}({step.Code})"));
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Definition.Status, diagnostics);
        Assert.AreEqual(application.ETag, (await management.StartAsync(approval, actor.PrincipalId, token)).ETag);
        var afterA = await deployments.GetAsync(workspaceA, archive.Identity, token);
        var afterB = await SiblingAsync();
        Assert.IsNotNull(afterA);
        Assert.AreEqual(beforeB.ETag, afterB?.ETag);
        var activation = afterA.Value.Definition.Active!;
        Assert.AreEqual("foundry", activation.Variant);
        Assert.AreEqual(result.ApplicationId, activation.ApplicationId);
        Assert.AreEqual(applicationA.ApplicationId, activation.DerivedEffectsApplicationId);
        Assert.AreEqual(beforeA.Value.Definition.Active?.Release, activation.Release);
        Assert.HasCount(2, activation.VariantModels!);
        Assert.HasCount(2, activation.HistoricalVariantModels!);
        foreach (var historical in activation.HistoricalVariantModels!)
        {
            var old = await resources.GetExactAsync<ModelProfileResource>(historical.Declared, token);
            Assert.AreEqual(historical.Selected.ETag, old?.ETag);
            Assert.AreEqual("bootstrap-ollama", old?.Value.Definition.Provider.Name);
        }
        foreach (var model in activation.VariantModels!)
        {
            var selected = model.Selected;
            var exact = await resources.GetExactAsync<ModelProfileResource>(new(selected.ScopeRef, selected.Namespace, selected.Kind, selected.Name), token);
            Assert.AreEqual(selected.ETag, exact?.ETag);
            Assert.AreEqual("foundry", exact?.Value.Definition.Provider.Name);
        }
        var latestAgent = await resources.GetExactAsync<AgentResource>(classifier.Address, token);
        Assert.IsNotNull(latestAgent);
        Assert.AreEqual(oldAgent.Value.Uid, latestAgent.Value.Uid);
        Assert.AreEqual(oldAgent.Value.Generation + 1, latestAgent.Value.Generation);
        var latestRevision = await agents.EnsureExecutionRevisionAsync(latestAgent.Value.Namespace, latestAgent.Value.Name, workspaceA,
            latestAgent.Value.Generation, token);
        Assert.AreNotEqual(concurrentRevision.Value.Definition.ModelProfilePin, latestRevision.Value.Definition.ModelProfilePin);
        Assert.AreEqual(oldAgentRevision.ETag, (await resources.GetExactAsync<AgentRevision>(classifier.Publication.Address, token))?.ETag);
        Assert.AreEqual(oldFlow.ETag, (await flows.GetVersionExactAsync(workspaceA, classification, "1.0.0", token))?.ETag);
        var latestFlow = await flows.GetVersionExactAsync(workspaceA, classification, "1.0.1", token);
        Assert.IsNotNull(latestFlow);
        Assert.IsTrue(latestFlow.Value.Graph!.Steps.OfType<AgentFlowStepDefinition>().All(step => step.Agent.RevisionUid == latestRevision.Value.Uid));
        var classified = await resources.GetExactAsync<ProjectionResource>(new(workspaceA, archive.Identity.Namespace,
            ProjectionKinds.Projection, "nantes-classified-records"), token);
        Assert.AreEqual("1.0.1", classified?.Value.Definition.ProjectionFlow?.Version);
        var readable = await runs.GetAsync(priorRun.Value.Id, runScope, token);
        Assert.AreEqual(priorRun.ETag, readable?.ETag);
        Assert.AreEqual(oldFlow.Value.DefinitionHash, readable?.Value.DefinitionSnapshot.DefinitionHash);
        Assert.IsNull(await runs.GetAsync(priorRun.Value.Id, FlowRunScope.Workspace(actor.TenantId, new(workspaceB), actor.PrincipalId), token));
        TestContext.WriteLine("Nantes A switched the fixed archive using 2 immutable successor ModelProfiles, 3 Agent revisions, 2 Workflow publications and a qualified Projection binding. B and the old run receipts were preserved.");
        return result;

        async Task<StoredResource<PackDeploymentResource>?> SiblingAsync()
        {
            using var sibling = contexts.Push(actor with { WorkspaceId = workspaceB });
            return await deployments.GetAsync(ResourceScopeRef.Workspace(workspaceB), archive.Identity, token);
        }
    }
}
