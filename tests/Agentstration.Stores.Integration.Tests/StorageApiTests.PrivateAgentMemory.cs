using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Agents;
using Agentstration.Extensions.Hindsight;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class StorageApiTests
{
    [TestMethod]
    public async Task PrivateNotesStayWithTheirAgentAcrossRevisionAndWorkerReplacement()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var root = Directory.CreateTempSubdirectory("private-agent-memory-");
        try
        {
            var provider = new HindsightProvider { EnableWrites = true };
            var selections = new ConcurrentQueue<AepStorageOperationSelection>();
            using var model = new HindsightRecallModel();
            HttpMessageInvoker? authority = null;
            await using var extension = HindsightExtension(provider, selections, (request, token) => authority!.SendAsync(request, token));
            await extension.StartAsync(ct);
            var scope = ResourceScopeRef.Instance;
            var names = new[] { "author", "reader", "standalone" };
            var previousWorkers = new Dictionary<string, RuntimeWorkerId>();
            var privateBinding = Guid.NewGuid();
            for (var pass = 0; pass < 2; pass++)
            {
                await using var core = Factory().WithWebHostBuilder(builder =>
                {
                    ConfigurePersistentCore(builder
                        .UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost")
                        .UseSetting("Agentstration:Testing:HostedServicesEnabled", "true"), root.FullName);
                    builder.ConfigureServices(services => services.AddSingleton<IChatClientResolver>(model));
                });
                await using var worker = await AwpTestWorker.StartAsync(core);
                using var client = core.CreateClient();
                using var transport = new HttpMessageInvoker(core.Server.CreateHandler());
                authority = transport;
                SelectConsoleContext(client, scope);
                var services = core.Services;
                using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(await GetBootstrapContextAsync(core));
                var agents = services.GetRequiredService<AgentManagementService>();
                var resources = services.GetRequiredService<IResourceStore>();
                if (pass == 0)
                {
                    var profile = await CreateHindsightProfileAsync(services, new(extension.Urls.Single()), scope, ct,
                        includeTools: true, storeType: HindsightContracts.MemoryStoreTypeId);
                    var operations = new[] { HindsightContracts.Recall, HindsightContracts.Retain };
                    foreach (var operation in operations)
                    {
                        var tool = (await resources.GetExactAsync<ToolResource>(new(scope, ResourceNamespace.Default,
                            ToolResourceKinds.Tool, ToolManagementService.ToolResourceName("hindsight-fixture", operation)), ct))!;
                        using var owner = services.GetRequiredService<IResourceGovernanceContext>().Push(tool.Value.Governance);
                        await services.GetRequiredService<ToolManagementService>()
                            .SetToolEnabledAsync(tool.Value.Name, tool.Value.Namespace, true, tool.ETag, ct);
                    }
                    var definitions = services.GetRequiredService<KnowledgeDefinitionService>();
                    var created = await definitions.CreateAsync(new("common", new("Shared information",
                        [new("docs", "Common documents", true, new([]))]), scope), ct);
                    var version = (await definitions.PublishAsync(Exact(created.Value), "1.0.0", created.ETag, ct)).Value;
                    var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
                    var binding = (await services.GetRequiredService<KnowledgeBindingService>().CreateAsync(new("common", new(
                        KnowledgeDefinitionService.Reference(version), policy,
                        [new(version.Units.Single().Uid, [], StoreProfile: profile, StorePolicy: policy)]), scope), ct)).Value;
                    foreach (var name in names)
                    {
                        var shared = name != "standalone";
                        await agents.PutAgentAsync(new()
                        {
                            ApiVersion = ResourceApiVersions.CoreV1,
                            Kind = AgentResourceKinds.Agent,
                            ScopeRef = scope,
                            Metadata = new() { Name = name },
                            Definition = new()
                            {
                                DisplayName = name,
                                Instructions = "Keep your own notes.",
                                ModelProfile = new("reasoning-default", scope),
                                RuntimeProfile = new("maf-builtin", scope),
                                Knowledge = shared ? [new("common", true, new(Exact(binding), binding.Uid))] : [],
                                PrivateStores = [new(privateBinding, "notes",
                                    new(null, profile, new(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorIdentity)),
                                    operations.Select(value => new StoreOperationRequirement(value)).ToArray(), shared ? "common" : null)]
                            }
                        }, null, true, ct);
                    }
                    Assert.IsEmpty(provider.Creations);
                }

                foreach (var name in names)
                {
                    var saved = (await agents.GetAgentExactAsync(scope, ResourceNamespace.Default, name, ct))!;
                    var agent = saved.Value;
                    var prefix = name == "standalone" ? "notes_" : "common_notes_";
                    if (pass == 0)
                        model.PrivateCall = new("remember", prefix + "retain", new Dictionary<string, object?> { ["text"] = $"note-{name}" });
                    else
                    {
                        var edited = await agents.PutAgentAsync(agent with
                        {
                            Definition = agent.Definition with { Instructions = "Consult your own notes." }
                        }, saved.ETag, false, ct);
                        Assert.AreEqual(agent.Uid, edited.Value.Uid);
                        Assert.AreEqual(agent.Generation + 1, edited.Value.Generation);
                        agent = edited.Value;
                        model.PrivateCall = new("read", prefix + "recall", new Dictionary<string, object?> { ["query"] = "my note" });
                    }
                    using var submitted = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
                    {
                        Agent = new(agent.Name, agent.Generation) { ScopeRef = scope, ResourceUid = agent.Uid },
                        ExecutionScopeRef = scope,
                        Input = new() { Messages = [new(RuntimeMessageRole.User, "Use your memory.")] }
                    }, ct);
                    await Status(submitted, HttpStatusCode.Accepted);
                    var run = (await submitted.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
                    var runs = services.GetRequiredService<IRuntimeRunStore>();
                    while (!run.Status.State.IsTerminal())
                    {
                        await Task.Delay(25, ct);
                        run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
                    }
                    Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
                    var assignment = (await services.GetRequiredService<IRuntimeWorkerAssignmentStore>().GetByTargetExactAsync(
                        run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
                    if (pass == 0)
                    {
                        previousWorkers.Add(name, assignment.CurrentAttempt!.WorkerId);
                        StringAssert.Contains(model.ReceivedResults!, "stored");
                    }
                    else
                    {
                        Assert.AreNotEqual(previousWorkers[name], assignment.CurrentAttempt!.WorkerId);
                        StringAssert.Contains(model.ReceivedResults!, $"note-{name}");
                        Assert.IsFalse(names.Any(other => other != name && model.ReceivedResults!.Contains($"note-{other}", StringComparison.Ordinal)));
                    }
                }
                var common = (await resources.ListExactAsync<KnowledgeInstanceResource>(scope, KnowledgeKinds.Instance, 0, 100, ct)).Single().Value;
                Assert.IsNotNull(common.Units.Single().Store);
                Assert.HasCount(4, provider.Creations);
                Assert.HasCount(3, provider.Notes);
            }
            var writes = selections.Where(item => item.Operation == HindsightContracts.Retain).Select(item => item.Target!.StoreUid).ToArray();
            Assert.HasCount(3, writes.Distinct().ToArray());
            CollectionAssert.AreEqual(writes, selections.Where(item => item.Operation == HindsightContracts.Recall).Select(item => item.Target!.StoreUid).ToArray());
        }
        finally { root.Delete(recursive: true); }
    }
}
