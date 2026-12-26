using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Moq;

namespace Agentstration.Agents.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class ResourceRuntimeAgentResolverTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly ResourceScopeRef AgentOwner = ResourceScopeRef.Tenant(TenantId);
    private static readonly ResolvedResourceDependency Lookup = new(
        Guid.NewGuid(), ResourceScopeRef.Instance, new("shared"), ToolResourceKinds.Tool, "lookup", 3);
    private static readonly ResolvedResourceDependency Read = new(
        Guid.NewGuid(), ResourceScopeRef.Instance, new("shared"), ToolResourceKinds.Tool, "read", 4);
    private static readonly ResourceAccessIdentity LookupIdentity = new(
        Lookup.Uid, Lookup.ScopeRef, Lookup.Namespace, Lookup.Kind, Lookup.Generation);

    // A grant request outside the direct, inherited selection is itself a contract violation.
    private readonly Mock<IResourceAccessPolicyService> policies = new(MockBehavior.Strict);

    [TestMethod]
    public async Task InheritedDirectToolUsesTheAgentOwnerGrantDuringWorkspaceExecution()
    {
        policies.Setup(service => service.EvaluateAsync(LookupIdentity, AgentOwner, ResourceAccessAction.Use,
            CancellationToken.None)).ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.ExactGrant));

        var result = await ResolveAsync([Lookup]);

        Assert.AreEqual(AgentOwner, result.AgentScopeRef);
        Assert.AreEqual(new RuntimeToolReference("shared/lookup", Lookup.Namespace, Lookup.ScopeRef,
            Lookup.Uid, Lookup.Generation), result.Definition.ToolReferences.Single());
        policies.Verify(service => service.EvaluateAsync(LookupIdentity, AgentOwner, ResourceAccessAction.Use,
            CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task InheritedDirectToolRequiresAnActiveGrant()
    {
        DenyLookup();

        var error = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(() => ResolveAsync([Lookup]));

        Assert.AreEqual("agent_access_denied", error.Code);
    }

    [TestMethod]
    public async Task LocalToolResolvesWithoutAnAncestorGrant()
    {
        var local = Lookup with { ScopeRef = AgentOwner };

        var result = await ResolveAsync([local]);

        Assert.AreEqual(AgentOwner, result.Definition.ToolReferences.Single().ScopeRef);
    }

    [TestMethod]
    public async Task OnlyTheSelectedToolSetMemberResolvesWithoutADirectGrant()
    {
        var result = await ResolveAsync([], selected: Lookup);

        Assert.AreEqual("shared/lookup", result.Definition.EffectiveToolNames.Single());
        Assert.AreEqual(Lookup.Uid, result.Definition.ToolReferences.Single().Uid);
    }

    [TestMethod]
    public async Task SelectingTheSameToolDirectlyAndThroughASetStillRequiresTheDirectGrant()
    {
        DenyLookup();

        var error = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(
            () => ResolveAsync([Lookup], selected: Lookup));

        Assert.AreEqual("agent_access_denied", error.Code);
    }

    [TestMethod]
    public async Task UnselectedToolSetMemberStillRequiresItsDirectGrant()
    {
        DenyLookup();

        var error = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(
            () => ResolveAsync([Lookup], selected: Read));

        Assert.AreEqual("agent_access_denied", error.Code);
    }

    private void DenyLookup() =>
        policies.Setup(service => service.EvaluateAsync(LookupIdentity, AgentOwner, ResourceAccessAction.Use,
            CancellationToken.None)).ReturnsAsync(new ResourceAccessDecision(false, ResourceAccessDecisionReasons.GrantMissing));

    private Task<ResolvedRuntimeAgent> ResolveAsync(ResolvedResourceDependency[] direct,
        ResolvedResourceDependency? selected = null)
    {
        var store = new Mock<IResourceStore>(MockBehavior.Loose);
        var queries = new Mock<IAgentResourceQueries>(MockBehavior.Loose);
        var context = new Mock<ICurrentRequestContext>(MockBehavior.Loose);
        context.SetupGet(value => value.AccessMode).Returns(ControlPlaneAccessMode.Workspace);
        context.SetupGet(value => value.Current).Returns(new RequestContext(Guid.NewGuid(), TenantId, Guid.NewGuid()));

        var agent = new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "assistant" },
            Uid = Guid.NewGuid(),
            ScopeRef = AgentOwner,
            Generation = 2,
            Definition = new()
            {
                DisplayName = "Assistant",
                Instructions = "Use sources.",
                ModelProfile = new("local"),
                Tools = direct.Select(Reference).ToArray()
            }
        };
        store.Setup(value => value.GetExactAsync<AgentResource>(
            new ScopedResourceAddress(AgentOwner, agent.Namespace, agent.Kind, agent.Name), CancellationToken.None))
            .ReturnsAsync(Stored(agent));

        ResolvedResourceDependency[] pins = selected is null ? direct : [.. direct, selected];
        foreach (var pin in pins.Distinct())
        {
            var tool = new ToolResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = pin.Kind,
                Metadata = new() { Namespace = pin.Namespace, Name = pin.Name },
                Uid = pin.Uid,
                Generation = pin.Generation,
                ScopeRef = pin.ScopeRef
            };
            store.Setup(value => value.GetExactAsync<ToolResource>(
                new ScopedResourceAddress(pin.ScopeRef, pin.Namespace, pin.Kind, pin.Name), CancellationToken.None))
                .ReturnsAsync(Stored(tool));
        }

        var definition = new AgentDefinitionCompiler().Compile(agent,
            new() { Environment = "local", RuntimeProfileName = "maf-builtin", HostingMode = AgentHostingMode.InProcess },
            toolSetTools: selected is null ? [] : [Reference(selected)],
            toolSetAssignments: selected is null ? [] : [SelectMember(store, selected)],
            toolPins: pins);
        var revision = new AgentRevision
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentRevision,
            Metadata = new() { Name = AgentRevision.NameFor(agent.Name, agent.Generation) },
            Uid = Guid.NewGuid(),
            ScopeRef = AgentOwner,
            AgentUid = agent.Uid,
            AgentName = agent.Name,
            AgentVersion = agent.Generation,
            Definition = definition,
            DefinitionHash = definition.DefinitionHash,
            CreatedAt = DateTimeOffset.UnixEpoch,
            ProvisioningState = ProvisioningState.Succeeded
        };
        queries.Setup(value => value.FindRevisionAsync(agent.Uid, agent.Generation, CancellationToken.None))
            .ReturnsAsync(Stored(revision));
        var resolver = new ResourceRuntimeAgentResolver(store.Object, queries.Object, policies.Object,
            context.Object, Mock.Of<IRequestContextScopeFactory>());
        return resolver.ResolveAsync(new RuntimeAgentReference(agent.Name, agent.Generation)
        {
            ScopeRef = AgentOwner,
            ResourceUid = agent.Uid,
            RevisionUid = revision.Uid,
            DefinitionHash = revision.DefinitionHash
        }, CancellationToken.None);
    }

    private static ResolvedAgentToolSetAssignment SelectMember(Mock<IResourceStore> store, ResolvedResourceDependency selected)
    {
        var version = new ToolSetVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolSetVersion,
            Metadata = new() { Name = "documents-v1" },
            Uid = Guid.NewGuid(),
            ScopeRef = ResourceScopeRef.Instance,
            Generation = 1,
            ToolSetUid = Guid.NewGuid(),
            ToolSetName = "documents",
            ToolSetGeneration = 2,
            Version = "1.0.0",
            DefinitionHash = "documents-v1",
            PublishedAt = DateTimeOffset.UnixEpoch,
            Members = [Member(Lookup), Member(Read)]
        };
        store.Setup(value => value.ListAllAsync<ToolSetVersionResource>(ToolResourceKinds.ToolSetVersion,
            CancellationToken.None)).ReturnsAsync(new[] { Stored(version) });
        return new()
        {
            ToolSetUid = version.Uid,
            ToolSetScopeRef = version.ScopeRef.Value,
            ToolSetGeneration = version.Generation,
            ToolSetName = version.ToolSetName,
            ToolSetNamespace = version.Namespace,
            Version = version.Version,
            DefinitionHash = version.DefinitionHash,
            Members = [ToolResourceIdentity.CatalogId(selected.Namespace, selected.Name)]
        };
    }

    private static PublishedToolSetMember Member(ResolvedResourceDependency tool) => new()
    {
        Capability = tool.Name,
        Route = tool.Name,
        ToolName = tool.Name,
        ToolNamespace = tool.Namespace,
        ToolScopeRef = tool.ScopeRef,
        ToolUid = tool.Uid,
        ToolGeneration = tool.Generation,
        ProviderName = "local",
        ProviderNamespace = ResourceNamespace.Default,
        ProviderScopeRef = ResourceScopeRef.Instance,
        ProviderUid = Guid.NewGuid(),
        ProviderGeneration = 1,
        ExternalToolId = tool.Name,
        InputSchema = JsonSerializer.SerializeToElement(new { type = "object" })
    };

    private static ResourceReference Reference(ResolvedResourceDependency tool) =>
        new(tool.Name, tool.ScopeRef, tool.Namespace);

    private static StoredResource<T> Stored<T>(T resource) where T : Resource =>
        new(resource, "etag", DateTimeOffset.UnixEpoch);
}
