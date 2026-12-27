using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class AgentModelProfileAdoptionTests : ModelManagementApiTestBase
{
    private static readonly ResourceScopeRef Instance = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Default;

    [TestMethod]
    public async Task AdoptionPublishesTheReviewedPinAndPreservesTheExistingFlowAndAdmittedRun()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        var requestScopes = services.GetRequiredService<IRequestContextScopeFactory>();
        using var owner = requestScopes.PushInstance(context);
        var profiles = services.GetRequiredService<ModelProfileManagementService>();
        var agents = services.GetRequiredService<AgentManagementService>();
        var revisions = services.GetRequiredService<IAgentResourceQueries>();
        var preparation = services.GetRequiredService<IAgentRuntimePreparationService>();
        var runtime = services.GetRequiredService<IRuntimeAgentResolver>();

        var originalProfile = await CreateProfileAsync(profiles);
        var originalAgent = await CreateAgentAsync(agents, Instance, originalProfile.Value.Name);
        var originalRevision = await agents.EnsureExecutionRevisionAsync(Namespace, originalAgent.Value.Name,
            Instance, originalAgent.Value.Generation, default);
        var unselected = await CreateAgentAsync(agents, Instance, originalProfile.Value.Name, "unselected-agent");
        var unselectedRevision = await agents.EnsureExecutionRevisionAsync(Namespace, unselected.Value.Name,
            Instance, unselected.Value.Generation, default);
        var oldReference = Reference(originalAgent.Value, originalRevision.Value);
        Assert.IsTrue((await runtime.ResolveAsync(oldReference, default)).Ready);
        Assert.AreEqual(originalProfile.Value.Generation, originalRevision.Value.Definition.ModelProfilePin?.Generation);

        var flows = services.GetRequiredService<FlowService>();
        var flowId = new FlowId("agent-profile-adoption-flow");
        _ = await flows.CreateExactAsync(Instance, new CreateFlowCommand(flowId.Value, null, "1.0.0", true,
            new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, originalAgent.Value.Name,
                Namespace: Namespace, ScopeRef: Instance))), Namespace, default);
        var originalFlow = await flows.PublishVersionExactAsync(Instance, flowId, "1.0.0", false, default);
        var originalTarget = ((DirectFlowDefinition)originalFlow.Value.Definition).Target;
        Assert.AreEqual(originalRevision.Value.Uid, originalTarget.RevisionUid);
        Assert.AreEqual(originalRevision.Value.DefinitionHash, originalTarget.DefinitionHash);

        using var client = factory.CreateClient();
        SelectConsoleContext(client, Instance);
        using var admission = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = oldReference,
            Input = new RuntimeRunInput { Messages = [new(RuntimeMessageRole.User, "Use the published profile.")] },
            Origin = RuntimeRunOrigin.Api
        });
        Assert.AreEqual(HttpStatusCode.Accepted, admission.StatusCode, await admission.Content.ReadAsStringAsync());
        var originalRun = await admission.Content.ReadFromJsonAsync<RuntimeRun>();
        Assert.IsNotNull(originalRun);
        Assert.AreEqual(oldReference, originalRun.Properties.Agent);

        var proposedProfile = await ChangeTokenLimitAsync(profiles, originalProfile, 1024);
        Assert.AreEqual(originalProfile.Value.Uid, proposedProfile.Value.Uid);
        Assert.AreEqual(originalProfile.Value.Generation + 1, proposedProfile.Value.Generation);
        Assert.AreEqual(originalRevision.Value.Name, (await preparation.PrepareAsync(Namespace, originalAgent.Value.Name,
            Instance, originalAgent.Value.Generation, default)).RevisionName);
        var stalePin = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(
            () => runtime.ResolveAsync(oldReference, default));
        Assert.AreEqual("agent_model_profile_unavailable", stalePin.Code);

        var review = await agents.ReviewModelProfileAdoptionAsync(Instance, Namespace, originalAgent.Value.Name, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Eligible, review.Status);
        var evidence = review.Evidence;
        Assert.IsNotNull(evidence);
        Assert.AreEqual(originalAgent.ETag, evidence.Agent.ETag);
        Assert.AreEqual(originalRevision.Value.Uid, evidence.SourceRevision.Uid);
        Assert.AreEqual(originalRevision.Value.DefinitionHash, evidence.SourceDefinitionHash);
        Assert.AreEqual(originalRevision.Value.Definition.ModelProfilePin, evidence.PinnedProfile);
        Assert.AreEqual(proposedProfile.Value.Uid, evidence.ProposedProfile.Uid);
        Assert.AreEqual(proposedProfile.Value.Generation, evidence.ProposedProfile.Generation);
        Assert.AreEqual(proposedProfile.ETag, evidence.ProposedProfile.ETag);
        Assert.IsTrue(evidence.OtherDependencies.Any(dependency => dependency.Uid == originalRevision.Value.Definition.RuntimeProfilePin?.Uid));
        await AssertNoNewRevisionAsync(agents, revisions, originalAgent);

        var actionId = Guid.NewGuid();
        var result = await agents.AdoptModelProfileAsync(actionId, evidence, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Published, result.Status, result.Reason);
        var published = result.Publication;
        Assert.IsNotNull(published);
        var current = await agents.GetAgentExactAsync(Instance, Namespace, originalAgent.Value.Name, default);
        Assert.IsNotNull(current);
        Assert.AreEqual(originalAgent.Value.Uid, current.Value.Uid);
        Assert.AreEqual(originalAgent.Value.Generation + 1, current.Value.Generation);
        Assert.AreEqual(current.ETag, published.Agent.ETag);
        Assert.AreNotEqual(originalAgent.ETag, current.ETag);
        Assert.AreEqual(JsonSerializer.Serialize(originalAgent.Value.Definition), JsonSerializer.Serialize(current.Value.Definition));

        var revision = await revisions.FindRevisionAsync(current.Value.Uid, current.Value.Generation, default);
        Assert.IsNotNull(revision, "The new immutable revision must exist before preparation.");
        Assert.AreNotEqual(originalRevision.Value.Uid, revision.Value.Uid);
        Assert.AreNotEqual(originalRevision.Value.DefinitionHash, revision.Value.DefinitionHash);
        Assert.AreEqual(published.Revision.Uid, revision.Value.Uid);
        Assert.AreEqual(published.DefinitionHash, revision.Value.DefinitionHash);
        Assert.AreEqual(evidence.ProposedProfile, published.ModelProfile);
        var expectedDefinition = originalRevision.Value.Definition with
        {
            AgentVersion = current.Value.Generation,
            ModelProfilePin = evidence.PinnedProfile with { Generation = proposedProfile.Value.Generation },
            DefinitionHash = revision.Value.DefinitionHash
        };
        Assert.AreEqual(JsonSerializer.Serialize(expectedDefinition), JsonSerializer.Serialize(revision.Value.Definition));
        using (requestScopes.PushSystem())
            Assert.IsNull(await revisions.FindDeploymentByRevisionAsync(Namespace, revision.Value.Name, default));

        Assert.AreEqual(revision.Value.Name, (await preparation.PrepareAsync(Namespace, current.Value.Name,
            Instance, current.Value.Generation, default)).RevisionName);
        var resolved = await runtime.ResolveAsync(Reference(current.Value, revision.Value), default);
        Assert.IsTrue(resolved.Ready);
        Assert.AreEqual(published.Revision.Uid, resolved.RevisionUid);
        var retry = await preparation.PrepareAsync(Namespace, current.Value.Name, Instance, current.Value.Generation, default);
        Assert.AreEqual(revision.Value.Name, retry.RevisionName);
        var replay = await agents.AdoptModelProfileAsync(actionId, evidence, default);
        Assert.AreEqual(result, replay);
        var conflictingReplay = await agents.AdoptModelProfileAsync(actionId,
            evidence with { SourceDefinitionHash = "different-reviewed-hash" }, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Conflict, conflictingReplay.Status);
        Assert.IsNull(conflictingReplay.Publication);

        var noChange = await agents.ReviewModelProfileAdoptionAsync(Instance, Namespace, current.Value.Name, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Unchanged, noChange.Status);
        Assert.IsNotNull(noChange.Evidence);
        var unchanged = await agents.AdoptModelProfileAsync(Guid.NewGuid(), noChange.Evidence, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Unchanged, unchanged.Status);
        await AssertNoNewRevisionAsync(agents, revisions, current);
        await AssertNoNewRevisionAsync(agents, revisions, unselected);
        Assert.AreEqual(unselectedRevision.ETag,
            (await revisions.FindRevisionAsync(unselected.Value.Uid, unselected.Value.Generation, default))?.ETag);

        var old = await revisions.FindRevisionAsync(originalAgent.Value.Uid, originalAgent.Value.Generation, default);
        Assert.IsNotNull(old);
        Assert.AreEqual(originalRevision.ETag, old.ETag);
        Assert.AreEqual(JsonSerializer.Serialize(originalRevision.Value), JsonSerializer.Serialize(old.Value));
        var retainedFlow = await flows.GetVersionExactAsync(Instance, flowId, "1.0.0", default);
        Assert.IsNotNull(retainedFlow);
        Assert.AreEqual(originalFlow.ETag, retainedFlow.ETag);
        Assert.AreEqual(originalTarget, ((DirectFlowDefinition)retainedFlow.Value.Definition).Target);
        var retainedRun = await client.GetFromJsonAsync<RuntimeRun>(
            $"/api/runtime/runs/{originalRun.Id}?scopeRef={Uri.EscapeDataString(originalRun.ExecutionScopeRef.Value)}");
        Assert.IsNotNull(retainedRun);
        Assert.AreEqual(oldReference, retainedRun.Properties.Agent);
        Assert.AreEqual(originalRun.Status.State, retainedRun.Status.State);
    }

    [TestMethod]
    public async Task AdoptionRejectsConcurrentProfileAndAgentChangesAndInheritedWrites()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        var requestScopes = services.GetRequiredService<IRequestContextScopeFactory>();
        using var owner = requestScopes.PushInstance(context);
        var profiles = services.GetRequiredService<ModelProfileManagementService>();
        var agents = services.GetRequiredService<AgentManagementService>();
        var revisions = services.GetRequiredService<IAgentResourceQueries>();
        var original = await CreateProfileAsync(profiles);
        var agent = await CreateAgentAsync(agents, Instance, original.Value.Name);
        _ = await agents.EnsureExecutionRevisionAsync(Namespace, agent.Value.Name, Instance, agent.Value.Generation, default);
        var proposed = await ChangeTokenLimitAsync(profiles, original, 1024);
        var review = await agents.ReviewModelProfileAdoptionAsync(Instance, Namespace, agent.Value.Name, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Eligible, review.Status);
        Assert.IsNotNull(review.Evidence);

        using (requestScopes.Push(context))
        {
            var inheritedWrite = await agents.AdoptModelProfileAsync(Guid.NewGuid(), review.Evidence, default);
            Assert.AreEqual(AgentModelProfileAdoptionStatus.Denied, inheritedWrite.Status);
            Assert.IsNull(inheritedWrite.Publication);
        }
        await AssertNoNewRevisionAsync(agents, revisions, agent);

        _ = await ChangeTokenLimitAsync(profiles, proposed, 2048);
        var stale = await agents.AdoptModelProfileAsync(Guid.NewGuid(), review.Evidence, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Conflict, stale.Status);
        Assert.IsNull(stale.Publication);
        await AssertNoNewRevisionAsync(agents, revisions, agent);

        var refreshed = await agents.ReviewModelProfileAdoptionAsync(Instance, Namespace, agent.Value.Name, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Eligible, refreshed.Status);
        Assert.IsNotNull(refreshed.Evidence);
        var updatedAgent = await agents.PutAgentAsync(agent.Value with
        {
            Definition = agent.Value.Definition with { Description = "Concurrent change to the Agent." }
        }, agent.ETag, false, default);
        var staleAgent = await agents.AdoptModelProfileAsync(Guid.NewGuid(), refreshed.Evidence, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Conflict, staleAgent.Status);
        Assert.IsNull(staleAgent.Publication);
        var missingRevision = await agents.ReviewModelProfileAdoptionAsync(Instance, Namespace, agent.Value.Name, default);
        Assert.IsTrue(missingRevision.Status is AgentModelProfileAdoptionStatus.Unsupported
            or AgentModelProfileAdoptionStatus.Conflict, missingRevision.Reason);
        Assert.IsNull(missingRevision.Evidence);
        Assert.IsNull(await revisions.FindRevisionAsync(updatedAgent.Value.Uid, updatedAgent.Value.Generation, default));
        await AssertNoNewRevisionAsync(agents, revisions, updatedAgent);
    }

    [TestMethod]
    public async Task AdoptionRejectsARecreatedProfileEvenWhenItsNameAndGenerationMatch()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        using var owner = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(context);
        var profiles = services.GetRequiredService<ModelProfileManagementService>();
        var agents = services.GetRequiredService<AgentManagementService>();
        var revisions = services.GetRequiredService<IAgentResourceQueries>();
        var store = services.GetRequiredService<IResourceStore>();
        var original = await CreateProfileAsync(profiles);
        var agent = await CreateAgentAsync(agents, Instance, original.Value.Name);
        _ = await agents.EnsureExecutionRevisionAsync(Namespace, agent.Value.Name, Instance, agent.Value.Generation, default);
        var proposed = await ChangeTokenLimitAsync(profiles, original, 1024);
        var reviewed = await agents.ReviewModelProfileAdoptionAsync(Instance, Namespace, agent.Value.Name, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Eligible, reviewed.Status);
        Assert.IsNotNull(reviewed.Evidence);

        await store.DeleteExactAsync(reviewed.Evidence.ProposedProfile.Address, proposed.ETag, default);
        var recreated = await CreateProfileAsync(profiles);
        var replacement = await ChangeTokenLimitAsync(profiles, recreated, 1024);
        Assert.AreEqual(proposed.Value.Name, replacement.Value.Name);
        Assert.AreEqual(proposed.Value.Generation, replacement.Value.Generation);
        Assert.AreNotEqual(proposed.Value.Uid, replacement.Value.Uid);

        var refused = await agents.AdoptModelProfileAsync(Guid.NewGuid(), reviewed.Evidence, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Conflict, refused.Status);
        Assert.IsNull(refused.Publication);
        var replacementReview = await agents.ReviewModelProfileAdoptionAsync(Instance, Namespace, agent.Value.Name, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Conflict, replacementReview.Status);
        Assert.IsNull(replacementReview.Evidence);
        await AssertNoNewRevisionAsync(agents, revisions, agent);
    }

    [TestMethod]
    public async Task AdoptionIsUnsupportedForAnAgentManagedByAPack()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        using var owner = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(context);
        var profiles = services.GetRequiredService<ModelProfileManagementService>();
        var agents = services.GetRequiredService<AgentManagementService>();
        var revisions = services.GetRequiredService<IAgentResourceQueries>();
        var governance = services.GetRequiredService<IResourceGovernanceContext>();
        var profile = await CreateProfileAsync(profiles);
        StoredResource<AgentResource> agent;
        StoredResource<AgentRevision> revision;
        using (governance.Push(ResourceGovernance.Pack("/instances/local/InstalledPack/adoption", "test/adoption", "1.0.0")))
        {
            agent = await CreateAgentAsync(agents, Instance, profile.Value.Name);
            revision = await agents.EnsureExecutionRevisionAsync(Namespace, agent.Value.Name, Instance, agent.Value.Generation, default);
        }
        Assert.IsTrue(agent.Value.Governance.IsManaged);
        var proposed = await ChangeTokenLimitAsync(profiles, profile, 1024);

        var review = await agents.ReviewModelProfileAdoptionAsync(Instance, Namespace, agent.Value.Name, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Unsupported, review.Status);
        Assert.IsNull(review.Evidence);
        var evidence = new AgentModelProfileAdoptionEvidence(Version(agent), Version(revision), revision.Value.DefinitionHash,
            revision.Value.Definition.ModelProfilePin!, Version(proposed), []);
        var denied = await agents.AdoptModelProfileAsync(Guid.NewGuid(), evidence, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Unsupported, denied.Status);
        Assert.IsNull(denied.Publication);
        await AssertNoNewRevisionAsync(agents, revisions, agent);
    }

    [TestMethod]
    public async Task AdoptionRechecksRevokedUseForTheExactInheritedProfile()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        var requestScopes = services.GetRequiredService<IRequestContextScopeFactory>();
        var profiles = services.GetRequiredService<ModelProfileManagementService>();
        var agents = services.GetRequiredService<AgentManagementService>();
        var revisions = services.GetRequiredService<IAgentResourceQueries>();
        var policies = services.GetRequiredService<IResourceAccessPolicyService>();
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        using var request = requestScopes.Push(context);

        StoredResource<ModelProfileResource> original;
        using (requestScopes.PushInstance(context))
        {
            original = await CreateProfileAsync(profiles);
            await SetProfileAccessAsync(original.Value, use: true);
            var runtime = await services.GetRequiredService<IResourceStore>().GetExactAsync<RuntimeProfileResource>(
                new(Instance, Namespace, RuntimeProfileResourceKinds.RuntimeProfile, "maf-builtin"), default);
            Assert.IsNotNull(runtime);
            await SetProfileAccessAsync(runtime.Value, use: true);
        }

        var agent = await CreateAgentAsync(agents, workspace, original.Value.Name);
        _ = await agents.EnsureExecutionRevisionAsync(Namespace, agent.Value.Name, workspace, agent.Value.Generation, default);
        StoredResource<ModelProfileResource> proposed;
        using (requestScopes.PushInstance(context))
        {
            proposed = await ChangeTokenLimitAsync(profiles, original, 1024);
            await SetProfileAccessAsync(proposed.Value, use: true);
        }

        var review = await agents.ReviewModelProfileAdoptionAsync(workspace, Namespace, agent.Value.Name, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Eligible, review.Status);
        Assert.IsNotNull(review.Evidence);
        Assert.AreEqual(workspace, review.Evidence.Agent.Scope);
        Assert.AreEqual(Instance, review.Evidence.ProposedProfile.Scope);
        Assert.AreEqual(proposed.Value.Uid, review.Evidence.ProposedProfile.Uid);
        Assert.IsNotNull(review.Evidence.OtherDependencyUseProofs);
        var runtimeProof = review.Evidence.OtherDependencyUseProofs.Single();
        Assert.AreEqual(RuntimeProfileResourceKinds.RuntimeProfile, runtimeProof.Resource.Kind);
        Assert.AreEqual(Instance, runtimeProof.Resource.Scope);
        Assert.AreEqual(runtimeProof.Resource, runtimeProof.PolicySource);
        Assert.IsFalse(string.IsNullOrWhiteSpace(runtimeProof.PolicyETag));
        using (requestScopes.PushInstance(context))
            await SetProfileAccessAsync(proposed.Value, use: false);

        var denied = await agents.AdoptModelProfileAsync(Guid.NewGuid(), review.Evidence, default);
        Assert.AreEqual(AgentModelProfileAdoptionStatus.Denied, denied.Status);
        Assert.IsNull(denied.Publication);
        await AssertNoNewRevisionAsync(agents, revisions, agent);

        using (requestScopes.PushInstance(context))
            await SetProfileAccessAsync(proposed.Value, use: true);
        var identities = services.GetRequiredService<IIdentityStore>();
        var now = DateTimeOffset.UnixEpoch;
        var writer = new Principal(Guid.NewGuid(), PrincipalKind.Human, "Adoption writer", null, PrincipalStatus.Active, now);
        var role = new RoleDefinition(Guid.NewGuid(), "adoption-writer", "Adoption writer",
            [AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite], false);
        var assignment = new RoleAssignment(Guid.NewGuid(), context.TenantId, writer.Id, PrincipalType.User, role.Id,
            AuthorizationScopes.Workspace(context.WorkspaceId));
        await identities.AddPrincipalAsync(writer, default);
        await identities.AddMembershipAsync(new(Guid.NewGuid(), context.TenantId, writer.Id, MembershipStatus.Active, now), default);
        await identities.AddWorkspaceMembershipAsync(new(Guid.NewGuid(), context.WorkspaceId, writer.Id, MembershipStatus.Active, now), default);
        await identities.AddRoleDefinitionAsync(role, default);
        await identities.AddRoleAssignmentAsync(assignment, default);
        using (requestScopes.Push(context with { PrincipalId = writer.Id }))
        {
            var authorized = await agents.ReviewModelProfileAdoptionAsync(workspace, Namespace, agent.Value.Name, default);
            Assert.AreEqual(AgentModelProfileAdoptionStatus.Eligible, authorized.Status, authorized.Reason);
            Assert.IsNotNull(authorized.Evidence);
            await identities.RemoveRoleAssignmentAsync(assignment.Id, default);
            var revoked = await agents.AdoptModelProfileAsync(Guid.NewGuid(), authorized.Evidence, default);
            Assert.AreEqual(AgentModelProfileAdoptionStatus.Denied, revoked.Status);
            Assert.IsNull(revoked.Publication);
        }
        await AssertNoNewRevisionAsync(agents, revisions, agent);

        async Task SetProfileAccessAsync(Resource profile, bool use)
        {
            var policy = await policies.GetAsync(profile.Uid, default);
            ResourceAccessAction[] actions = use
                ? [ResourceAccessAction.Discover, ResourceAccessAction.Use]
                : [ResourceAccessAction.Discover];
            var grants = (policy?.Policy.Grants ?? []).Where(grant => grant.TargetScopeRef != workspace)
                .Append(new ResourceAccessGrant(workspace, actions)).ToArray();
            _ = await policies.PutAsync(new ResourceAccessPolicy(
                new(profile.Uid, Instance, profile.Namespace, profile.Kind, profile.Generation), grants), policy?.ETag, default);
        }
    }

    private static Task<StoredResource<ModelProfileResource>> CreateProfileAsync(ModelProfileManagementService profiles) =>
        profiles.CreateAsync(new ModelProfileResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ModelResourceKinds.ModelProfile,
            ScopeRef = Instance,
            Metadata = new() { Name = "agent-adoption-profile" },
            Definition = Request("agent-adoption-profile", "test-model").Properties
        }, default);

    private static Task<StoredResource<AgentResource>> CreateAgentAsync(AgentManagementService agents,
        ResourceScopeRef owner, string profileName, string name = "model-profile-adoption") =>
        agents.PutAgentAsync(new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            ScopeRef = owner,
            Metadata = new() { Name = name },
            Definition = new()
            {
                DisplayName = "Model Profile adoption",
                Instructions = "Use the pinned configuration.",
                ModelProfile = new(profileName, Instance, Namespace),
                RuntimeProfile = new("maf-builtin", Instance, Namespace)
            }
        }, null, true, default);

    private static Task<StoredResource<ModelProfileResource>> ChangeTokenLimitAsync(ModelProfileManagementService profiles,
        StoredResource<ModelProfileResource> profile, int maxTokens) =>
        profiles.PutAsync(profile.Value.Namespace, profile.Value.Name, Instance, profile.Value.Definition with
        {
            Generation = profile.Value.Definition.Generation with { MaxOutputTokens = maxTokens }
        }, profile.ETag, default);

    private static RuntimeAgentReference Reference(AgentResource agent, AgentRevision revision) =>
        new(agent.Name, agent.Generation)
        {
            Namespace = agent.Namespace,
            ScopeRef = agent.ScopeRef,
            ResourceUid = agent.Uid,
            RevisionUid = revision.Uid,
            DefinitionHash = revision.DefinitionHash
        };

    private static AgentAdoptionResourceVersion Version<T>(StoredResource<T> stored) where T : Resource =>
        new(Instance, stored.Value.Namespace, stored.Value.Kind, stored.Value.Name, stored.Value.Uid,
            stored.Value.Generation, stored.ETag);

    private static async Task AssertNoNewRevisionAsync(AgentManagementService agents, IAgentResourceQueries revisions,
        StoredResource<AgentResource> original)
    {
        var current = await agents.GetAgentExactAsync(original.Value.ScopeRef!.Value,
            original.Value.Namespace, original.Value.Name, default);
        Assert.IsNotNull(current);
        Assert.AreEqual(original.ETag, current.ETag);
        Assert.AreEqual(original.Value.Generation, current.Value.Generation);
        Assert.IsNull(await revisions.FindRevisionAsync(original.Value.Uid, original.Value.Generation + 1, default));
    }
}
