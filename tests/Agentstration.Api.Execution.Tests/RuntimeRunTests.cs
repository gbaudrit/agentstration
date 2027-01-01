extern alias awpworker;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Api.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Api;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Local;
using Agentstration.Runtime.Storage.Sqlite;
using Agentstration.Work.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using AwpWorker = awpworker::Agentstration.Runtime.Worker.MicrosoftAgentFramework;

namespace Agentstration.Runtime.Tests;

[TestClass]
public sealed class RuntimeRunTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task OpaqueRuntimeExecutionStateSurvivesStoreReconstruction()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-runtime-state-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "runtime.db");
        try
        {
            static ServiceProvider Provider(string path)
            {
                var services = new ServiceCollection();
                services.AddSingleton(TimeProvider.System);
                services.AddSqliteRuntimeRuns($"Data Source={path}");
                return services.BuildServiceProvider();
            }

            await using (var first = Provider(databasePath))
            {
                await first.GetRequiredService<IRuntimeRunStore>().InitializeAsync(default);
                await first.GetRequiredService<IRuntimeExecutionStateStore>().StoreAsync(new(
                    TestScope.WorkspaceId, "run-opaque", "maf", "checkpoint-2", JsonSerializer.SerializeToElement(new { opaque = "payload" }),
                    new DateTimeOffset(2026, 8, 17, 8, 0, 0, TimeSpan.Zero), "checkpoint-1"), default);
            }

            await using (var second = Provider(databasePath))
            {
                await second.GetRequiredService<IRuntimeRunStore>().InitializeAsync(default);
                var restored = await second.GetRequiredService<IRuntimeExecutionStateStore>()
                    .GetAsync(TestScope.WorkspaceId, "run-opaque", "maf", "checkpoint-2", default);
                Assert.IsNotNull(restored);
                Assert.AreEqual("checkpoint-1", restored.ParentStateId);
                Assert.AreEqual("payload", restored.Payload.GetProperty("opaque").GetString());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
    [TestMethod]
    public async Task CreatePreservesPayloadAndRequiresExactAgentVersion()
    {
        await using var fixture = await RuntimeFixture.CreateAsync();
        using var requestScope = fixture.PushSystem();
        var input = Input("Optimize this query.", "{\"engine\":\"sqlserver\"}");

        var created = await fixture.Service.CreateAsync(TestScope, new RuntimeAgentReference(fixture.AgentId, 3), input, new RuntimeExecutionOptions(), RuntimeRunOrigin.Console, "operator", default);

        Assert.AreEqual("agentstration.io/v1", created.Value.ApiVersion);
        Assert.AreEqual(RuntimeRunState.Pending, created.Value.Status.State);
        Assert.AreEqual(3L, created.Value.Properties.Agent.Version);
        Assert.AreEqual("Optimize this query.", created.Value.Properties.Input.Messages[0].Content);
        Assert.AreEqual(RuntimeRunOrigin.Console, created.Value.Properties.Origin);
        Assert.AreEqual(TestScope, created.Value.Properties.Scope);
        var missingVersion = await Assert.ThrowsAsync<RuntimeRunValidationException>(() => fixture.Service.CreateAsync(TestScope, new RuntimeAgentReference(fixture.AgentId, 2), input, new RuntimeExecutionOptions(), RuntimeRunOrigin.Api, "api", default));
        Assert.AreEqual("agent_version_not_found", missingVersion.Code);
        var invalidReference = await Assert.ThrowsAsync<RuntimeRunValidationException>(() => fixture.Service.CreateAsync(TestScope, new RuntimeAgentReference("", 1), input, new RuntimeExecutionOptions(), RuntimeRunOrigin.Api, "api", default));
        Assert.AreEqual("agent_reference_invalid", invalidReference.Code);
        var invalidVersion = await Assert.ThrowsAsync<RuntimeRunValidationException>(() => fixture.Service.CreateAsync(TestScope, new RuntimeAgentReference(fixture.AgentId, 0), input, new RuntimeExecutionOptions(), RuntimeRunOrigin.Api, "api", default));
        Assert.AreEqual("agent_version_invalid", invalidVersion.Code);
    }

    [TestMethod]
    public async Task CreatePreparesTheAgentAtItsDefinitionScope()
    {
        await using var fixture = await RuntimeFixture.CreateAsync();
        using var requestScope = fixture.PushSystem();
        var reference = new RuntimeAgentReference(fixture.AgentId, 3)
        {
            ScopeRef = fixture.AgentScopeRef,
        };

        _ = await fixture.Service.CreateAsync(TestScope, reference, Input("test prompt"), new RuntimeExecutionOptions(), RuntimeRunOrigin.Console, "operator", default);

        Assert.AreEqual(fixture.AgentScopeRef, fixture.Preparation.PreparedScopeRef);
    }

    [TestMethod]
    public async Task CreateRequiresAgentUseAccessAtTheExactExecutionScope()
    {
        await using var fixture = await RuntimeFixture.CreateAsync();
        using var requestScope = fixture.PushSystem();
        fixture.AgentAccess.Allow = false;

        var exception = await Assert.ThrowsAsync<RuntimeRunValidationException>(() => fixture.CreateRunAsync());

        Assert.AreEqual("agent_not_found", exception.Code);
        Assert.AreEqual(TestScope.ScopeRef, fixture.AgentAccess.ConsumerScopeRef);
        Assert.IsEmpty(fixture.Queue.Enqueued);
    }

    [TestMethod]
    public async Task RuntimeRunScopeIsImmutable()
    {
        await using var fixture = await RuntimeFixture.CreateAsync();
        using var requestScope = fixture.PushSystem();
        var created = await fixture.CreateRunAsync();
        var changedScope = TestScope with { WorkspaceId = new(Guid.NewGuid()) };

        var mutation = await Assert.ThrowsAsync<RuntimeRunConcurrencyException>(() => fixture.Store.UpdateAsync(
            created.Value with { Scope = changedScope, Properties = created.Value.Properties with { Scope = changedScope } },
            created.ETag,
            default));
        StringAssert.Contains(mutation.Message, "scope is immutable");
    }

    [TestMethod]
    public async Task InitializationReenqueuesPendingAndRunningButNotTerminalRuns()
    {
        await using var fixture = await RuntimeFixture.CreateAsync();
        using var requestScope = fixture.PushSystem();
        var pending = await fixture.CreateRunAsync();
        var running = await fixture.CreateRunAsync();
        var succeeded = await fixture.CreateRunAsync();
        var failed = await fixture.CreateRunAsync();
        var cancelled = await fixture.CreateRunAsync();
        var timedOut = await fixture.CreateRunAsync();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        running = await fixture.Store.UpdateAsync(running.Value with { Status = running.Value.Status with { State = RuntimeRunState.Running, StartedAt = startedAt } }, running.ETag, default);
        _ = await SetStateAsync(succeeded, RuntimeRunState.Succeeded);
        _ = await SetStateAsync(failed, RuntimeRunState.Failed);
        _ = await SetStateAsync(cancelled, RuntimeRunState.Cancelled);
        _ = await SetStateAsync(timedOut, RuntimeRunState.TimedOut);
        fixture.Queue.Enqueued.Clear();

        await fixture.Service.InitializeAsync(default);

        CollectionAssert.AreEquivalent(
            new[] { new RuntimeRunQueueItem(TestScope, pending.Value.Id), new RuntimeRunQueueItem(TestScope, running.Value.Id) },
            fixture.Queue.Enqueued.ToArray());

        Task<StoredRuntimeRun> SetStateAsync(StoredRuntimeRun stored, RuntimeRunState state) =>
            fixture.Store.UpdateAsync(stored.Value with { Status = stored.Value.Status with { State = state } }, stored.ETag, default);
    }

    [TestMethod]
    public async Task RetryCreatesNewRunAndTerminalEventStreamCloses()
    {
        await using var fixture = await RuntimeFixture.CreateAsync();
        using var requestScope = fixture.PushSystem();
        var original = await fixture.Service.CreateAsync(
            TestScope,
            new RuntimeAgentReference(fixture.AgentId, 3),
            Input("test prompt"),
            new RuntimeExecutionOptions { PersistToolArguments = true },
            RuntimeRunOrigin.Console,
            "operator",
            default);
        _ = await fixture.Service.CancelAsync(TestScope.WorkspaceId, original.Value.Id, default);

        var retry = await fixture.Service.RetryAsync(TestScope, original.Value.Id, default);
        var observed = new List<RuntimeRunEvent>();
        await foreach (var runEvent in fixture.Service.ObserveAsync(TestScope.WorkspaceId, original.Value.Id, 0, default)) observed.Add(runEvent);

        Assert.AreNotEqual(original.Value.Id, retry.Value.Id);
        Assert.AreEqual(original.Value.Id, retry.Value.Properties.RetryOfRunId);
        CollectionAssert.AreEqual(original.Value.Properties.Input.Messages.ToArray(), retry.Value.Properties.Input.Messages.ToArray());
        Assert.AreEqual(original.Value.Properties.Input.Context, retry.Value.Properties.Input.Context);
        Assert.AreEqual(true, retry.Value.Properties.Execution.PersistToolArguments);
        Assert.AreEqual(RuntimeRunEventKind.RunCompleted, observed[^1].Kind);
    }

    [TestMethod]
    public async Task DeleteRequiresTerminalStateAndRemovesRuntimeHistory()
    {
        await using var fixture = await RuntimeFixture.CreateAsync();
        using var requestScope = fixture.PushSystem();
        var created = await fixture.CreateRunAsync();

        await Assert.ThrowsExactlyAsync<RuntimeRunNotTerminalException>(() =>
            fixture.Service.DeleteAsync(TestScope.WorkspaceId, created.Value.Id, created.ETag, default));

        var completed = await fixture.Service.CancelAsync(TestScope.WorkspaceId, created.Value.Id, default);
        Assert.IsNotNull(completed);
        await fixture.ExecutionStates.StoreAsync(new(
            TestScope.WorkspaceId,
            created.Value.Id,
            "maf",
            "checkpoint-1",
            JsonSerializer.SerializeToElement(new { state = "completed" }),
            DateTimeOffset.UtcNow), default);

        await Assert.ThrowsExactlyAsync<RuntimeRunConcurrencyException>(() =>
            fixture.Service.DeleteAsync(TestScope.WorkspaceId, created.Value.Id, created.ETag, default));
        await fixture.Service.DeleteAsync(TestScope.WorkspaceId, created.Value.Id, completed.ETag, default);

        Assert.IsNull(await fixture.Service.GetAsync(TestScope.WorkspaceId, created.Value.Id, default));
        Assert.HasCount(0, await fixture.Store.ListEventsAsync(TestScope.WorkspaceId, created.Value.Id, 0, default));
        Assert.IsNull(await fixture.ExecutionStates.GetAsync(TestScope.WorkspaceId, created.Value.Id, "maf", "checkpoint-1", default));
    }

    [TestMethod]
    public async Task FreshRuntimeSchemaAllowsTheSameRunIdInDifferentWorkspaces()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-runtime-scope-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "runtime.db");
        try
        {
            var timestamp = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            services.AddSqliteRuntimeRuns($"Data Source={databasePath}");
            await using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<IRuntimeRunStore>();

            await store.InitializeAsync(default);
            await store.InitializeAsync(default);
            var otherScope = TestScope with { WorkspaceId = new(Guid.Parse("44444444-4444-4444-4444-444444444444")) };
            await store.CreateAsync(Run(TestScope, "first"), default);
            await store.CreateAsync(Run(otherScope, "second"), default);
            await store.AppendEventAsync(Event(TestScope.WorkspaceId), default);
            await store.AppendEventAsync(Event(otherScope.WorkspaceId), default);

            Assert.AreEqual("first", (await store.GetAsync(TestScope.WorkspaceId, "shared-run", default))!.Value.Name);
            Assert.AreEqual("second", (await store.GetAsync(otherScope.WorkspaceId, "shared-run", default))!.Value.Name);
            Assert.HasCount(1, await store.ListEventsAsync(TestScope.WorkspaceId, "shared-run", 0, default));
            Assert.HasCount(1, await store.ListEventsAsync(otherScope.WorkspaceId, "shared-run", 0, default));

            var first = await store.GetAsync(TestScope.WorkspaceId, "shared-run", default);
            Assert.IsNotNull(first);
            await store.DeleteAsync(TestScope.WorkspaceId, "shared-run", first.ETag, default);
            Assert.IsNull(await store.GetAsync(TestScope.WorkspaceId, "shared-run", default));
            Assert.IsNotNull(await store.GetAsync(otherScope.WorkspaceId, "shared-run", default));
            Assert.HasCount(0, await store.ListEventsAsync(TestScope.WorkspaceId, "shared-run", 0, default));
            Assert.HasCount(1, await store.ListEventsAsync(otherScope.WorkspaceId, "shared-run", 0, default));

            RuntimeRun Run(RuntimeRunScope scope, string name) => new()
            {
                WorkspaceId = scope.WorkspaceId,
                Scope = scope,
                Id = "shared-run",
                Name = name,
                Properties = new RuntimeRunProperties
                {
                    Agent = new RuntimeAgentReference("sql-expert", 1),
                    Input = Input(name),
                    Execution = new RuntimeExecutionOptions()
                },
                Status = new RuntimeRunStatus { State = RuntimeRunState.Pending, CreatedAt = timestamp }
            };
            RuntimeRunEvent Event(Agentstration.Resources.WorkspaceId workspaceId) => new()
            {
                ScopeRef = ResourceScopeRef.Workspace(workspaceId.Value),
                EventId = Guid.NewGuid(),
                RunId = "shared-run",
                Kind = RuntimeRunEventKind.RunCreated,
                Timestamp = timestamp,
                State = RuntimeRunState.Pending
            };
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void RuntimeCoreDoesNotReferenceWorkPlaneOrWeb()
    {
        var references = typeof(RuntimeRunService).Assembly.GetReferencedAssemblies().Select(item => item.Name).ToArray();
        Assert.IsFalse(references.Any(name => name!.Contains("Agentstration.Work", StringComparison.Ordinal) || name.Contains("Agentstration.Web", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("2026-08-01")]
    [DataRow("2026-09-22")]
    public async Task RuntimeApiRejectsDatedVersionQueries(string version)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/api/runtime/runs?api-version={version}");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("api_version_not_supported", payload.RootElement.GetProperty("title").GetString());
    }

    [TestMethod]
    public async Task RuntimeApiDispatchesRunWithoutExecutingItInWebOrCreatingWorkItem()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.ConfigureTestServices(services => services.Replace(
                ServiceDescriptor.Singleton<IRuntimeKnowledgeAdmission, ReadOnlyObservationAdmission>()));
        });
        using var client = factory.CreateClient();
        const string agentPath = "/api/agents/sql-expert";
        var agent = await client.GetFromJsonAsync<AgentResource>(agentPath);
        Assert.IsNotNull(agent);
        var workBefore = await client.GetFromJsonAsync<WorkItemPageResponse>("/api/work/workitems?top=100");
        var request = new CreateRuntimeRunRequest
        {
            Agent = new RuntimeAgentReference(agent.Metadata.Name, agent.Generation),
            Input = Input("integration prompt"),
            Execution = new() { ModelInputOverrides = new() { DisabledRules = ["builtin.url"] } },
            Origin = RuntimeRunOrigin.Api
        };

        var readiness = await client.GetFromJsonAsync<AgentRuntimeReadinessResponse>($"/api/runtime/agents/sql-expert/readiness?generation={agent.Generation}");
        using var createdResponse = await client.PostAsJsonAsync("/api/runtime/runs?api-version=agentstration.io%2Fv1", request);
        Assert.AreEqual(HttpStatusCode.Accepted, createdResponse.StatusCode);
        var created = await createdResponse.Content.ReadFromJsonAsync<RuntimeRun>();
        Assert.IsNotNull(created);
        Assert.AreEqual("agentstration.io/v1", created.ApiVersion);
        Assert.IsTrue(created.Properties.Agent.HasExactIdentity);
        Assert.AreEqual(agent.Uid, created.Properties.Agent.ResourceUid);
        Assert.AreEqual(agent.ScopeRef, created.Properties.Agent.ScopeRef);
        using var payload = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync());
        Assert.AreEqual("agentstration.io/v1", payload.RootElement.GetProperty("apiVersion").GetString());
        var current = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        Assert.AreEqual(new RuntimeRunScope(current.TenantId, new(current.WorkspaceId), current.PrincipalId), created.Properties.Scope);
        Assert.AreEqual(current.PrincipalId.ToString("D"), created.Properties.Initiator);
        Assert.IsNull(typeof(CreateRuntimeRunRequest).GetProperty("Initiator"));

        var dispatched = await client.GetFromJsonAsync<RuntimeRun>($"/api/runtime/runs/{created.Id}");
        Assert.AreEqual("builtin.url", dispatched?.Properties.Execution.ModelInputOverrides?.DisabledRules.Single());
        var eventHistory = await client.GetFromJsonAsync<RuntimeRunEvent[]>($"/api/runtime/runs/{created.Id}/eventHistory?afterSequence=0");
        var placement = await client.GetFromJsonAsync<RuntimeAssignmentPlacementResponse>(
            $"/api/runtime/placements/runtimeRun/{created.Id}");
        var instances = await client.GetFromJsonAsync<AgentInstanceResponse[]>("/api/runtime/agent-instances");
        var workAfter = await client.GetFromJsonAsync<WorkItemPageResponse>("/api/work/workitems?top=100");
        var assignment = await factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>()
            .GetByTargetAsync(new(current.WorkspaceId), RuntimeAssignmentTargetKind.RuntimeRun, created.Id, default);

        Assert.AreEqual("agentstration.io/v1", dispatched!.ApiVersion);
        Assert.AreEqual(created.Properties.Agent, dispatched.Properties.Agent);
        Assert.AreEqual(RuntimeRunState.Pending, dispatched.Status.State);
        Assert.IsNotNull(assignment);
        Assert.AreEqual(RuntimeAssignmentState.Pending, assignment.Value.State);
        Assert.IsTrue(readiness?.Ready);
        Assert.IsNotNull(eventHistory);
        Assert.IsNotNull(placement);
        Assert.AreEqual(assignment.Value.Id.Value, placement.AssignmentId);
        Assert.IsNotNull(instances);
        Assert.IsEmpty(instances, "Pending assignments must not be presented as live Agent instances.");
        var claim = await factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>().ClaimNextAsync(
            new RuntimeWorkerId(Guid.NewGuid()), new RuntimeWorkerSessionId(Guid.NewGuid()),
            "microsoft-agent-framework", new HashSet<string>(StringComparer.Ordinal) { "1.0" },
            new HashSet<string>(StringComparer.Ordinal) { "1.0" }, 1, default);
        Assert.IsNotNull(claim);
        _ = await factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>()
            .OpenTurnAsync(claim.Ownership, created.Id, null, "agent", default);
        var activeInstances = await client.GetFromJsonAsync<AgentInstanceResponse[]>("/api/runtime/agent-instances");
        Assert.IsNotNull(activeInstances);
        Assert.HasCount(1, activeInstances);
        Assert.AreEqual(agent.Metadata.Name, activeInstances[0].AgentName);
        Assert.AreEqual(claim.Ownership.WorkerId.Value, activeInstances[0].WorkerId);
        Assert.IsFalse(eventHistory.Any(item => item.Kind is RuntimeRunEventKind.ResponseDelta or RuntimeRunEventKind.RunCompleted));
        Assert.AreEqual(workBefore!.Value.Count, workAfter!.Value.Count);
    }

    [TestMethod]
    public async Task AwpCheckpointAndArtifactAccessRevalidatesTheOriginalTokenAfterOpeningTheTurn()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            AwpTestWorker.Configure(builder);
        });
        using var client = factory.CreateClient();
        var agent = await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert");
        Assert.IsNotNull(agent);
        var current = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var tokens = factory.Services.GetRequiredService<PersonalAccessTokenService>();
        var requests = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var expiresAt = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(1);
        CreatedPersonalAccessToken created;
        using (requests.Push(current))
        {
            created = await tokens.CreateAsync(new("Run", current.WorkspaceId,
                [AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.RunsExecute, AuthorizationPermissions.RunsRead,
                    AuthorizationPermissions.ArtifactsReadContent, AuthorizationPermissions.ArtifactsWrite], expiresAt), default);
        }
        var scope = new RuntimeRunScope(current.TenantId, new(current.WorkspaceId), current.PrincipalId)
        {
            Delegation = new(created.Metadata.Id, current.WorkspaceId, [.. created.Metadata.Permissions])
        };
        var runtime = factory.Services.GetRequiredService<RuntimeRunService>();
        var deniedOverride = await Assert.ThrowsExactlyAsync<ModelInputOverrideException>(() => runtime.CreateAsync(scope,
            new(agent.Name, agent.Generation), Input("test"), new() { ModelInputOverrides = new() { DisabledProcessors = ["references"] } },
            RuntimeRunOrigin.Api, current.PrincipalId.ToString("D"), default));
        Assert.AreEqual("model_input_override_denied", deniedOverride.Code);
        var run = await runtime.CreateAsync(scope,
            new(agent.Name, agent.Generation), Input("test"), new(), RuntimeRunOrigin.Api, current.PrincipalId.ToString("D"), default);
        await using var worker = await AwpTestWorker.StartAsync(factory, processAssignments: false);
        var claim = await worker.ClaimAsync();
        Assert.IsNotNull(claim.Assignment);
        var session = worker.OpenSession(claim.Assignment, claim.ServerTime);
        await session.Client.OpenTurnAsync(new(session.Context, run.Value.Id, ParticipantId: "agent"), Guid.NewGuid(), default);
        var compatibility = claim.Assignment.ExecutionMaterial.Digest;
        var payload = JsonSerializer.SerializeToElement(new { state = "test" });
        await session.Client.StoreCheckpointAsync(new(session.Context, "saved", "maf-json-v1", compatibility, payload), default);
        var artifact = await session.Client.StoreArtifactAsync(new(session.Context, "test.txt", "text/plain", "fixture"u8.ToArray()), default);
        await session.Client.GetCheckpointAsync(new(session.Context, "saved"), default);
        await session.Client.GetArtifactAsync(new(session.Context, artifact.ArtifactId), default);

        using (requests.Push(current))
            Assert.IsTrue(await tokens.RevokeCurrentAsync(created.Metadata.Id, default));

        await DeniedAsync(() => session.Client.GetCheckpointAsync(new(session.Context, "saved"), default));
        await DeniedAsync(() => session.Client.StoreCheckpointAsync(new(session.Context, "new", "maf-json-v1", compatibility, payload), default));
        await DeniedAsync(() => session.Client.GetArtifactAsync(new(session.Context, artifact.ArtifactId), default));
        await DeniedAsync(() => session.Client.StoreArtifactAsync(new(session.Context, "new.txt", "text/plain", "new"u8.ToArray()), default));

        static async Task DeniedAsync(Func<Task> operation)
        {
            var denied = await Assert.ThrowsExactlyAsync<AwpWorker.AwpClientException>(operation);
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.AreEqual("runtime_run_authorization_denied", denied.Code);
        }
    }

    [TestMethod]
    public async Task RuntimeReferenceHttpRegistrationFencesWorkersAndReplaysOrderedHandles()
    {
        HttpMessageInvoker? localAuthority = null;
        var batches = new List<string[]>();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:RuntimeReferences:Transport:Origin", "https://localhost:5103");
            builder.UseSetting("Agentstration:RuntimeReferences:Transport:InternalPort", "5103");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter, RuntimeReferenceTestListener>();
                services.Replace(ServiceDescriptor.Singleton<IRuntimeDocumentDisclosure, RecipientDocumentDisclosure>());
                services.AddHttpClient<RuntimeReferenceHttpClient>()
                    .ConfigurePrimaryHttpMessageHandler(() => new ReferenceTestLoopback(() => localAuthority!, batches));
            });
            AwpTestWorker.Configure(builder);
        });
        using var user = factory.CreateClient();
        using var loopback = new HttpMessageInvoker(factory.Server.CreateHandler());
        localAuthority = loopback;
        var agent = await user.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert");
        Assert.IsNotNull(agent);
        var current = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var scope = new RuntimeRunScope(current.TenantId, new(current.WorkspaceId), current.PrincipalId);
        var run = await factory.Services.GetRequiredService<RuntimeRunService>().CreateAsync(scope,
            new(agent.Name, agent.Generation), Input("test"), new(), RuntimeRunOrigin.Api, current.PrincipalId.ToString("D"), default);
        await using var worker = await AwpTestWorker.StartAsync(factory, processAssignments: false);
        var claim = await worker.ClaimAsync();
        Assert.IsNotNull(claim.Assignment);
        var session = worker.OpenSession(claim.Assignment, claim.ServerTime);
        var context = session.Context;
        var proof = new RuntimeAssignmentOwnershipProof
        {
            ScopeRef = ResourceScopeRef.Workspace(current.WorkspaceId),
            WorkspaceId = new(current.WorkspaceId),
            AssignmentId = new(context.AssignmentId.Value),
            AttemptId = new(context.AttemptId.Value),
            WorkerId = new(context.WorkerId.Value),
            WorkerSessionId = new(context.SessionId.Value),
            FencingGeneration = context.FencingGeneration,
            OwnershipToken = context.OwnershipToken
        };
        var first = new RuntimeReferenceRegistrationItem(ReferenceOrigin.UserMessages, "messages/0", "https://example.test/one");
        var second = first with { Location = "messages/1" };
        var request = new RuntimeReferenceRegistrationRequest(proof, current.TenantId, run.Value.Id, [first, second, first]);

        using var ingress = await user.PostAsJsonAsync(RuntimeReferenceTransport.RegisterPath, request);
        Assert.AreEqual(HttpStatusCode.NotFound, ingress.StatusCode);
        using var unauthenticated = await user.PostAsJsonAsync(new Uri("https://localhost:5103" + RuntimeReferenceTransport.RegisterPath), request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        using var http = new HttpClient(factory.Server.CreateHandler());
        var client = new RuntimeReferenceHttpClient(http,
            factory.Services.GetRequiredService<IOptionsMonitor<RuntimeReferenceTransportOptions>>(), TimeProvider.System);
        using var secondHttp = new HttpClient(factory.Server.CreateHandler());
        var secondClient = new RuntimeReferenceHttpClient(secondHttp,
            factory.Services.GetRequiredService<IOptionsMonitor<RuntimeReferenceTransportOptions>>(), TimeProvider.System);
        var authenticate = worker.ReferenceRegistrationAuthentication();
        var registered = await Task.WhenAll(client.RegisterAsync(request, authenticate, default),
            secondClient.RegisterAsync(request, worker.ReferenceRegistrationAuthentication(), default));
        CollectionAssert.AreEqual(registered[0].Handles.ToArray(), registered[1].Handles.ToArray());
        Assert.HasCount(3, registered[0].Handles);
        Assert.AreNotEqual(registered[0].Handles[0], registered[0].Handles[1]);
        Assert.AreEqual(registered[0].Handles[0], registered[0].Handles[2]);

        var apiDescriptions = factory.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(group => group.Items).ToArray();
        Assert.IsNotEmpty(apiDescriptions);
        Assert.IsFalse(apiDescriptions.Any(description =>
            description.RelativePath?.StartsWith(RuntimeReferenceTransport.BasePath.TrimStart('/'), StringComparison.Ordinal) == true));

        var foreignRun = await RejectedAsync(request with { RunId = "foreign" });
        Assert.AreEqual(HttpStatusCode.Forbidden, foreignRun.StatusCode);
        var workspace = Guid.NewGuid();
        var foreignWorkspace = await RejectedAsync(request with
        {
            Ownership = proof with { WorkspaceId = new(workspace), ScopeRef = ResourceScopeRef.Workspace(workspace) }
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, foreignWorkspace.StatusCode);
        var stale = await RejectedAsync(request with { Ownership = proof with { FencingGeneration = proof.FencingGeneration + 1 } });
        Assert.AreEqual("assignment_fencing_rejected", stale.Code);

        var policies = factory.Services.GetRequiredService<IRuntimeReferencePolicies>();
        var policy = await policies.ReadAsync(ResourceScopeRef.Instance, default);
        var registry = factory.Services.GetRequiredService<RuntimeReferenceRegistry>();
        var bag = new RuntimeReferenceRun(proof.ExecutionScopeRef, run.Value.Id, proof.AssignmentId, current.PrincipalId, false);
        var documentHandle = await IssueDocumentAsync(registry, bag, current, policy);
        await policies.WriteAsync(ResourceScopeRef.Instance, policy.Revision, policy.Local with { IssuanceEnabled = false }, default);
        Assert.AreEqual("reference_issuance_disabled", (await RejectedAsync(request)).Code);
        Assert.AreEqual(first.Value, await registry.ResolveAsync(bag, registered[0].Handles[0][4..^2], default));

        var resolution = new RuntimeReferenceResolutionRequest(proof.ExecutionScopeRef, run.Value.Id, current.PrincipalId,
        [
            new(registered[0].Handles[0], "/first"),
            new(documentHandle, "/document"),
            new(registered[0].Handles[2], "/second"),
            new(documentHandle, "/relocated"),
            new("[[s:prohibited]]", "/third")
        ])
        { TargetKind = RuntimeAssignmentTargetKind.RuntimeRun };
        using var unsignedResolution = await user.PostAsJsonAsync(new Uri("https://localhost:5103" + RuntimeReferenceTransport.ResolvePath), resolution);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unsignedResolution.StatusCode);
        var response = await client.ResolveAsync(resolution, SignResolution(resolution), default);
        Assert.HasCount(5, response.Results);
        Assert.AreEqual(first.Value, response.Results[0].Value);
        Assert.AreEqual(RecipientDocumentDisclosure.Value, response.Results[1].Value);
        Assert.AreEqual(first.Value, response.Results[2].Value);
        foreach (var unavailable in response.Results.Skip(3))
        {
            Assert.IsNull(unavailable.Value);
            Assert.AreEqual("reference_unavailable", unavailable.ErrorCode);
        }
        var disclosure = (RecipientDocumentDisclosure)factory.Services.GetRequiredService<IRuntimeDocumentDisclosure>();
        Assert.AreEqual(2, disclosure.Reads); // The document grant changes after its first disclosure.
        var foreignRecipient = resolution with { RecipientId = Guid.NewGuid() };
        var denied = await client.ResolveAsync(foreignRecipient, SignResolution(foreignRecipient), default);
        Assert.IsTrue(denied.Results.All(item => item.Value is null && item.ErrorCode == "reference_unavailable"));
        var changed = await Assert.ThrowsExactlyAsync<RuntimeReferenceHttpException>(() =>
            client.ResolveAsync(foreignRecipient, SignResolution(resolution), default));
        Assert.AreEqual(HttpStatusCode.Unauthorized, changed.StatusCode);
        using var resolveIngress = await user.PostAsJsonAsync(RuntimeReferenceTransport.ResolvePath, resolution);
        Assert.AreEqual(HttpStatusCode.NotFound, resolveIngress.StatusCode);
        Assert.AreEqual(2, disclosure.Reads);
        disclosure.AvailableReads = 3;
        var delivery = factory.Services.GetRequiredService<RuntimeReferenceDelivery>();
        var reader = delivery.Open(bag.Scope, RuntimeAssignmentTargetKind.RuntimeRun, bag.RootRunId,
            bag.PrincipalId, bag.PrincipalId, _ => ValueTask.CompletedTask);
        Assert.AreEqual(RecipientDocumentDisclosure.Value, await reader.ReadAsync(documentHandle, final: true, default));
        Assert.AreEqual(3, disclosure.Reads);
        Assert.HasCount(1, batches);
        CollectionAssert.AreEqual(new[] { documentHandle }, batches[0]);

        // Each document occurrence must be authorized even when two fields share a single HTTP request.
        var ordinary = registered[0].Handles[0];
        var other = registered[0].Handles[1];
        var payload = JsonSerializer.SerializeToElement(new
        {
            lead = $"{ordinary} then {documentHandle}",
            nested = new[] { "\\" + documentHandle, other, documentHandle, "[[s:private]]" },
            count = 2
        });
        disclosure.AvailableReads = 4;
        var visible = await delivery.RenderJsonAsync(payload, bag.Scope, RuntimeAssignmentTargetKind.RuntimeRun,
            bag.RootRunId, bag.PrincipalId, bag.PrincipalId, _ => ValueTask.CompletedTask, default);
        Assert.HasCount(2, batches);
        CollectionAssert.AreEqual(new[] { ordinary, documentHandle, other, documentHandle }, batches[1]);
        Assert.AreEqual(5, disclosure.Reads);
        Assert.AreEqual($"{first.Value} then {RecipientDocumentDisclosure.Value}", visible.GetProperty("lead").GetString());
        var nested = visible.GetProperty("nested");
        Assert.AreEqual(documentHandle, nested[0].GetString());
        Assert.AreEqual(second.Value, nested[1].GetString());
        Assert.AreEqual(RuntimeReferenceDelivery.UnavailableValue, nested[2].GetString());
        Assert.AreEqual(RuntimeReferenceDelivery.UnavailableValue, nested[3].GetString());
        Assert.AreEqual(2, visible.GetProperty("count").GetInt32());
        Assert.DoesNotContain(first.Value, payload.GetRawText());

        RuntimeReferenceHttpAuthentication SignResolution(RuntimeReferenceResolutionRequest value) => (message, _, token) =>
        {
            token.ThrowIfCancellationRequested();
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions)));
            var protector = factory.Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("Agentstration.Runtime.ReferenceResolution.v1").ToTimeLimitedDataProtector();
            message.Headers.Add("X-Agentstration-Reference-Resolution", protector.Protect(digest, TimeSpan.FromSeconds(30)));
            return ValueTask.CompletedTask;
        };

        Task<RuntimeReferenceHttpException> RejectedAsync(RuntimeReferenceRegistrationRequest value) =>
            Assert.ThrowsExactlyAsync<RuntimeReferenceHttpException>(() => client.RegisterAsync(value, authenticate, default));
    }

    private sealed class RuntimeReferenceTestListener : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            // TestServer has one in-memory listener. Model the local port of the connection before routing.
            app.Use(async (context, proceed) =>
            {
                context.Connection.LocalPort = context.Request.Host.Port ?? 0;
                if (context.Request.Path == RuntimeReferenceTransport.ResolvePath)
                    context.Request.Headers["X-Agentstration-Workspace"] = Guid.Empty.ToString("D");
                await proceed(context);
            });
            next(app);
        };
    }

    private sealed class ReferenceTestLoopback(Func<HttpMessageInvoker> target, List<string[]> batches) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == RuntimeReferenceTransport.ResolvePath)
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                var body = JsonSerializer.Deserialize<RuntimeReferenceResolutionRequest>(bytes, JsonOptions)!;
                batches.Add(body.References.Select(item => item.Handle).ToArray());
            }
            return await target().SendAsync(request, cancellationToken);
        }
    }

    private sealed class RecipientDocumentDisclosure(ICurrentRequestContext current) : IRuntimeDocumentDisclosure
    {
        public const string Value = "https://example.test/authorized-document";
        public int Reads { get; private set; }
        public int AvailableReads { get; set; } = 1;

        public Task<string?> ResolveAsync(RuntimeDocumentRead read, string fragment, Guid recipient,
            Guid? destinationTool, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.IsTrue(current.IsInitialized);
            Assert.AreEqual(read.Tenant, current.Current.TenantId);
            Assert.AreEqual(read.Workspace, current.Current.WorkspaceId);
            Assert.AreEqual(recipient, current.Current.PrincipalId);
            Assert.IsNull(destinationTool);
            return Task.FromResult<string?>(++Reads <= AvailableReads ? Value : null);
        }
    }

    private static async Task<string> IssueDocumentAsync(RuntimeReferenceRegistry registry, RuntimeReferenceRun run,
        RequestContext recipient, ReferencePolicySnapshot policy)
    {
        const string unqualified = "[[d:/URL_1]]";
        const string callId = "synthetic-document-call";
        var tool = new RuntimeExecutionToolMaterial("native", ResourceNamespace.Default, "native", null,
            JsonSerializer.SerializeToElement(new { }), null, false, null, null, null)
        { Uid = Guid.NewGuid() };
        var agent = new RuntimeExecutionAgentMaterial("id", "participant", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "handler", "display", "description", "instructions", "profile", ResourceNamespace.Default, [tool]);
        var result = JsonSerializer.SerializeToElement(new { excerpt = unqualified });
        using (var capture = RuntimeDocumentReadCapture.Begin())
        {
            RuntimeDocumentReadCapture.Observe(result,
                [new(recipient.TenantId, recipient.WorkspaceId, recipient.PrincipalId, run.Scope.Value,
                    ResourceNamespace.Default.Value, "projection", Guid.NewGuid(), "publication", Guid.NewGuid(), "artifact",
                    "digest", "mapping", "builtin.url", "/excerpt", 0, unqualified.Length, [new(0, "URL_1")], true)]);
            await capture.CompleteAsync(registry, run, agent, tool, null, RuntimeToolCallIdentity.FromModelCallId(callId), result, default);
        }
        var input = new RuntimeModelInput([
            new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelToolCall(callId, tool.Name, tool.InputSchema)]),
            new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult(callId, result)])], []);
        var context = new RuntimeModelInputContext(run.Scope, run.PrincipalId, run.RootRunId, run.RootRunId, Guid.NewGuid(),
            Guid.NewGuid(), null, agent, false)
        { ReferenceRun = run, Policy = policy };
        var transformed = await new RuntimeReferenceInputProcessor(registry).ProcessAsync(input, context, default);
        var handle = ((RuntimeGovernedModelToolResult)transformed.Messages[1].Contents[0]).Result.GetProperty("excerpt").GetString()!;
        Assert.AreNotEqual(unqualified, handle);
        Assert.AreEqual(RuntimeReferenceKind.Document, new RuntimeReferenceStream().Read(handle, final: true).Single().Kind);
        return handle;
    }

    [TestMethod]
    public async Task AwpWorkerCanClaimAnInstanceScopedRuntimeRun()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
            AwpTestWorker.Configure(builder);
            builder.ConfigureServices(services =>
                services.Replace(ServiceDescriptor.Singleton<IChatClientResolver, UsageReportingModel>()));
        });
        using var client = factory.CreateClient();
        var template = await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert");
        Assert.IsNotNull(template);
        client.DefaultRequestHeaders.Add("X-Agentstration-Context", ResourceScopeRef.Instance.Value);
        var agentRequest = new AgentResourceRequest
        {
            ApiVersion = template.ApiVersion,
            Kind = template.Kind,
            Metadata = new ResourceMetadata { Name = "awp-instance-claim" },
            Definition = template.Definition with { DisplayName = "AWP instance claim" },
            ScopeRef = ResourceScopeRef.Instance
        };
        using var agentResponse = await client.PutAsJsonAsync("/api/agents/awp-instance-claim", agentRequest);
        Assert.AreEqual(HttpStatusCode.OK, agentResponse.StatusCode, await agentResponse.Content.ReadAsStringAsync());
        var agent = await agentResponse.Content.ReadFromJsonAsync<AgentResource>();
        Assert.IsNotNull(agent);

        using var runResponse = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new RuntimeAgentReference(agent.Metadata.Name, agent.Generation)
            {
                ScopeRef = ResourceScopeRef.Instance,
                ResourceUid = agent.Uid
            },
            ExecutionScopeRef = ResourceScopeRef.Instance,
            Input = Input("instance claim"),
            Execution = new() { PersistModelPrompt = true },
            Origin = RuntimeRunOrigin.Api
        });
        Assert.AreEqual(HttpStatusCode.Accepted, runResponse.StatusCode, await runResponse.Content.ReadAsStringAsync());

        await using var worker = await AwpTestWorker.StartAsync(factory, processAssignments: false);
        var claim = await worker.ClaimAsync();

        Assert.IsNotNull(claim.Assignment);
        var operationalWorkspace = await factory.Services.GetRequiredService<IOperationalTopologyProvisioner>()
            .GetInstanceOperationsWorkspaceAsync(default);
        Assert.AreEqual(ResourceScopeRef.Workspace(operationalWorkspace.Id).Value, claim.Assignment.Scope.ScopeRef);
        Assert.AreEqual(operationalWorkspace.TenantId, claim.Assignment.Scope.TenantId);
        Assert.AreEqual(operationalWorkspace.Id.ToString("D"), claim.Assignment.Scope.WorkspaceId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.RunAsync(claim.Assignment, claim.ServerTime, timeout.Token);
        var run = await runResponse.Content.ReadFromJsonAsync<RuntimeRun>();
        Assert.IsNotNull(run);
        var completed = await client.GetFromJsonAsync<RuntimeRun>(
            $"/api/runtime/runs/{run.Id}?scopeRef={Uri.EscapeDataString(ResourceScopeRef.Instance.Value)}");
        Assert.IsNotNull(completed);
        Assert.AreEqual(RuntimeRunState.Succeeded, completed.Status.State, completed.Status.Error);
        Assert.AreEqual(12, completed.Status.InputTokens);
        Assert.AreEqual(4, completed.Status.OutputTokens);
        Assert.AreEqual(16, completed.Status.TotalTokens);
        var events = await client.GetFromJsonAsync<RuntimeRunEvent[]>(
            $"/api/runtime/runs/{run.Id}/eventHistory?scopeRef={Uri.EscapeDataString(ResourceScopeRef.Instance.Value)}");
        Assert.IsNotNull(events);
        var call = events.Single(entry => entry.Kind == RuntimeRunEventKind.ModelCallCompleted).ModelCall;
        Assert.IsNotNull(call);
        Assert.AreEqual("awp-instance-claim", call.AgentName);
        Assert.IsTrue(call.HasPrompt);
        Assert.DoesNotContain("instance claim", JsonSerializer.Serialize(call));
        using var capture = await client.GetAsync($"/api/tool-governance/runtime/{run.Id}/model-calls/{call.Id:D}/prompt?scopeRef=%2Finstance");
        Assert.AreEqual(HttpStatusCode.OK, capture.StatusCode, await capture.Content.ReadAsStringAsync());
        Assert.IsTrue(capture.Headers.CacheControl?.NoStore == true);
        var promptCapture = await capture.Content.ReadFromJsonAsync<ToolResponseCapture>();
        Assert.IsNotNull(promptCapture);
        Assert.Contains("instance claim", promptCapture.Content);
        var page = await client.GetFromJsonAsync<RuntimeRunPageResponse>("/api/runtime/runs?scopeRef=%2Finstance");
        Assert.IsNotNull(page);
        Assert.IsTrue(page.Value.Any(entry => entry.Id == run.Id));
        client.DefaultRequestHeaders.Remove("X-Agentstration-Context");
        using var foreignCapture = await client.GetAsync($"/api/tool-governance/runtime/{run.Id}/model-calls/{call.Id:D}/prompt");
        Assert.AreEqual(HttpStatusCode.NotFound, foreignCapture.StatusCode);
        Assert.AreEqual(new AgentExecutionUsage(12, 4, 16), call.Usage);
        Assert.IsTrue(call.Succeeded);
    }

    private sealed class ReadOnlyObservationAdmission : IRuntimeKnowledgeAdmission
    {
        public Task ValidateRetainedAsync(RuntimeWorkerAssignment assignment, string runId, ResourceScopeRef consumer,
            string participantId, ResolvedRuntimeAgent agent, CancellationToken cancellationToken) =>
            throw new AssertFailedException("Agent instance observation must not read execution receipts.");

        public Task<RuntimeExecutionAgentMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, string runId,
            ResourceScopeRef consumer, RuntimeExecutionAgentMaterial agent, ExecutionOriginEvidence? evidence, CancellationToken cancellationToken) =>
            throw new AssertFailedException("Agent instance observation must not admit information bindings.");

        public Task<IReadOnlyList<RuntimeToolReference>> DeferredBoundToolsAsync(ResolvedRuntimeAgent agent, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RuntimeToolReference>>([]);
    }

    private sealed class UsageReportingModel : IChatClientResolver, IChatClient
    {
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Fixture response"))
            {
                FinishReason = ChatFinishReason.Stop,
                Usage = new UsageDetails { InputTokenCount = 12, OutputTokenCount = 4, TotalTokenCount = 16 }
            });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    [TestMethod]
    public async Task RoutingInvokeExecutesTheSelectedAgentThroughAwpWorker()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            AwpTestWorker.Configure(builder);
        });
        using var client = factory.CreateClient();
        await using var worker = await AwpTestWorker.StartAsync(factory);

        using var response = await client.PostAsJsonAsync("/api/routing/invoke", new RouteAndExecuteRequest("Explain dependency injection."));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var routed = await response.Content.ReadFromJsonAsync<RouteAndExecuteResponse>();
        Assert.IsNotNull(routed);
        Assert.IsFalse(string.IsNullOrWhiteSpace(routed.AgentName));
        Assert.IsFalse(string.IsNullOrWhiteSpace(routed.Output));
        var runs = await client.GetFromJsonAsync<RuntimeRunPageResponse>("/api/runtime/runs?top=100");
        Assert.IsNotNull(runs);
        Assert.IsTrue(runs.Value.Any(run => run.Status.State == RuntimeRunState.Succeeded));
    }

    [TestMethod]
    public async Task RuntimeRunDeleteApiRequiresTerminalStateAndCurrentETag()
    {
        var queue = new TestRuntimeRunQueue();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IRuntimeRunQueue>();
                services.AddSingleton<IRuntimeRunQueue>(queue);
            });
        });
        using var client = factory.CreateClient();
        var agent = await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert");
        Assert.IsNotNull(agent);
        using var createdResponse = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new RuntimeAgentReference(agent.Metadata.Name, agent.Generation),
            Input = Input("delete me"),
            Origin = RuntimeRunOrigin.Api
        });
        var created = await createdResponse.Content.ReadFromJsonAsync<RuntimeRun>();
        Assert.IsNotNull(created);
        var createdETag = createdResponse.Headers.ETag?.Tag;
        Assert.IsNotNull(createdETag);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.DeleteAsync($"/api/runtime/runs/{created.Id}")).StatusCode);
        using var pendingDelete = new HttpRequestMessage(HttpMethod.Delete, $"/api/runtime/runs/{created.Id}");
        pendingDelete.Headers.TryAddWithoutValidation("If-Match", createdETag);
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.SendAsync(pendingDelete)).StatusCode);

        using var cancel = await client.PostAsync($"/api/runtime/runs/{created.Id}/cancel", null);
        var currentETag = cancel.Headers.ETag?.Tag;
        Assert.IsNotNull(currentETag);
        using var staleDelete = new HttpRequestMessage(HttpMethod.Delete, $"/api/runtime/runs/{created.Id}");
        staleDelete.Headers.TryAddWithoutValidation("If-Match", createdETag);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.SendAsync(staleDelete)).StatusCode);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/runtime/runs/{created.Id}");
        delete.Headers.TryAddWithoutValidation("If-Match", currentETag);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.SendAsync(delete)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync($"/api/runtime/runs/{created.Id}")).StatusCode);
    }

    [TestMethod]
    public void HttpPayloadCaptureIsRejectedOutsideDevelopment()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Observability:GenAI:HttpPayloadCapture:Enabled", "true");
        });

        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClient());

        StringAssert.Contains(exception.Message, "Development environment");
    }

    private static RuntimeRunInput Input(string prompt, string? context = null) => new()
    {
        Messages = [new RuntimeRunMessage(RuntimeMessageRole.User, prompt)],
        Context = context
    };

    private sealed class TestAgentRuntimePreparationService : IAgentRuntimePreparationService
    {
        public ResourceScopeRef? PreparedScopeRef { get; private set; }

        public Task<PreparedAgentRuntime> PrepareAsync(
            ResourceNamespace resourceNamespace,
            string agentName,
            long generation,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PreparedAgentRuntime(string.Empty, $"{agentName}--{generation:000000}", "Ready"));

        public Task<PreparedAgentRuntime> PrepareAsync(
            ResourceNamespace resourceNamespace,
            string agentName,
            ResourceScopeRef? scopeRef,
            long generation,
            CancellationToken cancellationToken)
        {
            PreparedScopeRef = scopeRef;
            return PrepareAsync(resourceNamespace, agentName, generation, cancellationToken);
        }
    }

    private sealed class RuntimeFixture : IAsyncDisposable
    {
        private readonly string directory;
        private readonly ServiceProvider provider;
        public RuntimeRunService Service { get; }
        public IRuntimeRunStore Store { get; }
        public IRuntimeExecutionStateStore ExecutionStates => provider.GetRequiredService<IRuntimeExecutionStateStore>();
        public TestRuntimeRunQueue Queue { get; }
        public TestRuntimeAgentAccess AgentAccess { get; }
        public TestAgentRuntimePreparationService Preparation { get; }
        public string AgentId { get; }
        public ResourceScopeRef AgentScopeRef { get; }

        private RuntimeFixture(string directory, ServiceProvider provider, RuntimeRunService service, IRuntimeRunStore store,
            TestRuntimeRunQueue queue, TestRuntimeAgentAccess agentAccess, TestAgentRuntimePreparationService preparation,
            string agentId, ResourceScopeRef agentScopeRef)
        {
            this.directory = directory;
            this.provider = provider;
            Service = service;
            Store = store;
            Queue = queue;
            AgentAccess = agentAccess;
            Preparation = preparation;
            AgentId = agentId;
            AgentScopeRef = agentScopeRef;
        }

        public static async Task<RuntimeFixture> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"agentstration-runtime-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<CurrentRequestContext>();
            services.AddSingleton<ICurrentRequestContext>(provider => provider.GetRequiredService<CurrentRequestContext>());
            services.AddSingleton<IRequestContextScopeFactory>(provider => provider.GetRequiredService<CurrentRequestContext>());
            services.AddSqliteControlPlane($"Data Source={Path.Combine(directory, "management.db")}");
            services.AddSingleton<IResourceAccessPolicyService, AllowAccessPolicies>();
            services.AddSingleton<IRuntimeAgentResolver, ResourceRuntimeAgentResolver>();
            services.AddSqliteRuntimeRuns($"Data Source={Path.Combine(directory, "runtime.db")}");
            var queue = new TestRuntimeRunQueue();
            services.AddSingleton(queue);
            services.AddSingleton<IRuntimeRunQueue>(queue);
            services.AddSingleton<IRuntimeRunExecutionScope, TestRuntimeRunExecutionScope>();
            var preparation = new TestAgentRuntimePreparationService();
            services.AddSingleton<IAgentRuntimePreparationService>(preparation);
            var agentAccess = new TestRuntimeAgentAccess();
            services.AddSingleton<IRuntimeAgentAccessValidator>(agentAccess);
            services.AddSingleton<RuntimeRunStateManager>();
            services.AddSingleton<RuntimeRunService>();
            var provider = services.BuildServiceProvider();
            using var requestScope = provider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var management = provider.GetRequiredService<IResourceStore>();
            var store = provider.GetRequiredService<IRuntimeRunStore>();
            await management.InitializeAsync(default);
            await store.InitializeAsync(default);

            const string agentId = "sql-expert";
            const string revisionId = "sql-expert--000001";
            var agent = await management.PutAsync(Agent(agentId), null, true, default);
            await management.CreateImmutableAsync(Revision(revisionId, agentId, agent.Value.Uid), default);
            return new RuntimeFixture(directory, provider, provider.GetRequiredService<RuntimeRunService>(), store,
                queue, agentAccess, preparation, agentId,
                agent.Value.ScopeRef ?? throw new InvalidOperationException("The test Agent must have an owner scope."));
        }

        public IDisposable PushSystem() =>
            provider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();

        public Task<StoredRuntimeRun> CreateRunAsync() => Service.CreateAsync(TestScope, new RuntimeAgentReference(AgentId, 3), Input("test prompt"), new RuntimeExecutionOptions(), RuntimeRunOrigin.Api, "test", default);

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        private static AgentResource Agent(string id) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new ResourceMetadata { Name = "sql-expert" },
            Generation = 3,
            Definition = new AgentProperties
            {
                DisplayName = "SQL Expert",
                Instructions = "Test",
                ModelProfile = new ResourceReference("reasoning-default")
            }
        };

        private static AgentRevision Revision(string id, string agentId, Guid agentUid) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentRevision,
            Metadata = new ResourceMetadata { Name = "sql-expert--000001" },
            AgentUid = agentUid,
            AgentName = agentId,
            AgentVersion = 3,
            DefinitionHash = "hash",
            CreatedAt = DateTimeOffset.UtcNow,
            ProvisioningState = ProvisioningState.Succeeded,
            Definition = new ResolvedAgentDefinition
            {
                AgentId = agentUid,
                AgentKey = "sql-expert",
                DisplayName = "SQL Expert",
                Description = "Test",
                AgentVersion = 3,
                EffectiveInstructions = "Test",
                ModelProfileName = "reasoning-default",
                RuntimeProfileName = "maf-builtin",
                EffectiveToolNames = [],
                MiddlewareIds = [],
                ContextProviderIds = [],
                Capabilities = [],
                Handler = "prompt-agent",
                DefinitionHash = "hash"
            }
        };

    }

    private sealed class TestRuntimeRunExecutionScope : IRuntimeRunExecutionScope
    {
        public ValueTask ValidateAsync(RuntimeRunScope scope, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public IDisposable Enter(RuntimeRunScope scope) => new EmptyScope();

        private sealed class EmptyScope : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class AllowAccessPolicies : IResourceAccessPolicyService
    {
        public Task<IReadOnlyList<ResourceAccessPolicyResponse>> ListAsync(ResourceScopeRef ownerScopeRef,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ResourceAccessPolicyResponse>>([]);

        public Task<ResourceAccessPolicyResponse?> GetAsync(Guid resourceUid,
            CancellationToken cancellationToken) =>
            Task.FromResult<ResourceAccessPolicyResponse?>(null);

        public Task<ResourceAccessPolicyResponse> PutAsync(ResourceAccessPolicy policy, string? ifMatch,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(Guid resourceUid, string? ifMatch,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ResourceAccessDecision> EvaluateAsync(ResourceAccessIdentity resource,
            ResourceScopeRef consumerScopeRef, ResourceAccessAction action, CancellationToken cancellationToken) =>
            Task.FromResult(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.ExactGrant));
    }

    private sealed class TestRuntimeAgentAccess : IRuntimeAgentAccessValidator
    {
        public bool Allow { get; set; } = true;
        public ResourceScopeRef? ConsumerScopeRef { get; private set; }

        public Task ValidateUseAsync(ResolvedRuntimeAgent agent, ResourceScopeRef consumerScopeRef,
            CancellationToken cancellationToken)
        {
            ConsumerScopeRef = consumerScopeRef;
            if (!Allow) throw new RuntimeAgentResolutionException("agent_not_found", "Agent was not found.");
            return Task.CompletedTask;
        }
    }

    private sealed class TestRuntimeRunQueue : IRuntimeRunQueue
    {
        public List<RuntimeRunQueueItem> Enqueued { get; } = [];
        public ValueTask EnqueueAsync(RuntimeRunQueueItem run, CancellationToken cancellationToken)
        {
            Enqueued.Add(run);
            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<RuntimeRunQueueItem> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private static RuntimeRunScope TestScope { get; } = new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        new(Guid.Parse("22222222-2222-2222-2222-222222222222")),
        Guid.Parse("33333333-3333-3333-3333-333333333333"));
}
