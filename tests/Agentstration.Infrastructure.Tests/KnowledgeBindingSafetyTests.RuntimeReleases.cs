using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.AspNetCore.DataProtection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeBindingSafetyTests
{
    [TestMethod]
    public async Task ForEachExcludesReviewedSnapshotQueriesFromCatalogAndAdmission()
    {
        var f = new Fixture();
        var caller = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var request = f.Context.PushInstance(caller);
        var release = await Releases(f).PublishAsync("1.0.0");
        var schema = JsonSerializer.SerializeToElement(new { type = "array", items = new { type = "object" } });
        var (address, stored, tools, offer) = await PublishSnapshotBindingAsync(f, release, schema);
        var query = offer.Operations.Single(item => item.Operation.Operation == "query");
        Assert.IsNotNull(query.Contract.Snapshot);
        var visible = new Mock<IResourceStore>(MockBehavior.Strict);
        visible.Setup(store => store.ListVisibleAsync<KnowledgeBindingResource>(Scope, KnowledgeKinds.Binding, 0,
            It.IsAny<int>(), default)).ReturnsAsync([stored]);
        tools.Invocations.Clear();
        var reader = new KnowledgeCollectionSourceReader(f.Bindings, tools.Object, null!, null!, null!, f.Access,
            visible.Object, null!, f.Context, null!);
        Assert.IsEmpty(await reader.ListAsync(Scope, default));

        var source = new FlowCollectionSource
        {
            Kind = reader.Kind,
            Resource = new(address.Name, Scope, Namespace),
            Output = query.UnitKey,
            Operation = query.Name,
            OutputRevision = offer.Digest
        };
        Assert.IsNull(await reader.ResolveAsync(source, Scope, Namespace, default));
        var run = new FlowRun
        {
            Id = "run",
            FlowId = new("read"),
            FlowVersion = "1.0.0",
            Scope = FlowRunScope.Instance(caller.PrincipalId),
            VerifiedOrigin = ExecutionOriginEvidence.User(caller.PrincipalId, "run", LogicalContextKind.FlowRun),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = f.Clock.GetUtcNow(),
            DefinitionSnapshot = new(Scope, new("read"), "1.0.0", null,
                new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused")), new Dictionary<string, string>(), f.Clock.GetUtcNow())
        };
        var denied = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            reader.AdmitAsync(new(run, "loop", source with { OutputRevision = null, Operation = null }, run.Input), default));
        Assert.AreEqual("knowledge_collection_offer_unavailable", denied.Code);
        tools.VerifyNoOtherCalls();
    }

    private static async Task<(ScopedResourceAddress Address, StoredResource<KnowledgeBindingResource> Binding,
        Mock<IKnowledgeUnitOperationTools> Tools, KnowledgeToolOfferPublication Offer)> PublishSnapshotBindingAsync(
        Fixture f, KnowledgeVersionResource first, JsonElement? queryOutput = null)
    {
        var provider = new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Scope,
            Kind = ToolResourceKinds.ToolProvider,
            Metadata = new() { Name = AgentstrationToolProvider.Name },
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new() { DisplayName = "Provider", ProviderType = ToolProviderType.Mcp, Mcp = new() { Internal = true } }
        };
        f.Resources.Add(provider);
        var contract = SeedSnapshotRelay(f, first, provider, discovery: false) with { OutputSchema = queryOutput };
        var listing = SeedSnapshotRelay(f, first, provider, discovery: true);
        var discovery = new StoreOperationRequirement(KnowledgeToolNames.ListSnapshots);
        var operation = new StoreOperationRequirement("query");
        var source = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Scope,
            Kind = DataSourceResourceKinds.DataSource,
            Uid = first.Components!.Single().SourceUid,
            Generation = 1,
            Metadata = new() { Name = "news" },
            Definition = new() { DisplayName = "News" }
        };
        f.Resources.Add(source);
        var unit = new KnowledgeUnitBinding(first.Units.Single().Uid, [operation, discovery],
            DataSource: new(new(Scope, Namespace, source.Kind, source.Name), source.Uid, source.Generation),
            PublishedQueryTool: new(contract.Source.Address.Name, Scope, Namespace))
        { PublishedDiscoveryTool = new(listing.Source.Address.Name, Scope, Namespace) };
        var exact = KnowledgeDefinitionService.Reference(first);
        var binding = await f.Bindings.CreateAsync(new("read", new(exact, Shared, [unit]), Scope), default);
        var address = new ScopedResourceAddress(Scope, Namespace, KnowledgeKinds.Binding, "read");
        // Seed the reviewed mapping. Admission still resolves the real relay, Query and immutable Knowledge releases.
        var tools = new Mock<IKnowledgeUnitOperationTools>(MockBehavior.Strict);
        tools.Setup(t => t.DescribeAsync(It.IsAny<KnowledgeBindingResource>(), unit, operation, default)).ReturnsAsync(contract);
        tools.Setup(t => t.DescribeAsync(It.IsAny<KnowledgeBindingResource>(), unit, discovery, default)).ReturnsAsync(listing);
        var offers = new KnowledgeToolOfferService(f.Bindings, tools.Object, f, f.Resources, f.Clock);
        var proposal = await offers.PreviewAsync(address, default);
        var offer = await offers.PublishAsync(address, new(proposal.Digest,
            [new(unit.UnitUid, operation), new(unit.UnitUid, discovery)]), binding.ETag, default);
        return (address, await f.Bindings.GetAsync(address, default), tools, offer);
    }

    [TestMethod]
    public async Task RuntimeAdmissionFollowsOrPinsOnOneInstanceAndReauthorizesTheExactReceiptAfterRetry()
    {
        var f = new Fixture();
        var caller = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var request = f.Context.PushInstance(caller);
        var releases = Releases(f);
        var first = await releases.PublishAsync("1.0.0");
        var (address, binding, tools, offer) = await PublishSnapshotBindingAsync(f, first);
        var unit = binding.Value.Definition.Units.Single();
        RuntimeExecutionAgentMaterial Revise(string name, bool pinned, string selected = "query")
        {
            var requirement = new RuntimeKnowledgeRequirement("support", true, new(address, binding.Value.Uid),
                ToolOfferDigest: offer.Digest, Operations: [new(unit.UnitUid, selected) { PinKnowledgeRelease = pinned }]);
            var agent = Guid.NewGuid();
            var revision = new AgentRevision
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = AgentResourceKinds.AgentRevision,
                ScopeRef = Scope,
                Metadata = new() { Name = AgentRevision.NameFor(name, 1, agent) },
                Uid = Guid.NewGuid(),
                AgentName = name,
                AgentVersion = 1,
                AgentUid = agent,
                DefinitionHash = name,
                CreatedAt = f.Clock.GetUtcNow(),
                ProvisioningState = ProvisioningState.Succeeded,
                Definition = new()
                {
                    AgentId = agent,
                    AgentKey = name,
                    DisplayName = name,
                    Description = "",
                    AgentVersion = 1,
                    EffectiveInstructions = "",
                    ModelProfileName = "model",
                    RuntimeProfileName = "runtime",
                    Handler = "prompt-agent",
                    EffectiveToolNames = [],
                    ContextProviderIds = [],
                    MiddlewareIds = [],
                    Capabilities = [],
                    DefinitionHash = name,
                    Knowledge = [requirement]
                }
            };
            f.Resources.Add(revision);
            return new(name, name, agent, name, 1, revision.Name, name, "prompt-agent", name, "", "", "model", Namespace, [])
            { AgentScopeRef = Scope, RevisionUid = revision.Uid, HasInformationBindings = true };
        }

        var follow = Revise("following", false);
        var pin = Revise("pinned", true);
        var discover = Revise("discovery", false, KnowledgeToolNames.ListSnapshots);
        var states = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        var receipts = new Dictionary<string, RuntimeExecutionState>();
        states.Setup(s => s.GetExactAsync(Scope, It.IsAny<string>(), "knowledge-admission", It.IsAny<string>(), default))
            .Returns((ResourceScopeRef _, string _, string _, string id, CancellationToken _) => Task.FromResult(receipts.GetValueOrDefault(id)));
        states.Setup(s => s.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), default))
            .ReturnsAsync((RuntimeExecutionState state, CancellationToken _) => receipts.TryAdd(state.StateId, state));
        var protector = new RuntimeDeferredPayloadProtector(new EphemeralDataProtectionProvider());
        var agents = new AgentManagementService(f.Resources, null!, null!, null!, null!, null!, null!, f.Access,
            null!, f, f.Context, f.Context, f.Clock, [], null!, null!, null!);
        var authorization = Mock.Of<IAuthorizationService>();
        var queries = new DataSourceQueryService(f.Resources, f, f.Access, null!, f.Context, f.Context, authorization,
            null!, f.Clock, null!, null!, snapshots: new PublishedSnapshotGateway(f.Definitions, null!, f.Context, f.Clock));
        var relays = new DataSourceQueryToolService(queries, new(f.Resources, null!, f.Clock), null!, null!, f.Resources,
            f.Context, f.Context, authorization, null!, null!);
        var assignments = new Dictionary<string, RuntimeWorkerAssignment>();
        async Task<string?> Admit(RuntimeExecutionAgentMaterial agent, string run, string selected = "query")
        {
            // Recreate the admission service. Only the protected receipt and retained resources survive this boundary.
            var runtime = new RuntimeKnowledgeAdmission(agents, f.Instances, f.Bindings, null!, tools.Object, f.Allocations,
                f.Installation, states.Object, protector, f.Clock, f.Planning, new(f.Profiles, f.Stores, f.Access, null!),
                null!, f.Retirement, null!, f.Resources, f.Context, f.Access, f.Definitions, relays, null!);
            if (!assignments.TryGetValue(run, out var assignment))
                assignments[run] = assignment = new()
                {
                    ScopeRef = Scope,
                    WorkspaceId = new(caller.WorkspaceId),
                    Id = new(Guid.NewGuid()),
                    TargetRunId = run,
                    RuntimeCapability = "agent",
                    RuntimeCapabilityVersion = "1",
                    ExecutionMaterialVersion = RuntimeDeferredToolProtocol.MaterialVersion,
                    ExecutionMaterialId = run,
                    ExecutionMaterialDigest = run,
                    CreatedAt = f.Clock.GetUtcNow(),
                    UpdatedAt = f.Clock.GetUtcNow()
                };
            var admitted = await runtime.ResolveAsync(assignment, run, Scope, agent,
                ExecutionOriginEvidence.User(caller.PrincipalId, run, LogicalContextKind.FlowRun), default);
            var tool = admitted.Tools.Single();
            Assert.AreEqual("support_articles_" + selected, tool.Name);
            Assert.AreEqual(selected, tool.KnowledgeDataSource?.Operation);
            Assert.AreEqual(unit.DataSource!.Uid, tool.KnowledgeDataSource?.Uid);
            if (tool.KnowledgeDataSource?.SnapshotRelease == "1.0.0")
                Assert.AreEqual(first.Digest, tool.KnowledgeDataSource.ReviewedDigest);
            return tool.KnowledgeDataSource?.SnapshotRelease;
        }

        Assert.AreEqual("1.0.0", await Admit(follow, "before"));
        Assert.AreEqual("1.0.0", await Admit(discover, "listing", KnowledgeToolNames.ListSnapshots));
        await releases.PublishAsync("1.10.0", sort: true);
        await releases.PublishAsync("1.2.0", sort: true);
        await releases.PublishAsync("2.0.0", fieldType: "integer");
        Assert.AreEqual("1.10.0", await Admit(follow, "after"));
        Assert.AreEqual("1.0.0", await Admit(pin, "fixed"));
        Assert.AreEqual("1.0.0", await Admit(follow, "before"));
        Assert.AreEqual("1.0.0", await Admit(discover, "listing", KnowledgeToolNames.ListSnapshots));
        Assert.HasCount(4, receipts);
        // Keep the Tool, provider, Query, publication, source and read grant. Revoke only discovery on the binding.
        var reviewed = await f.Bindings.GetAsync(address, default);
        var readOnly = unit with { Operations = [new("query")], PublishedDiscoveryTool = null };
        await f.Bindings.UpdateAsync(address, reviewed.Value.Definition with { Units = [readOnly] }, reviewed.ETag, default);
        var revoked = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            Admit(discover, "listing", KnowledgeToolNames.ListSnapshots));
        Assert.AreEqual("knowledge_tool_changed", revoked.Code);
        Assert.AreEqual("1.0.0", await Admit(follow, "before"));
        Assert.HasCount(4, receipts);
        var instance = (await f.Resources.ListExactAsync<KnowledgeInstanceResource>(Scope, KnowledgeKinds.Instance, 0, 2, default)).Single();
        Assert.AreEqual(KnowledgeDefinitionService.Reference(first), instance.Value.Configuration.Version);
        var current = await f.Definitions.GetAsync(ReleaseAddress, default);
        await f.Definitions.SetMajorStateAsync(ReleaseAddress, 1, KnowledgeMajorState.Retired, current.ETag, default);
        var denied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => Admit(follow, "before"));
        Assert.AreEqual("knowledge_version_unavailable", denied.Code);
        Assert.HasCount(4, receipts);
    }

    private static KnowledgeUnitToolContract SeedSnapshotRelay(Fixture f, KnowledgeVersionResource release,
        ToolProviderResource provider, bool discovery)
    {
        var operation = release.Manifest!.Operations.Single();
        var tool = operation.Tools.Single(item => item.Discovery == discovery);
        var offer = new DataSourceSnapshotTool(tool.Name, tool.Version, release.Version, operation.Members, tool.Current, tool.Exact)
        { Discovery = discovery };
        var query = new DataSourceQueryReference
        {
            Query = new(operation.Query, Scope, Namespace),
            QueryUid = release.Components!.Single().QueryUid,
            Version = operation.QueryVersion
        };
        static LiteralToolArgumentBinding Literal<T>(string path, T value) =>
            new() { Path = path, Value = JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web) };
        var relay = new ToolDefinitionVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Scope,
            Kind = ToolResourceKinds.ToolDefinitionVersion,
            Metadata = new() { Name = ToolDefinitionService.VersionName(tool.Name, tool.Version) },
            Uid = Guid.NewGuid(),
            DefinitionName = tool.Name,
            DefinitionUid = Guid.NewGuid(),
            PublishedAt = f.Clock.GetUtcNow(),
            Definition = new RelayToolDefinitionProperties
            {
                DisplayName = tool.Name,
                Version = tool.Version,
                Publish = true,
                Target = new() { Name = "datasource.queries.execute-snapshot", ScopeRef = Scope, Uid = Guid.NewGuid(), Generation = 1 },
                Bindings = [Literal("/offer", offer), Literal("/query", query), Literal("/contract", operation.ContractDigest)]
            }
        };
        var published = new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Scope,
            Kind = ToolResourceKinds.Tool,
            Generation = 1,
            Metadata = new() { Name = AgentstrationToolProvider.ToolResourceName(relay.Name) },
            Uid = Guid.NewGuid(),
            Definition = new()
            {
                DisplayName = tool.Name,
                ExternalId = relay.Name,
                Provider = new(provider.Name, Scope, Namespace),
                Metadata = new Dictionary<string, JsonElement> { ["agentstration.toolPublicationUid"] = JsonSerializer.SerializeToElement(relay.Uid) }
            }
        };
        f.Resources.Add(relay);
        f.Resources.Add(relay.ToDefinition() with { Metadata = new() { Name = tool.Name } });
        f.Resources.Add(published);
        return KnowledgeUnitOperationTools.Contract(published, provider, tool.ContractDigest, JsonSerializer.SerializeToElement(new { }), null, null)
            with
        { Snapshot = offer };
    }
}
