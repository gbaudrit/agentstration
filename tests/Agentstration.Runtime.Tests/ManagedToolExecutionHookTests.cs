using System.Text.Json;
using Agentstration.Infrastructure.Runtime;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Tools;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class ManagedToolExecutionHookTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly WorkspaceId Workspace = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));

    [TestMethod]
    public async Task ValidationOnlyChecksGovernanceWithoutProviderCallsOrLifecycleWrites()
    {
        var calls = 0;
        var sink = new RecordingSink();
        var invoker = new DelegateInvoker((_, _) => { calls++; return ValueTask.FromResult<JsonElement?>(null); });
        var denied = new ToolExecutionPipeline(invoker, [],
            new ManagementToolExecutionHookResolver(new HookResourceStore([Hook()]), new TestScopeResolver()), [sink], TimeProvider.System);
        var error = await Assert.ThrowsAsync<ToolExecutionDeniedException>(() => denied.ValidateAsync(Context(), default).AsTask());
        Assert.AreEqual("managed_hook_denied", error.Code);
        var allowed = new ToolExecutionPipeline(invoker, [],
            new ManagementToolExecutionHookResolver(new HookResourceStore([]), new TestScopeResolver()), [sink], TimeProvider.System);
        await allowed.ValidateAsync(Context(), default);
        Assert.AreEqual(0, calls);
        Assert.HasCount(0, sink.Events);
    }

    [TestMethod]
    [DataRow("lookup")]
    [DataRow("notes_docs_recall")]
    public async Task MatchingManagedDenyHookStopsProviderAndPreservesConfiguredDiagnostic(string callableName)
    {
        var providerCalls = 0;
        var lifecycle = new RecordingSink();
        var pipeline = new ToolExecutionPipeline(
            new DelegateInvoker((_, _) =>
            {
                providerCalls++;
                return ValueTask.FromResult<JsonElement?>(null);
            }),
            [],
            new ManagementToolExecutionHookResolver(new HookResourceStore([Hook()]), new TestScopeResolver()),
            [lifecycle],
            TimeProvider.System);

        var exception = await Assert.ThrowsExactlyAsync<ToolExecutionDeniedException>(
            () => pipeline.ExecuteAsync(Context() with { ToolName = callableName }, default).AsTask());

        Assert.AreEqual("managed_hook_denied", exception.Code);
        Assert.AreEqual("Managed policy blocked this call.", exception.Message);
        Assert.StartsWith("managed:", exception.HookId, StringComparison.Ordinal);
        Assert.AreEqual(0, providerCalls);
        var governance = Assert.IsInstanceOfType<ToolExecutionGovernanceEvaluated>(lifecycle.Events[^2]);
        Assert.HasCount(1, governance.Evaluations);
        var evaluation = governance.Evaluations[0];
        Assert.AreEqual(ToolExecutionHookSource.Managed, evaluation.Hook.Source);
        Assert.AreEqual("default/ToolExecutionHook/managed-deny", evaluation.Hook.ResourceId);
        Assert.AreEqual(1L, evaluation.Hook.ResourceGeneration);
        Assert.AreEqual(10, evaluation.Hook.Order);
        Assert.AreEqual(ToolExecutionHookEvaluationKind.Denied, evaluation.Decision);
        Assert.AreEqual("managed_hook_denied", evaluation.Code);
        var failed = Assert.IsInstanceOfType<ToolExecutionFailed>(lifecycle.Events[^1]);
        Assert.AreEqual(ToolExecutionFailureKind.Denied, failed.FailureKind);
        Assert.AreEqual("managed_hook_denied", failed.ErrorCode);
    }

    [TestMethod]
    public async Task ManagedHooksAreFilteredByWorkspaceTenantAndSelectors()
    {
        var providerCalls = 0;
        var resources = new[]
        {
            Hook() with { ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) },
            Hook() with
            {
                Metadata = new ResourceMetadata { Name = "other-tool" },
                Definition = Hook().Definition with
                {
                    Selector = Hook().Definition.Selector with { Tools = ["other"] }
                }
            },
            Hook() with
            {
                Metadata = new ResourceMetadata { Name = "disabled" },
                Definition = Hook().Definition with { Enabled = false }
            }
        };
        var pipeline = new ToolExecutionPipeline(
            new DelegateInvoker((_, _) =>
            {
                providerCalls++;
                return ValueTask.FromResult<JsonElement?>(null);
            }),
            [],
            new ManagementToolExecutionHookResolver(new HookResourceStore(resources), new TestScopeResolver()),
            [],
            TimeProvider.System);

        await pipeline.ExecuteAsync(Context(), default);
        await pipeline.ExecuteAsync(Context() with { WorkspaceId = null }, default);
        await pipeline.ExecuteAsync(Context() with { TenantId = Guid.NewGuid() }, default);

        Assert.AreEqual(3, providerCalls);
    }

    [TestMethod]
    public async Task ResolverFailureIsClassifiedAsHookFailureBeforeProviderInvocation()
    {
        var providerCalls = 0;
        var lifecycle = new RecordingSink();
        var pipeline = new ToolExecutionPipeline(
            new DelegateInvoker((_, _) =>
            {
                providerCalls++;
                return ValueTask.FromResult<JsonElement?>(null);
            }),
            [],
            new ManagementToolExecutionHookResolver(new FailingHookResourceStore(), new TestScopeResolver()),
            [lifecycle],
            TimeProvider.System);

        var exception = await Assert.ThrowsExactlyAsync<ToolExecutionHookException>(
            () => pipeline.ExecuteAsync(Context(), default).AsTask());

        Assert.AreEqual("hook-resolver", exception.HookId);
        Assert.AreEqual("resolve", exception.Phase);
        Assert.AreEqual(0, providerCalls);
        var failed = Assert.IsInstanceOfType<ToolExecutionFailed>(lifecycle.Events[^1]);
        Assert.AreEqual(ToolExecutionFailureKind.Hook, failed.FailureKind);
    }

    private static ToolExecutionHookResource Hook() => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolExecutionHook,
        Metadata = new ResourceMetadata { Name = "managed-deny" },
        ScopeRef = ResourceScopeRef.Workspace(Workspace.Value),
        Generation = 1,
        Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
        Definition = new ToolExecutionHookProperties
        {
            DisplayName = "Managed deny",
            Handler = ToolExecutionHookHandlers.Deny,
            Order = 10,
            Selector = new ToolExecutionHookSelector
            {
                Tools = ["lookup"],
                Providers = ["provider"],
                Agents = ["agent"]
            },
            Configuration = new Dictionary<string, JsonElement>
            {
                ["code"] = JsonSerializer.SerializeToElement("managed_hook_denied"),
                ["message"] = JsonSerializer.SerializeToElement("Managed policy blocked this call.")
            }
        }
    };

    private static ToolExecutionContext Context() => new()
    {
        OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
        ToolCallId = "logical-call",
        InvocationId = "attempt-1",
        ToolId = "lookup",
        ToolName = "lookup",
        ToolProviderId = "provider",
        TenantId = Tenant,
        WorkspaceId = Workspace,
        AgentId = "agent",
        RunId = "run-1"
    };

    private sealed class RecordingSink : IToolExecutionEventSink
    {
        public List<ToolExecutionLifecycleEvent> Events { get; } = [];

        public ValueTask PublishAsync(ToolExecutionLifecycleEvent executionEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(executionEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelegateInvoker(
        Func<ToolExecutionContext, CancellationToken, ValueTask<JsonElement?>> invoke) : IToolInvoker
    {
        public ValueTask<JsonElement?> InvokeAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            invoke(context, cancellationToken);
    }

    private sealed class HookResourceStore(IReadOnlyList<ToolExecutionHookResource> resources) : IResourceStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<StoredResource<T>?> GetAsync<T>(ResourceKey key, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException();
        public Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource =>
            Task.FromResult<IReadOnlyList<StoredResource<T>>>(resources
                .Where(resource => resource.Kind == kind && resource is T)
                .Skip(skip)
                .Take(take)
                .Select(resource => new StoredResource<T>((T)(Resource)resource, "etag", DateTimeOffset.UnixEpoch))
                .ToArray());
        public Task<StoredResource<T>> PutAsync<T>(T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException();
        public Task<StoredResource<T>> CreateImmutableAsync<T>(T resource, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException();
        public Task DeleteAsync(ResourceKey key, string? ifMatch, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FailingHookResourceStore : IResourceStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<StoredResource<T>?> GetAsync<T>(ResourceKey key, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException();
        public Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource =>
            Task.FromException<IReadOnlyList<StoredResource<T>>>(new InvalidOperationException("management store unavailable"));
        public Task<StoredResource<T>> PutAsync<T>(T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException();
        public Task<StoredResource<T>> CreateImmutableAsync<T>(T resource, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException();
        public Task DeleteAsync(ResourceKey key, string? ifMatch, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class TestScopeResolver : IResourceScopeResolver
    {
        public Task<ResolvedResourceScope?> ResolveAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken)
        {
            if (scopeRef.Kind != ResourceScopeKind.Workspace) return Task.FromResult<ResolvedResourceScope?>(null);
            var instance = new ResourceScope(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null);
            var tenant = new ResourceScope(2, ResourceScopeRef.Tenant(Tenant), ResourceScopeKind.Tenant, Tenant.ToString("D"), instance.Id);
            var workspace = new ResourceScope(3, scopeRef, ResourceScopeKind.Workspace, scopeRef.TargetKey, tenant.Id);
            return Task.FromResult<ResolvedResourceScope?>(new(workspace, [tenant, instance]));
        }
    }
}
