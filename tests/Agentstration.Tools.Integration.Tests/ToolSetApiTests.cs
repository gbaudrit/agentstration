using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Api.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;
using CatalogueOperation = Agentstration.ResourceManagement.Contracts.ResourceLifecycleOperation;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ToolSetApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task InheritedPublicationMetadataUsesParentDiscoveryAndDoesNotDiscloseDeniedParents()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        var identities = new List<Guid>();
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            foreach (var name in new[] { "visible-publication", "denied-publication" })
            {
                var parent = await store.PutExactAsync(ResourceScopeRef.Instance,
                    ToolSet(ResourceScopeRef.Instance, name, "9.0.0", []), null, true, default);
                identities.Add(parent.Value.Uid);
                await store.PutExactAsync(ResourceScopeRef.Instance, new ToolSetVersionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ToolResourceKinds.ToolSetVersion,
                    Metadata = new() { Name = $"{name}-1.0.0" },
                    ScopeRef = ResourceScopeRef.Instance,
                    ToolSetUid = parent.Value.Uid,
                    ToolSetName = name,
                    ToolSetGeneration = parent.Value.Generation,
                    Version = "1.0.0",
                    DefinitionHash = "fixture",
                    PublishedAt = DateTimeOffset.UnixEpoch
                }, null, true, default);
                if (name == "visible-publication")
                    await factory.Services.GetRequiredService<IResourceAccessPolicyService>().PutAsync(
                        new(new(parent.Value.Uid, ResourceScopeRef.Instance, parent.Value.Namespace,
                            ToolResourceKinds.ToolSet, parent.Value.Generation),
                            [new(workspace, [ResourceAccessAction.Discover])]), null, default);
            }
        }
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context))
        {
            var publications = await store.FindLatestToolSetVersionsAsync(identities, default);
            Assert.HasCount(1, publications);
            Assert.AreEqual("1.0.0", publications[identities[0]]);
            Assert.IsFalse(publications.ContainsKey(identities[1]));
            var rows = await factory.Services.GetRequiredService<ToolSetService>().ListAsync(default);
            Assert.AreEqual("1.0.0", rows.Single(value => value.Value.Uid == identities[0]).Value.PublishedVersion);
            Assert.IsFalse(rows.Any(value => value.Value.Uid == identities[1]));
        }
    }

    [TestMethod]
    public async Task CollectionPublicationProjectionKeepsDraftsNamespacesAndExactIdentitiesIndependent()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        var draft = await store.PutExactAsync(scope, ToolSet(scope, "publication-list", "9.0.0", []) with
        {
            Definition = new() { DisplayName = "Unpublished changes", Version = "9.0.0", Publish = false }
        }, null, true, default);
        var homonym = await store.PutExactAsync(scope, ToolSet(scope, "publication-list", "8.0.0", []) with
        {
            Metadata = new() { Name = "publication-list", Namespace = new("other") }
        }, null, true, default);
        foreach (var (source, version, date) in new[] { (draft.Value, "1.0.0", 1), (draft.Value, "2.0.0", 2), (homonym.Value, "7.0.0", 3) })
        {
            await store.PutExactAsync(scope, new ToolSetVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolSetVersion,
                Metadata = new() { Name = $"publication-list-{date}", Namespace = source.Namespace },
                ScopeRef = scope,
                ToolSetUid = source.Uid,
                ToolSetName = source.Name,
                ToolSetGeneration = source.Generation,
                Version = version,
                DefinitionHash = "fixture",
                PublishedAt = DateTimeOffset.UnixEpoch.AddDays(date)
            }, null, true, default);
        }
        var resources = await factory.Services.GetRequiredService<ToolSetService>().ListAsync(default);
        Assert.AreEqual("2.0.0", resources.Single(value => value.Value.Uid == draft.Value.Uid).Value.PublishedVersion);
        Assert.AreEqual("7.0.0", resources.Single(value => value.Value.Uid == homonym.Value.Uid).Value.PublishedVersion);
        Assert.AreEqual("9.0.0", (await store.GetExactAsync<ToolSetResource>(ScopedResourceAddress.Create(scope, draft.Value.Namespace, ToolResourceKinds.ToolSet, draft.Value.Name), default))!.Value.Definition.Version);
        Assert.IsNull((await store.GetExactAsync<ToolSetResource>(ScopedResourceAddress.Create(scope, draft.Value.Namespace, ToolResourceKinds.ToolSet, draft.Value.Name), default))!.Value.PublishedVersion,
            "The projection must not mutate the stored draft or its ETag.");
        Assert.IsEmpty(await store.FindLatestToolSetVersionsAsync([], default));
        Assert.IsEmpty(await store.FindLatestToolSetVersionsAsync([Guid.NewGuid()], default));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => store.FindLatestToolSetVersionsAsync(Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).ToArray(), default));
    }

    [TestMethod]
    public async Task PublicationSelectorsOmitUnlistedVersionsAndParentsWhileHistoryRemainsReadable()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var owner = ResourceScopeRef.Workspace(context.WorkspaceId);
        using var request = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        await SeedToolAsync(store, owner, "catalogue.read", "read");
        var sets = factory.Services.GetRequiredService<ToolSetService>();
        var draft = await sets.CreateAsync(ToolSet(owner, "catalogue-set", "1.0.0",
            [Member("catalogue.read", "knowledge.read", "read")]), default);
        await sets.PutAsync(ResourceNamespace.Default, draft.Value.Name, draft.Value.Definition with { Version = "2.0.0" },
            draft.ETag, default);
        var retired = (await sets.GetVersionExactAsync(owner, ResourceNamespace.Default, draft.Value.Name, "2.0.0", default))!.Value;

        var flowRepository = factory.Services.GetRequiredService<IFlowRepository>();
        var id = new FlowId("catalogue-flow", new("catalogue.fixture"));
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "assistant"));
        var epoch = DateTimeOffset.UnixEpoch;
        var flow = (await flowRepository.CreateAsync(new(owner, id, id.Value, null, "2.0.0", true, "2.0.0",
            definition, new Dictionary<string, string>(), epoch, epoch), default)).Value;
        foreach (var version in new[] { "1.0.0", "2.0.0" })
            await flowRepository.CreateVersionAsync(new(owner, id, version, null, definition, flow.Metadata,
                version == "1.0.0" ? epoch : epoch.AddDays(1))
            { ResourceUid = flow.Uid }, default);

        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        var ownerQuery = "scopeRef=" + Uri.EscapeDataString(owner.Value);
        var toolPath = $"/api/toolsets/{draft.Value.Name}/versions";
        var flowPath = $"/api/namespaces/{id.Namespace.Value}/flows/{id.Value}/versions";
        await UnlistAsync(new(retired.Uid, new(owner, retired.Namespace, retired.Kind, retired.Name), retired.Version));
        await UnlistAsync(new(flow.Uid, new(owner, id.Namespace, ResourceLifecycleKinds.FlowVersion, id.Value), "2.0.0"));

        Assert.AreEqual("1.0.0", (await ToolVersionsAsync("true")).Single());
        Assert.AreEqual("1.0.0", (await ToolVersionsAsync("true", exact: false)).Single());
        string[] history = ["1.0.0", "2.0.0"];
        CollectionAssert.AreEquivalent(history, await ToolVersionsAsync("false"));
        Assert.AreEqual("1.0.0", (await FlowVersionsAsync("true")).Single());
        CollectionAssert.AreEquivalent(history, await FlowVersionsAsync("false"));
        var catalogue = await client.GetFromJsonAsync<ValueResponse<ToolSetResource>>("/api/toolsets");
        Assert.AreEqual("1.0.0", catalogue!.Value.Single(item => item.Uid == draft.Value.Uid).PublishedVersion);

        await UnlistAsync(new(draft.Value.Uid, new(owner, draft.Value.Namespace, draft.Value.Kind, draft.Value.Name)));
        await UnlistAsync(new(flow.Uid, new(owner, id.Namespace, FlowResourceKinds.Flow, id.Value)));
        Assert.IsEmpty(await ToolVersionsAsync("true"));
        Assert.IsEmpty(await ToolVersionsAsync("true", exact: false));
        Assert.IsEmpty(await FlowVersionsAsync("true"));
        Assert.HasCount(2, await ToolVersionsAsync("false"));
        Assert.HasCount(2, await FlowVersionsAsync("false"));
        var exactTool = await client.GetFromJsonAsync<ToolSetVersionResource>($"{toolPath}/2.0.0?{ownerQuery}");
        Assert.AreEqual(retired.Uid, exactTool!.Uid);
        var exactFlow = await client.GetFromJsonAsync<FlowVersionResponse>($"{flowPath}/2.0.0?{ownerQuery}");
        Assert.AreEqual("2.0.0", exactFlow!.Version);

        async Task UnlistAsync(ResourceLifecycleTarget target)
        {
            using var response = await client.PutAsJsonAsync($"/api/management/resource-lifecycle/{target.Uid:D}",
                new ResourceLifecycleChange(target, CatalogueOperation.Unlist));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        async Task<string[]> ToolVersionsAsync(string selectable, bool exact = true) =>
            (await client.GetFromJsonAsync<ValueResponse<ToolSetVersionResource>>(
                $"{toolPath}?selectable={selectable}{(exact ? "&" + ownerQuery : "")}"))!
                .Value.Select(value => value.Version).ToArray();

        async Task<string[]> FlowVersionsAsync(string selectable) =>
            (await client.GetFromJsonAsync<FlowVersionResponse[]>($"{flowPath}?{ownerQuery}&selectable={selectable}"))!
                .Select(value => value.Version).ToArray();
    }

    [TestMethod]
    public async Task ExactToolSetReadsPreserveScopeAndRejectAnUnrelatedWorkspace()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var sibling = ResourceScopeRef.Workspace(Guid.NewGuid());
        var siblingWorkspace = new Workspace(sibling.TargetId!.Value, context.TenantId, "toolset-isolation",
            "ToolSet isolation", WorkspaceStatus.Initializing, DateTimeOffset.UnixEpoch);
        await factory.Services.GetRequiredService<IIdentityStore>().AddWorkspaceAsync(siblingWorkspace, default);
        await factory.Services.GetRequiredService<IWorkspaceProvisioner>().ProvisionAsync(siblingWorkspace, default);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        Guid ownedUid;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var owned = await store.PutExactAsync(scope, ToolSet(scope, "exact-navigation", "1.0.0", []), null, true, default);
            ownedUid = owned.Value.Uid;
            _ = await store.PutExactAsync(sibling, ToolSet(sibling, "exact-navigation", "2.0.0", []), null, true, default);
            foreach (var target in new[] { scope, sibling })
            {
                _ = await store.PutExactAsync(target, new ToolProviderResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ToolResourceKinds.ToolProvider,
                    Metadata = new ResourceMetadata { Name = "exact-navigation-provider" },
                    ScopeRef = target,
                    Definition = new()
                    {
                        DisplayName = "Exact provider",
                        ProviderType = ToolProviderType.Mcp,
                        Mcp = new() { Internal = true }
                    }
                }, null, true, default);
                _ = await store.PutExactAsync(target, new ExtensionRegistrationResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ExtensionKinds.ExtensionRegistration,
                    Metadata = new ResourceMetadata { Name = "exact-navigation-extension" },
                    ScopeRef = target,
                    Definition = new() { DisplayName = "Exact extension", Endpoint = new("https://fixture.invalid/") }
                }, null, true, default);
            }
        }
        using var client = factory.CreateClient();
        SelectConsoleContext(client, scope);
        using var own = await client.GetAsync($"/api/toolsets/exact-navigation?scopeRef={Uri.EscapeDataString(scope.Value)}");
        Assert.AreEqual(HttpStatusCode.OK, own.StatusCode, await own.Content.ReadAsStringAsync());
        Assert.AreEqual(ownedUid, (await own.Content.ReadFromJsonAsync<ToolSetResource>())!.Uid);
        using var denied = await client.GetAsync($"/api/toolsets/exact-navigation?scopeRef={Uri.EscapeDataString(sibling.Value)}");
        Assert.IsTrue(denied.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        using var versions = await client.GetAsync($"/api/toolsets/exact-navigation/versions?scopeRef={Uri.EscapeDataString(sibling.Value)}");
        Assert.IsTrue(versions.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        foreach (var path in new[] { "/api/toolproviders/exact-navigation-provider", "/api/extensionregistrations/exact-navigation-extension" })
        {
            using var ownResource = await client.GetAsync($"{path}?scopeRef={Uri.EscapeDataString(scope.Value)}");
            Assert.AreEqual(HttpStatusCode.OK, ownResource.StatusCode, await ownResource.Content.ReadAsStringAsync());
            using var otherResource = await client.GetAsync($"{path}?scopeRef={Uri.EscapeDataString(sibling.Value)}");
            Assert.IsTrue(otherResource.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        }
    }

    [TestMethod]
    public async Task PublishedToolSetRoutesDeterministicallyAndDetectsAmbiguousAndStaleMembers()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        await SeedToolAsync(store, scopeRef, "documents.search", "search");
        await SeedToolAsync(store, scopeRef, "documents.query", "query");
        var service = factory.Services.GetRequiredService<ToolSetService>();
        var missing = await Assert.ThrowsAsync<ToolSetValidationException>(() => service.CreateAsync(
            ToolSet(scopeRef, "missing-member", "1.0.0", [Member("missing", "knowledge.read", "read")]), default));
        Assert.AreEqual("tool_set_member_not_found", missing.Code);

        using var client = factory.CreateClient();
        var definition = ToolSet(scopeRef, "documents", "1.0.0",
        [
            Member("documents.search", "knowledge.retrieve", "search"),
            Member("documents.query", "knowledge.retrieve", "query")
        ]).Definition;
        using var createdResponse = await client.PostAsJsonAsync("/api/toolsets",
            new Agentstration.Tools.Contracts.CreateToolSetRequest("documents", definition));
        Assert.AreEqual(HttpStatusCode.Created, createdResponse.StatusCode);
        var created = await createdResponse.Content.ReadFromJsonAsync<ToolSetResource>();
        Assert.IsNotNull(created);
        var published = await service.GetVersionAsync(default, "documents", "1.0.0", default);

        Assert.IsNotNull(published);
        Assert.AreEqual(created.Uid, published.Value.ToolSetUid);
        var ambiguous = await Assert.ThrowsAsync<ToolSetValidationException>(() =>
            service.ResolveRouteAsync(default, "documents", "1.0.0", "knowledge.retrieve", null, default));
        Assert.AreEqual("tool_route_ambiguous", ambiguous.Code);
        var selected = await service.ResolveRouteAsync(default, "documents", "1.0.0", "knowledge.retrieve", "search", default);
        Assert.AreEqual("documents.search", selected.Member.ToolName);
        Assert.AreEqual(scopeRef, selected.Member.ToolScopeRef);
        Assert.AreEqual("test-provider", selected.Member.ProviderName);
        Assert.AreEqual(scopeRef, selected.Member.ProviderScopeRef);
        Assert.AreNotEqual(Guid.Empty, selected.Member.ProviderUid);
        Assert.AreEqual(1L, selected.Member.ProviderGeneration);

        var current = await store.GetAsync<ToolResource>(new(ToolResourceKinds.Tool, "documents.search"), default);
        Assert.IsNotNull(current);
        await store.PutAsync(current.Value with { Generation = 2 }, current.ETag, false, default);
        var stale = await Assert.ThrowsAsync<ToolSetValidationException>(() =>
            service.ResolveRouteAsync(default, "documents", "1.0.0", "knowledge.retrieve", "search", default));
        Assert.AreEqual("tool_set_member_stale", stale.Code);
        var actions = (await factory.Services.GetRequiredService<ISecurityAuditStore>().ListLatestAsync(50, default))
            .Where(value => value.WorkspaceId == context.WorkspaceId)
            .Select(value => value.Action)
            .ToArray();
        CollectionAssert.IsSubsetOf(new[]
        {
            SecurityAuditActions.ToolSetCreated,
            SecurityAuditActions.ToolSetVersionPublished
        }, actions);
    }

    [TestMethod]
    public async Task AgentRevisionPinsSelectedToolSetMembersWithoutFuturePrivilegeExpansion()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        await SeedToolAsync(store, scopeRef, "docs.search", "search");
        await SeedToolAsync(store, scopeRef, "docs.read", "read");
        var sets = factory.Services.GetRequiredService<ToolSetService>();
        var v1 = await sets.CreateAsync(ToolSet(scopeRef, "docs", "1.0.0",
            [Member("docs.search", "knowledge.search", "search")]), default);
        var v1Version = await sets.GetVersionExactAsync(scopeRef, default, "docs", "1.0.0", default);
        Assert.IsNotNull(v1Version);
        var agents = factory.Services.GetRequiredService<AgentManagementService>();
        _ = await agents.PutAgentAsync(Agent("docs-agent", "1.0.0", ["docs.search"]), null, true, default);
        var spec = new AgentDeploymentSpec
        {
            Environment = "local",
            RuntimeProfileName = "maf-builtin",
            HostingMode = AgentHostingMode.InProcess
        };
        var revision = await agents.CreateRevisionAsync("docs-agent", spec, default);

        _ = await sets.PutAsync(default, "docs", v1.Value.Definition with
        {
            Version = "2.0.0",
            Members =
            [
                Member("docs.search", "knowledge.search", "search"),
                Member("docs.read", "knowledge.read", "read")
            ]
        }, v1.ETag, default);

        Assert.AreEqual("docs.search", revision.Value.Definition.EffectiveToolNames.Single());
        Assert.HasCount(1, revision.Value.Definition.ToolSetAssignments);
        var assignment = revision.Value.Definition.ToolSetAssignments.Single();
        Assert.AreEqual("1.0.0", assignment.Version);
        Assert.AreEqual(v1Version.Value.Uid, assignment.ToolSetUid);
        Assert.AreEqual(scopeRef, assignment.ToolSetScopeRef);
        Assert.AreEqual(v1Version.Value.Generation, assignment.ToolSetGeneration);
        Assert.AreEqual("docs.search", assignment.Members.Single());
        Assert.HasCount(1, revision.Value.Definition.ToolPins);
        var toolPin = revision.Value.Definition.ToolPins.Single();
        Assert.AreEqual("docs.search", toolPin.Name);
        Assert.AreEqual(scopeRef, toolPin.ScopeRef);
        Assert.AreNotEqual(Guid.Empty, toolPin.Uid);
        Assert.AreEqual(1L, toolPin.Generation);
        var inUse = await Assert.ThrowsAsync<ToolSetValidationException>(() =>
            sets.DeleteAsync(default, "docs", null, default));
        Assert.AreEqual("tool_set_in_use_by_agent", inUse.Code);

        AgentResource Agent(string name, string version, IReadOnlyList<string> members) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new ResourceMetadata { Name = name },
            Definition = new AgentProperties
            {
                DisplayName = "Docs agent",
                Instructions = "Use only assigned documentation tools.",
                ModelProfile = new ResourceReference("reasoning-default"),
                ToolSets = [new() { ToolSet = new ResourceReference("docs"), Version = version, Members = members }]
            }
        };
    }

    [TestMethod]
    public async Task ToolSetCannotReferenceAnotherWorkspace()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var service = factory.Services.GetRequiredService<ToolSetService>();
        var foreignScope = ResourceScopeRef.Workspace(Guid.NewGuid());

        var denied = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(
            ToolSet(foreignScope, "foreign", "1.0.0", [Member("missing", "knowledge.read", "read")]), default));
        StringAssert.Contains(denied.Message, "was not found");
    }

    private static ToolSetResource ToolSet(ResourceScopeRef scopeRef, string name, string version, IReadOnlyList<ToolSetMember> members) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolSet,
        Metadata = new ResourceMetadata
        {
            Name = name,
            Tags = new Dictionary<string, string> { ["agentstration.io/category"] = "knowledge-source" }
        },
        ScopeRef = scopeRef,
        Definition = new ToolSetProperties
        {
            DisplayName = name,
            Category = new ResourceReference("knowledge-source"),
            Version = version,
            Publish = true,
            Members = members
        }
    };

    private static ToolSetMember Member(string name, string capability, string route) => new()
    {
        Tool = new ResourceReference(name),
        Capability = capability,
        Route = route
    };

    private static async Task SeedToolAsync(IResourceStore store, ResourceScopeRef scopeRef, string name, string externalId)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var provider = await store.GetAsync<ToolProviderResource>(new(ToolResourceKinds.ToolProvider, "test-provider"), default);
        if (provider is null)
            _ = await store.PutExactAsync(scopeRef, new ToolProviderResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolProvider,
                Metadata = new ResourceMetadata { Name = "test-provider" },
                ScopeRef = scopeRef,
                Generation = 1,
                Definition = new ToolProviderProperties
                {
                    DisplayName = "Test provider",
                    ProviderType = ToolProviderType.Mcp,
                    Mcp = new McpToolProviderConfiguration { Internal = true }
                }
            }, null, true, default);
        _ = await store.PutExactAsync(scopeRef, new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            Metadata = new ResourceMetadata { Name = name },
            ScopeRef = scopeRef,
            Generation = 1,
            Definition = new ToolResourceProperties
            {
                DisplayName = name,
                Provider = new ResourceReference("test-provider", scopeRef),
                ExternalId = externalId,
                Discovery = new ToolDiscoveryState { Available = true, FirstSeenAt = now, LastSeenAt = now },
                Schema = new ToolSchema { Input = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }) }
            }
        }, null, true, default);
    }
}
