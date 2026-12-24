using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Api.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class KnowledgeApiTests
{
    [TestMethod]
    public async Task IsolatedLaunchesConvergeAndCanBorrowTheSameCommonStore()
    {
        using var client = host.CreateClient();
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var profile = await CreateProfileAsync(client);
        using var common = await client.PostAsJsonAsync("/api/stores/bindings",
            new ManualStoreBindingRequest(Guid.NewGuid(), "Common documentation", Profile: profile, ScopeRef: ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.OK, common.StatusCode, await common.Content.ReadAsStringAsync());
        var borrowed = (await common.Content.ReadFromJsonAsync<StoreResource>())!;
        var read = new StoreOperationRequirement("read_text", "asc.content/1", "1.0.0");
        var definition = new KnowledgeDefinition("Projects",
        [
            new("documentation", "Common documentation", true, new([read])),
            new("observations", "Observations specific to the launch", true, new([], InitiatorIsolationMode.PerInitiatorRun)),
            new("optional", "Optional material", false, new([]))
        ]);
        using var created = await client.PostAsJsonAsync("/api/knowledge",
            new CreateKnowledgeRequest("project", definition, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        using var publish = new HttpRequestMessage(HttpMethod.Post, "/api/knowledge/project/versions/1.0.0?scopeRef=%2Finstance");
        publish.Headers.IfMatch.Add(created.Headers.ETag!);
        using var published = await client.SendAsync(publish);
        Assert.AreEqual(HttpStatusCode.Created, published.StatusCode, await published.Content.ReadAsStringAsync());
        var version = (await published.Content.ReadFromJsonAsync<KnowledgeVersionResource>())!;
        var shared = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
        var eachRun = shared with { Isolation = InitiatorIsolationMode.PerInitiatorRun };
        var commonReference = new BorrowedStoreReference(Exact(borrowed), borrowed.Uid);
        var binding = new KnowledgeBindingDefinition(KnowledgeDefinitionService.Reference(version), eachRun,
        [
            new(version.Units[0].Uid, [], ExistingStore: commonReference, StorePolicy: shared),
            new(version.Units[1].Uid, [], StoreProfile: profile, StorePolicy: eachRun)
        ]);
        using var invalid = await client.PostAsJsonAsync("/api/knowledge-bindings", new CreateKnowledgeBindingRequest("invalid-project",
            binding with { Policy = shared }, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var bind = await client.PostAsJsonAsync("/api/knowledge-bindings", new CreateKnowledgeBindingRequest("project-local",
            binding, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, bind.StatusCode, await bind.Content.ReadAsStringAsync());

        using var missing = await LaunchAsync(client, null);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        var concurrent = await Task.WhenAll(LaunchAsync(client, "launch-one"), LaunchAsync(client, "launch-one"));
        var concurrentViews = new List<KnowledgeInstanceView>();
        foreach (var response in concurrent)
        {
            using (response)
            {
                Assert.IsTrue(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
                concurrentViews.Add((await response.Content.ReadFromJsonAsync<KnowledgeInstanceView>())!);
            }
        }
        var first = await ResolveReadyAsync(client, "launch-one");
        var second = await ResolveReadyAsync(client, "launch-two");
        Assert.IsTrue(concurrentViews.All(instance => instance.Uid == first.Uid));
        Assert.AreNotEqual(first.Uid, second.Uid);
        Assert.AreEqual(commonReference, first.Units[0].Store);
        Assert.AreEqual(commonReference, second.Units[0].Store);
        Assert.AreNotEqual(first.Units[1].Store?.Uid, second.Units[1].Store?.Uid);
        Assert.AreEqual(KnowledgeUnitReadiness.Unbound, first.Units[2].TargetKind);
        Assert.AreEqual(KnowledgeDefinitionService.Reference(version), second.Version);

        using var update = new HttpRequestMessage(HttpMethod.Put, "/api/knowledge-bindings/project-local?scopeRef=%2Finstance")
        { Content = JsonContent.Create(binding) };
        update.Headers.IfMatch.Add(bind.Headers.ETag!);
        using var unchanged = await client.SendAsync(update);
        Assert.AreEqual(HttpStatusCode.OK, unchanged.StatusCode);
        Assert.AreEqual(bind.Headers.ETag, unchanged.Headers.ETag);
        Assert.AreEqual(first.Uid, (await ResolveReadyAsync(client, "launch-one")).Uid);

        using var revise = new HttpRequestMessage(HttpMethod.Put, "/api/knowledge-bindings/project-local?scopeRef=%2Finstance")
        { Content = JsonContent.Create(binding with { Units = [binding.Units[0] with { Operations = [read] }, binding.Units[1]] }) };
        revise.Headers.IfMatch.Add(unchanged.Headers.ETag!);
        using var revised = await client.SendAsync(revise);
        Assert.AreEqual(HttpStatusCode.OK, revised.StatusCode);
        using var needsAdoption = await LaunchAsync(client, "launch-one");
        Assert.AreEqual(HttpStatusCode.Conflict, needsAdoption.StatusCode);

        var instanceAddress = $"/api/knowledge-bindings/project-local/instances/{first.Address.Name}?scopeRef=%2Finstance";
        using var selected = await client.GetAsync(instanceAddress);
        Assert.AreEqual(HttpStatusCode.OK, selected.StatusCode);
        using var adoption = new HttpRequestMessage(HttpMethod.Post,
            $"/api/knowledge-bindings/project-local/instances/{first.Address.Name}/adoption?scopeRef=%2Finstance");
        adoption.Headers.IfMatch.Add(selected.Headers.ETag!);
        using var adopted = await client.SendAsync(adoption);
        Assert.AreEqual(HttpStatusCode.OK, adopted.StatusCode);
        Assert.AreEqual(first.Uid, (await adopted.Content.ReadFromJsonAsync<KnowledgeInstanceView>())!.Uid);
        Assert.AreEqual(first.Uid, (await ResolveReadyAsync(client, "launch-one")).Uid);

        var retirement = $"/api/stores/{borrowed.Name}/retirement?scopeRef=%2Finstance";
        var preview = await client.GetFromJsonAsync<StoreRetirementPreview>(retirement);
        Assert.AreEqual(2, preview!.ActiveReferences);
        Assert.IsFalse(preview.CanRetire);
    }

    private static async Task<KnowledgeInstanceView> ResolveReadyAsync(HttpClient client, string launch)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var response = await LaunchAsync(client, launch);
            if (response.StatusCode == HttpStatusCode.OK)
                return (await response.Content.ReadFromJsonAsync<KnowledgeInstanceView>())!;
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        throw new AssertFailedException("The Store allocation did not become ready.");
    }

    private static async Task<HttpResponseMessage> LaunchAsync(HttpClient client, string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/knowledge-bindings/project-local/instances?scopeRef=%2Finstance");
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("docs/")]
    public async Task ApprovedLocalStoreReadsUseOnlyTheirAdmittedTarget(string prefix)
    {
        await using var application = Factory();
        using var client = application.CreateClient();
        var (store, profile, _, bindingUid, offer, readOffer) = await ApproveLocalReadsAsync(client, prefix);
        var services = application.Services;
        var actor = await GetBootstrapContextAsync(application);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
        var context = StoreToolContext(offer, bindingUid, store, profile, JsonSerializer.SerializeToElement(new { }));
        var invoker = services.GetRequiredService<IRuntimeBoundToolInvoker>();
        var deadline = services.GetRequiredService<TimeProvider>().GetUtcNow().AddSeconds(30);
        var target = new StorageContentRequest(store.Definition.Storage, new(ResourceScopeRef.Instance, store.Address), new(Prefix: prefix, Write: true))
        { ManagedStore = new(Exact(store), store.Uid) };
        await services.GetRequiredService<IStorageContentGateway>().WriteAsync(target,
            new("fixture-write", deadline, prefix + "notes.txt", Convert.ToBase64String("Fixture documentation"u8)));
        var result = await invoker.InvokeAsync(context, deadline, default);
        Assert.AreEqual(prefix + "notes.txt", result.GetProperty("objects").EnumerateArray().Single().GetProperty("key").GetString());
        var readCall = StoreToolContext(readOffer, bindingUid, store, profile,
            JsonSerializer.SerializeToElement(new { key = prefix + "notes.txt" }));
        var text = await invoker.InvokeAsync(readCall, deadline, default);
        Assert.AreEqual("Fixture documentation", text.GetProperty("text").GetString());
        if (prefix.Length != 0)
        {
            await services.GetRequiredService<IStorageContentGateway>().WriteAsync(target,
                new("fixture-page", deadline, prefix + "second.txt", Convert.ToBase64String("Second"u8)));
            var first = await invoker.InvokeAsync(context with { Arguments = JsonSerializer.SerializeToElement(new { prefix, limit = 1 }) }, deadline, default);
            var cursor = first.GetProperty("cursor").GetString();
            var next = await invoker.InvokeAsync(context with { Arguments = JsonSerializer.SerializeToElement(new { prefix, limit = 1, cursor }) }, deadline, default);
            Assert.AreEqual(prefix + "second.txt", next.GetProperty("objects")[0].GetProperty("key").GetString());
            var invalid = await Assert.ThrowsExactlyAsync<StorageException>(() => invoker.InvokeAsync(
                readCall with { Arguments = JsonSerializer.SerializeToElement(new { key = "private/notes.txt" }) }, deadline, default));
            Assert.AreEqual("storage_content_forbidden", invalid.Code);
        }
        var otherPartition = new RuntimeBoundResourceReference(Exact(store), Guid.NewGuid());
        var denied = await Assert.ThrowsExactlyAsync<ToolResolutionException>(() => invoker.ValidateAsync(
            context with
            {
                BoundExposure = context.BoundExposure! with
                {
                    Resources = new Dictionary<string, RuntimeBoundResourceReference> { ["target"] = otherPartition }
                }
            }, default));
        Assert.AreEqual("store_tool_target_unavailable", denied.Code);
    }

    [TestMethod]
    public async Task WorkspaceUsesTheApprovedInstanceToolAndCannotFallBackToItsLocalCopyAfterRevocation()
    {
        await using var application = Factory();
        using var client = application.CreateClient();
        var (store, profile, version, bindingUid, offer, _) = await ApproveLocalReadsAsync(client, "");
        var services = application.Services;
        var actor = await GetBootstrapContextAsync(application);
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        using var owner = scopes.PushInstance(actor);
        var resources = services.GetRequiredService<IResourceStore>();
        var resource = (await resources.GetExactAsync<StoreProfileVersionResource>(profile.Address, default))!.Value;
        var storage = (await resources.GetExactAsync<StorageResource>(store.Definition.Storage.Storage, default))!.Value;
        var source = offer.Contract.Source;
        var workspace = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var local = (await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types"))!.Value
            .Single(type => type.Name == StoragePlatformResourceProvisioner.LocalTypeName);
        var grants = new (Guid Uid, string Kind)[]
        {
            (local.Uid, local.Kind), (store.Uid, store.Kind), (storage.Uid, storage.Kind),
            (resource.DefinitionUid, resource.Definition.Kind), (resource.Uid, resource.Kind),
            (bindingUid, KnowledgeKinds.Binding), (version.KnowledgeUid, KnowledgeKinds.Knowledge), (version.Uid, version.Kind),
            (source.Uid, source.Address.Kind), (source.ProviderUid, source.Provider.Kind)
        };
        // Keep discovery so an unauthorized call must fail the exact Use check.
        using var revoke = new HttpRequestMessage(HttpMethod.Put, $"/api/resource-access-policies/{source.Uid:D}")
        {
            Content = JsonContent.Create(new ResourceAccessPolicy(
                new(source.Uid, source.Address.ScopeRef, source.Address.Namespace, source.Address.Kind),
                [new(workspace, [ResourceAccessAction.Discover])]))
        };
        foreach (var (uid, kind) in grants)
        {
            var grant = new ResourceAccessPolicy(new(uid, ResourceScopeRef.Instance, ResourceNamespace.Default, kind),
                [new(workspace, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]);
            using var approval = await client.PutAsJsonAsync($"/api/resource-access-policies/{uid:D}", grant);
            Assert.AreEqual(HttpStatusCode.OK, approval.StatusCode, await approval.Content.ReadAsStringAsync());
            if (uid == source.Uid) revoke.Headers.IfMatch.Add(approval.Headers.ETag!);
        }
        var context = StoreToolContext(offer, bindingUid, store, profile, JsonSerializer.SerializeToElement(new { }));
        var invoker = services.GetRequiredService<IRuntimeBoundToolInvoker>();
        await invoker.ValidateAsync(context, default);
        var inherited = context with
        {
            ScopeRef = workspace,
            BoundConsumerScope = workspace,
            BoundExposure = context.BoundExposure! with { Scope = workspace }
        };
        using (scopes.Push(actor))
        {
            var copy = await resources.GetExactAsync<ToolResource>(
                new(workspace, source.Address.Namespace, source.Address.Kind, source.Address.Name), default);
            Assert.IsNotNull(copy);
            Assert.AreNotEqual(source.Uid, copy.Value.Uid);
            await invoker.ValidateAsync(inherited, default);
            var result = await invoker.InvokeAsync(inherited, services.GetRequiredService<TimeProvider>().GetUtcNow().AddSeconds(30), default);
            Assert.AreEqual(0, result.GetProperty("objects").GetArrayLength());
        }
        using var revoked = await client.SendAsync(revoke);
        Assert.AreEqual(HttpStatusCode.OK, revoked.StatusCode, await revoked.Content.ReadAsStringAsync());
        using var consumer = scopes.Push(actor);
        var failure = await Assert.ThrowsExactlyAsync<ToolResolutionException>(() => invoker.ValidateAsync(inherited, default));
        Assert.AreEqual("store_tool_access_denied", failure.Code);
    }

    [TestMethod]
    public async Task PublishedAliasesOfTheSameStoreToolReadTheirOwnTargetWithIdenticalArguments()
    {
        await using var application = Factory();
        using var client = application.CreateClient();
        var (first, profile, version, firstBinding, _, firstOffer) = await ApproveLocalReadsAsync(client, "");
        var scope = ResourceScopeRef.Instance;
        using var created = await client.PostAsJsonAsync("/api/stores/bindings",
            new ManualStoreBindingRequest(Guid.NewGuid(), "Other documentation", Profile: profile, ScopeRef: scope));
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode, await created.Content.ReadAsStringAsync());
        var second = (await created.Content.ReadFromJsonAsync<StoreResource>())!;
        var unit = version.Units.Single();
        var operation = firstOffer.Operation;
        var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
        var definition = new KnowledgeBindingDefinition(KnowledgeDefinitionService.Reference(version), policy,
            [new(unit.Uid, [operation], ExistingStore: new(Exact(second), second.Uid), StorePolicy: policy)]);
        using var bound = await client.PostAsJsonAsync("/api/knowledge-bindings", new CreateKnowledgeBindingRequest("other-notes", definition, scope));
        Assert.AreEqual(HttpStatusCode.Created, bound.StatusCode, await bound.Content.ReadAsStringAsync());
        const string review = "/api/knowledge-bindings/other-notes/tool-offers";
        const string scopeQuery = "?scopeRef=%2Finstance";
        var proposal = (await client.GetFromJsonAsync<KnowledgeToolOfferProposal>(review + "/preview" + scopeQuery))!;
        using var publish = new HttpRequestMessage(HttpMethod.Post, review + scopeQuery)
        {
            Content = JsonContent.Create(new KnowledgeToolOfferReview(proposal.Digest, [new(unit.Uid, operation, "read_other")]))
        };
        publish.Headers.IfMatch.Add(bound.Headers.ETag!);
        using var approved = await client.SendAsync(publish);
        Assert.AreEqual(HttpStatusCode.OK, approved.StatusCode, await approved.Content.ReadAsStringAsync());
        var secondOffer = (await approved.Content.ReadFromJsonAsync<KnowledgeToolOfferPublication>())!.Operations.Single();
        var firstLocal = (await client.GetFromJsonAsync<KnowledgeBindingResource>("/api/knowledge-bindings/bound-list" + scopeQuery))!;
        var secondLocal = (await client.GetFromJsonAsync<KnowledgeBindingResource>("/api/knowledge-bindings/other-notes" + scopeQuery))!;
        Assert.AreEqual(firstLocal.Definition.Version, secondLocal.Definition.Version);
        Assert.AreNotEqual(firstLocal.Uid, secondLocal.Uid);
        CollectionAssert.AreEquivalent(new[] { "list", "read_text" },
            firstLocal.ToolOfferPublications.Single().Operations.Select(item => item.Operation.Operation).ToArray());
        Assert.AreEqual(operation, secondLocal.ToolOfferPublications.Single().Operations.Single().Operation);
        var firstInstance = await ResolveAsync("bound-list");
        var secondInstance = await ResolveAsync("other-notes");
        Assert.AreNotEqual(firstInstance.Uid, secondInstance.Uid);
        Assert.AreEqual(firstInstance.Version, secondInstance.Version);
        Assert.AreEqual(first.Uid, firstInstance.Units.Single().Store?.Uid);
        Assert.AreEqual(second.Uid, secondInstance.Units.Single().Store?.Uid);
        Assert.AreNotEqual(firstOffer.Name, secondOffer.Name);
        Assert.AreEqual(firstOffer.Contract.Source.Uid, secondOffer.Contract.Source.Uid);
        Assert.IsTrue(JsonElement.DeepEquals(firstOffer.Contract.CallerSchema, secondOffer.Contract.CallerSchema));

        var services = application.Services;
        var actor = await GetBootstrapContextAsync(application);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
        var deadline = services.GetRequiredService<TimeProvider>().GetUtcNow().AddSeconds(30);
        var invoker = services.GetRequiredService<IRuntimeBoundToolInvoker>();
        var documents = services.GetRequiredService<IStorageContentGateway>();
        var arguments = JsonSerializer.SerializeToElement(new { key = "notes.txt" });
        await CheckReadAsync(first, firstOffer, firstBinding, "First notes");
        await CheckReadAsync(second, secondOffer, proposal.BindingUid, "Other notes");

        async Task<KnowledgeInstanceView> ResolveAsync(string name)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/knowledge-bindings/{name}/instances" + scopeQuery);
            request.Headers.Add("Idempotency-Key", "notes-session");
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<KnowledgeInstanceView>())!;
        }

        async Task CheckReadAsync(StoreResource store, KnowledgeUnitToolOffer offer, Guid binding, string text)
        {
            var target = new StorageContentRequest(store.Definition.Storage, new(scope, store.Address), new(Write: true))
            { ManagedStore = new(Exact(store), store.Uid) };
            await documents.WriteAsync(target, new("write", deadline, "notes.txt",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text))));
            var result = await invoker.InvokeAsync(StoreToolContext(offer, binding, store, profile, arguments), deadline, default);
            Assert.AreEqual(text, result.GetProperty("text").GetString());
        }
    }

    [TestMethod]
    public async Task AgentsSelectingDifferentOperationsFromTheSameKnowledgeSeeOnlyTheirOwnSelection()
    {
        await using var application = Factory();
        using var client = application.CreateClient();
        var (_, _, _, bindingUid, list, read) = await ApproveLocalReadsAsync(client, "");
        const string bindingPath = "/api/knowledge-bindings/bound-list?scopeRef=%2Finstance";
        using var snapshot = await client.GetAsync(bindingPath);
        var binding = (await snapshot.Content.ReadFromJsonAsync<KnowledgeBindingResource>())!;
        Assert.AreEqual(bindingUid, binding.Uid);
        var publication = binding.ToolOfferPublications.Single();
        var reference = new RuntimeBoundResourceReference(Exact(binding), binding.Uid);
        const string review = "/api/knowledge-bindings/bound-list/tool-offers";
        var proposal = (await client.GetFromJsonAsync<KnowledgeToolOfferProposal>(review + "/preview?scopeRef=%2Finstance"))!;
        await RefuseAsync(new("stale", [new(list.UnitUid, list.Operation)]), HttpStatusCode.Conflict);
        await RefuseAsync(new(proposal.Digest, [new(list.UnitUid, list.Operation, "docs"), new(read.UnitUid, read.Operation, "docs")]));
        await RefuseAsync(new(proposal.Digest, [new(list.UnitUid, new("store.delete", "asc.store/1", "1.0.0"), "read")]));
        await RefuseAsync(new(proposal.Digest, [new(Guid.NewGuid(), read.Operation)]));
        using var after = await client.GetAsync(bindingPath);
        Assert.AreEqual(snapshot.Headers.ETag, after.Headers.ETag);
        Assert.AreEqual(publication.Digest, (await after.Content.ReadFromJsonAsync<KnowledgeBindingResource>())!.ActiveToolOffer);
        await VerifySelectionAsync("cataloguer", list);
        await VerifySelectionAsync("reader", read);

        async Task RefuseAsync(KnowledgeToolOfferReview choice, HttpStatusCode expected = HttpStatusCode.UnprocessableEntity)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, review + "?scopeRef=%2Finstance")
            { Content = JsonContent.Create(choice) };
            request.Headers.IfMatch.Add(snapshot.Headers.ETag!);
            using var rejected = await client.SendAsync(request);
            Assert.AreEqual(expected, rejected.StatusCode, await rejected.Content.ReadAsStringAsync());
        }

        async Task VerifySelectionAsync(string agentName, KnowledgeUnitToolOffer operation)
        {
            var requirement = new RuntimeKnowledgeRequirement("project", true, reference, ToolOfferDigest: publication.Digest,
                Operations: [new(operation.UnitUid, operation.Name)]);
            var draft = new AgentResourceRequest
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = AgentResourceKinds.Agent,
                Metadata = new() { Name = agentName },
                Definition = new()
                {
                    DisplayName = agentName,
                    Instructions = "Use the selected operation.",
                    ModelProfile = new("test"),
                    Knowledge = [requirement]
                }
            };
            using var response = await client.PostAsJsonAsync("/api/agents/knowledge-preview?scopeRef=%2Finstance", draft);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var preview = (await response.Content.ReadFromJsonAsync<AgentKnowledgePreview>())!;
            Assert.AreEqual($"project_docs_{operation.Name}", preview.KnowledgeTools.Single().Name);
        }
    }

    private static async Task<(StoreResource Store, StoreProfileVersionReference Profile, KnowledgeVersionResource Version,
        Guid BindingUid, KnowledgeUnitToolOffer List, KnowledgeUnitToolOffer Read)> ApproveLocalReadsAsync(HttpClient client, string prefix)
    {
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var profile = await CreateProfileAsync(client, prefix);
        using var createStore = await client.PostAsJsonAsync("/api/stores/bindings",
            new ManualStoreBindingRequest(Guid.NewGuid(), "Bound documentation", Profile: profile, ScopeRef: ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.OK, createStore.StatusCode, await createStore.Content.ReadAsStringAsync());
        var store = (await createStore.Content.ReadFromJsonAsync<StoreResource>())!;
        var list = new StoreOperationRequirement("list", "asc.content/1", "1.0.0");
        var read = new StoreOperationRequirement("read_text", "asc.content/1", "1.0.0");
        var write = new StoreOperationRequirement("write_text", "asc.content/1", "1.0.0");
        var definition = new KnowledgeDefinition("Documentation", [new("docs", "Documentation", true, new([list, read, write]))]);
        using var created = await client.PostAsJsonAsync("/api/knowledge",
            new CreateKnowledgeRequest("bound-list", definition, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        using var published = await PublishAsync(client, "bound-list", "1.0.0", created.Headers.ETag!.ToString());
        Assert.AreEqual(HttpStatusCode.Created, published.StatusCode, await published.Content.ReadAsStringAsync());
        var version = (await published.Content.ReadFromJsonAsync<KnowledgeVersionResource>())!;
        var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
        var unit = version.Units.Single();
        var binding = new KnowledgeBindingDefinition(KnowledgeDefinitionService.Reference(version), policy,
            [new(unit.Uid, [list, read, write], ExistingStore: new(Exact(store), store.Uid), StorePolicy: policy)]);
        using var bound = await client.PostAsJsonAsync("/api/knowledge-bindings",
            new CreateKnowledgeBindingRequest("bound-list", binding, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, bound.StatusCode, await bound.Content.ReadAsStringAsync());
        const string review = "/api/knowledge-bindings/bound-list/tool-offers";
        const string scopeQuery = "?scopeRef=%2Finstance";
        var proposal = (await client.GetFromJsonAsync<KnowledgeToolOfferProposal>(review + "/preview" + scopeQuery))!;
        CollectionAssert.AreEqual(new[] { list, read }, proposal.Operations.Select(operation => operation.Operation).ToArray());
        CollectionAssert.AreEqual(new[] { "docs/write_text" }, proposal.Unavailable.ToArray());
        using var confirm = new HttpRequestMessage(HttpMethod.Post, review + scopeQuery)
        {
            Content = JsonContent.Create(new KnowledgeToolOfferReview(proposal.Digest, [new(unit.Uid, list), new(unit.Uid, read)]))
        };
        confirm.Headers.IfMatch.Add(bound.Headers.ETag!);
        using var approval = await client.SendAsync(confirm);
        Assert.AreEqual(HttpStatusCode.OK, approval.StatusCode, await approval.Content.ReadAsStringAsync());
        var offers = (await approval.Content.ReadFromJsonAsync<KnowledgeToolOfferPublication>())!.Operations;
        var offer = offers.Single(item => item.Operation == list);
        Assert.IsFalse(offer.Contract.CallerSchema.GetProperty("properties").TryGetProperty("storeUid", out _));
        return (store, profile, version, proposal.BindingUid, offer, offers.Single(item => item.Operation == read));
    }

    private static ToolExecutionContext StoreToolContext(KnowledgeUnitToolOffer offer, Guid bindingUid, StoreResource store,
        StoreProfileVersionReference profile, JsonElement arguments)
    {
        var scope = store.ScopeRef!.Value;
        var source = offer.Contract.Source;
        var exposure = new RuntimeBoundToolExposure(StoreResourceKinds.Store, scope, "run", "invocation", "agent", bindingUid,
            offer.Name, offer.Operation.Operation, offer.Operation.Profile, offer.Operation.ProfileVersion, offer.Contract.MappingDigest,
            new(profile.Address, profile.Uid, profile.Digest),
            new Dictionary<string, RuntimeBoundResourceReference> { ["target"] = new(Exact(store), store.Uid) });
        return new()
        {
            ScopeRef = scope,
            RunId = exposure.RunId,
            InvocationId = exposure.InvocationId,
            BoundInvocationId = exposure.InvocationId,
            BoundParticipantId = exposure.ParticipantId,
            BoundExposure = exposure,
            ToolId = source.Address.Name,
            ToolName = offer.Name,
            ToolCallId = "call",
            ToolScopeRef = source.Address.ScopeRef,
            ToolNamespace = source.Address.Namespace,
            ToolUid = source.Uid,
            ToolGeneration = source.Generation,
            ToolProviderId = source.Provider.Name,
            ToolProviderScopeRef = source.Provider.ScopeRef,
            ToolProviderNamespace = source.Provider.Namespace,
            ToolProviderUid = source.ProviderUid,
            ToolProviderGeneration = source.ProviderGeneration,
            ExternalToolId = source.ExternalId,
            Arguments = arguments
        };
    }

    private static async Task<StoreProfileVersionReference> CreateProfileAsync(HttpClient client, string prefix = "")
    {
        var available = (await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types"))!;
        var local = available.Value.Single(type => type.Name == StoragePlatformResourceProvisioner.LocalTypeName);
        var version = local.Definition.Versions.Single(type => type.Version == "1.0.0");
        var empty = JsonSerializer.SerializeToElement(new { });
        var properties = new StorageProperties
        {
            DisplayName = "Project content",
            Configuration = empty,
            Envelope = JsonSerializer.SerializeToElement(new { write = true, prefix }),
            Type = new()
            {
                Type = new(local.Name, local.ScopeRef, local.Namespace),
                TypeUid = local.Uid,
                Version = version.Version,
                SchemaDigest = version.SchemaDigest,
                ContractDigest = StorageDigests.Version(version)
            }
        };
        using var created = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("project-storage", properties, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var storage = (await created.Content.ReadFromJsonAsync<StorageResource>())!;
        var storageRef = new StorageRevisionReference(Exact(storage), storage.Uid, storage.Generation, StorageDigests.Binding(storage.Definition));
        using var compatible = await client.PostAsJsonAsync("/api/store-profiles/compatible-types?scopeRef=%2Finstance", storageRef);
        Assert.AreEqual(HttpStatusCode.OK, compatible.StatusCode, await compatible.Content.ReadAsStringAsync());
        var chosen = (await compatible.Content.ReadFromJsonAsync<StoreProfileTypeOption[]>())!.Single(type => type.Type.Version == "1.1.0");
        using var definition = await client.PostAsJsonAsync("/api/store-profiles",
            new CreateStoreProfileDefinitionRequest("project-profile", new("Project content", storageRef, chosen.Type, empty, chosen.Operations), ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, definition.StatusCode, await definition.Content.ReadAsStringAsync());
        using var publish = new HttpRequestMessage(HttpMethod.Post, "/api/store-profiles/project-profile/versions/1.0.0?scopeRef=%2Finstance");
        publish.Headers.IfMatch.Add(definition.Headers.ETag!);
        using var published = await client.SendAsync(publish);
        Assert.AreEqual(HttpStatusCode.Created, published.StatusCode, await published.Content.ReadAsStringAsync());
        return StoreProfileManagementService.Reference((await published.Content.ReadFromJsonAsync<StoreProfileVersionResource>())!);
    }

    private static ScopedResourceAddress Exact(Resource item) => new(item.ScopeRef!.Value, item.Namespace, item.Kind, item.Name);
}
