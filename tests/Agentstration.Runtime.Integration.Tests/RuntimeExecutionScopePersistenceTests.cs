using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed partial class RuntimeExecutionScopePersistenceTests
{
    [TestMethod]
    public async Task RunsEventsAndTechnicalStateAreIsolatedByExactScope()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"agentstration-runtime-scope-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSqliteRuntimeRuns($"Data Source={databasePath};Pooling=False");
        await using var provider = services.BuildServiceProvider();
        try
        {
            var runs = provider.GetRequiredService<IRuntimeRunStore>();
            var states = provider.GetRequiredService<IRuntimeExecutionStateStore>();
            var assignments = provider.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            await runs.InitializeAsync(default);
            await assignments.InitializeAsync(default);
            var tenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
            var workspaceId = new WorkspaceId(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));
            var principalId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
            var scopes = new[]
            {
                RuntimeRunScope.Instance(principalId),
                RuntimeRunScope.Tenant(tenantId, principalId),
                RuntimeRunScope.Workspace(tenantId, workspaceId, principalId)
            };

            foreach (var scope in scopes)
            {
                var run = Run(scope, "run-shared");
                await runs.CreateAsync(run, default);
                await runs.AppendEventAsync(new RuntimeRunEvent
                {
                    ScopeRef = scope.ScopeRef,
                    EventId = Guid.NewGuid(),
                    RunId = run.Id,
                    Kind = RuntimeRunEventKind.RunCreated,
                    Timestamp = run.Status.CreatedAt
                }, default);
                await states.StoreAsync(new RuntimeExecutionState(
                    scope.ScopeRef,
                    run.Id,
                    "test",
                    "state-shared",
                    JsonSerializer.SerializeToElement(new { scope = scope.ScopeRef.Value }),
                    run.Status.CreatedAt), default);
                await assignments.CreateAsync(new RuntimeWorkerAssignment
                {
                    WorkspaceId = scope.WorkspaceId,
                    ScopeRef = scope.ScopeRef,
                    TenantId = scope.TenantId,
                    Id = new RuntimeAssignmentId(Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd")),
                    TargetRunId = run.Id,
                    RuntimeCapability = "test-runtime",
                    RuntimeCapabilityVersion = "1.0",
                    ExecutionMaterialVersion = "1.0",
                    ExecutionMaterialId = $"material:{scope.ScopeRef.Value}",
                    ExecutionMaterialDigest = $"digest:{scope.ScopeRef.Value}",
                    CreatedAt = run.Status.CreatedAt,
                    UpdatedAt = run.Status.CreatedAt
                }, default);
            }

            foreach (var scope in scopes)
            {
                var stored = await runs.GetExactAsync(scope.ScopeRef, "run-shared", default);
                var events = await runs.ListEventsExactAsync(scope.ScopeRef, "run-shared", 0, default);
                var state = await states.GetExactAsync(scope.ScopeRef, "run-shared", "test", "state-shared", default);
                var assignment = await assignments.GetExactAsync(
                    scope.ScopeRef,
                    new RuntimeAssignmentId(Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd")),
                    default);

                Assert.IsNotNull(stored);
                Assert.AreEqual("agentstration.io/v1", stored.Value.ApiVersion);
                Assert.AreEqual(scope.ScopeRef, stored.Value.ExecutionScopeRef);
                Assert.HasCount(1, events);
                Assert.AreEqual(scope.ScopeRef, events[0].ScopeRef);
                Assert.IsNotNull(state);
                Assert.AreEqual(scope.ScopeRef, state.ScopeRef);
                Assert.IsNotNull(assignment);
                Assert.AreEqual(scope.ScopeRef, assignment.Value.ExecutionScopeRef);
            }
        }
        finally
        {
            if (File.Exists(databasePath)) File.Delete(databasePath);
        }
    }

    [TestMethod]
    public async Task OperationalIdentityQueryFiltersNativeUidNamespaceScopeGenerationAndHashBeforeLimit()
    {
        var path = Path.Combine(Path.GetTempPath(), $"operations-runtime-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSqliteRuntimeRuns($"Data Source={path};Pooling=False");
        await using var provider = services.BuildServiceProvider();
        try
        {
            var store = provider.GetRequiredService<IRuntimeRunStore>();
            await store.InitializeAsync(default);
            var scope = RuntimeRunScope.Workspace(Guid.NewGuid(), new(Guid.NewGuid()), Guid.NewGuid());
            var uid = Guid.NewGuid(); var revision = Guid.NewGuid();
            var deployment = new RuntimeDeploymentReference(Guid.NewGuid(), Guid.NewGuid(), scope.ScopeRef, ResourceNamespace.Default, "production");
            var root = Run(scope, "own") with
            {
                Properties = Run(scope, "own").Properties with
                { Agent = new("same-name", 2) { ResourceUid = uid, RevisionUid = revision, ScopeRef = ResourceScopeRef.Instance, DefinitionHash = "attested", Deployment = deployment } }
            };
            await store.CreateAsync(root, default);
            for (var index = 0; index < 10; index++)
            {
                var agent = root.Properties.Agent;
                var foreign = root with { Id = $"newer-{index}", Name = $"newer-{index}", Status = root.Status with { CreatedAt = root.Status.CreatedAt.AddMinutes(index + 1) } };
                foreign = index switch
                {
                    0 => foreign with { Properties = foreign.Properties with { Agent = agent with { ResourceUid = Guid.NewGuid() } } },
                    1 => foreign with { Properties = foreign.Properties with { Agent = agent with { Namespace = ResourceNamespace.Parse("other") } } },
                    2 => foreign with { Properties = foreign.Properties with { Agent = agent with { ScopeRef = scope.ScopeRef } } },
                    3 => foreign with { Properties = foreign.Properties with { Agent = agent with { Version = 1 } } },
                    4 => foreign with { Properties = foreign.Properties with { Agent = agent with { DefinitionHash = "different" } } },
                    5 => foreign with { Scope = scope with { LogicalScopeRef = ResourceScopeRef.Instance } },
                    6 => foreign with { Properties = foreign.Properties with { Agent = agent with { RevisionUid = Guid.NewGuid() } } },
                    7 => foreign with { Properties = foreign.Properties with { Agent = agent with { Deployment = deployment with { Uid = Guid.NewGuid() } } } },
                    8 => foreign with { Properties = foreign.Properties with { Agent = agent with { Deployment = deployment with { ConfigurationId = Guid.NewGuid() } } } },
                    _ => foreign with { Properties = foreign.Properties with { Agent = new("same-name", 2) } }
                };
                await store.CreateAsync(foreign, default);
            }
            var result = await store.ListByIdentityAsync(new(scope.ScopeRef, ResourceScopeRef.Instance, ResourceNamespace.Default,
                uid, revision, 2, DateTimeOffset.MinValue, 1, scope.ScopeRef, "attested")
            { DeploymentUid = deployment.Uid, DeploymentConfigurationId = deployment.ConfigurationId }, default);
            Assert.HasCount(1, result); Assert.AreEqual("own", result[0].Value.Id);
            Assert.IsEmpty(await store.ListByIdentityAsync(new(ResourceScopeRef.Instance, ResourceScopeRef.Instance,
                ResourceNamespace.Default, uid, revision, 2, DateTimeOffset.MinValue), default));
        }
        finally { File.Delete(path); }
    }
}
