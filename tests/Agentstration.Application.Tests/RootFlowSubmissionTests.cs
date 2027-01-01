using System.Text.Json;
using Agentstration.Application.Work;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;
using Agentstration.Work.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Application.Tests;

[TestClass]
public sealed class RootFlowSubmissionTests
{
    private static readonly FlowRunScope Scope = new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        new WorkspaceId(Guid.Parse("22222222-2222-2222-2222-222222222222")),
        Guid.Parse("33333333-3333-3333-3333-333333333333"));

    [TestMethod]
    public async Task RepeatedSubmissionRecoversOneWorkItemAndOneRootRun()
    {
        await using var fixture = await Fixture.CreateAsync();
        var command = Command("daily-news", JsonSerializer.SerializeToElement(new { topic = "ai" }));

        var first = await fixture.Submissions.SubmitAsync(command, default);
        var second = await fixture.Submissions.SubmitAsync(command, default);

        Assert.AreEqual(first.WorkItem.Value.Id, second.WorkItem.Value.Id);
        Assert.AreEqual(first.FlowRun.Run.Id, second.FlowRun.Run.Id);
        Assert.IsFalse(first.Recovered);
        Assert.IsTrue(second.Recovered);
        Assert.HasCount(1, (await fixture.Repository.QueryAsync(new WorkItemQuery(Scope.WorkspaceId, Scope.PrincipalId), default)).Items);
        Assert.AreEqual(Scope.PrincipalId, first.WorkItem.Value.OwnerPrincipalId);
        Assert.HasCount(1, fixture.Runs.RunIds.Distinct(StringComparer.Ordinal));
        Assert.IsNull(first.FlowRun.Run.ParentFlowRunId);
        Assert.IsNull(first.FlowRun.Run.RootFlowRunId);
        Assert.AreEqual(0, first.FlowRun.Run.NestingDepth);
        Assert.AreEqual(FlowInvocationOrigin.Api, first.FlowRun.Run.InvocationOrigin);
        Assert.AreEqual("api-user", first.FlowRun.Run.CallerId);
        Assert.AreEqual("request-42", first.FlowRun.Run.CausationId);
        Assert.AreEqual(first.WorkItem.Value.Id.Value.ToString("D"), first.FlowRun.Run.WorkItemResourceId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueuedWorkerCanCreateToolFlowBeforeSubmitterWithTheSameDeadlineAndOwner(bool deferred)
    {
        await using var fixture = await Fixture.CreateAsync();
        var deadline = DateTimeOffset.UnixEpoch.AddMinutes(2);
        var owner = deferred ? new ToolInvocationOwner(Scope.ScopeRef, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), deadline) : null;
        var command = Command("tool-flow", JsonSerializer.SerializeToElement(new { })) with
        {
            Origin = FlowInvocationOrigin.Agent,
            ToolInvocationOwner = owner,
            ToolExecutionDeadline = deadline
        };
        fixture.Execution.OnConfirmedAsync = async (request, token) =>
        {
            var runId = request.Metadata[RootFlowSubmissionService.RootRunIdMetadata];
            var first = await fixture.Submissions.EnsureQueuedRunAsync(request, runId, request.Inputs[0].Structured!.Value, token);
            Assert.AreEqual(owner, first.Run.ToolInvocationOwner);
            Assert.AreEqual(deadline, first.Run.ToolExecutionDeadline);
        };

        var result = await fixture.Submissions.SubmitAsync(command, default);

        Assert.HasCount(1, fixture.Runs.RunIds);
        Assert.HasCount(2, fixture.Runs.Requests);
        Assert.IsTrue(fixture.Runs.Requests.All(request => request.ToolInvocationOwner == owner && request.ToolExecutionDeadline == deadline));
        Assert.AreEqual(owner, result.FlowRun.Run.ToolInvocationOwner);
        Assert.AreEqual(deadline, result.FlowRun.Run.ToolExecutionDeadline);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueuedRunUsesAdmittedProcessorSelectionAndIgnoresLegacyWorkMetadata(bool withOverrides)
    {
        var selection = withOverrides ? new ModelInputOverrides { DisabledRules = ["builtin.url"] } : null;
        await using var fixture = await Fixture.CreateAsync(overrideAdmission: new ApprovingOverrideAdmission());
        var command = Command("compare", JsonSerializer.SerializeToElement(new { })) with
        {
            ModelInputOverrides = selection,
            PersistModelInputBeforeReplacement = withOverrides
        };
        fixture.Execution.OnConfirmedAsync = async (request, token) =>
        {
            var runId = request.Metadata[RootFlowSubmissionService.RootRunIdMetadata];
            var metadata = new Dictionary<string, string>(request.Metadata)
            {
                ["flowInvocation.modelInputOverrides"] = JsonSerializer.Serialize(new ModelInputOverrides { DisabledRules = ["builtin.uuid"] }),
                ["flowInvocation.persistModelInputBeforeReplacement"] = (!withOverrides).ToString()
            };
            await fixture.Submissions.EnsureQueuedRunAsync(request with { Metadata = metadata }, runId,
                request.Inputs[0].Structured!.Value, token);
        };

        await fixture.Submissions.SubmitAsync(command, default);
        Assert.HasCount(2, fixture.Runs.Requests);
        Assert.IsTrue(fixture.Runs.Requests.All(request => request.ModelInputOverrides == selection));
        Assert.IsTrue(fixture.Runs.Requests.All(request => request.PersistModelInputBeforeReplacement == withOverrides));
    }

    [TestMethod]
    public async Task ReusingIdempotencyKeyWithDifferentInputIsRejected()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Submissions.SubmitAsync(Command("same", JsonSerializer.SerializeToElement(new { value = 1 })), default);

        var exception = await Assert.ThrowsExactlyAsync<WorkValidationException>(() =>
            fixture.Submissions.SubmitAsync(Command("same", JsonSerializer.SerializeToElement(new { value = 2 })), default));

        Assert.AreEqual("flow_invocation_idempotency_conflict", exception.Code);
    }

    [TestMethod]
    public async Task SubmissionResolvesActiveTargetToImmutableVersionAndPersistsCausality()
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.Submissions.SubmitAsync(Command("immutable", JsonSerializer.SerializeToElement(new { })), default);

        Assert.IsFalse(result.WorkItem.Value.Flow!.UseActiveVersion);
        Assert.AreEqual("2.1.0", result.WorkItem.Value.Flow.Version);
        Assert.AreEqual("Api", result.WorkItem.Value.Metadata[RootFlowSubmissionService.OriginMetadata]);
        Assert.AreEqual("api-user", result.WorkItem.Value.Metadata[RootFlowSubmissionService.CallerMetadata]);
        Assert.AreEqual("request-42", result.WorkItem.Value.Metadata[RootFlowSubmissionService.CausationMetadata]);
        Assert.AreEqual("immutable", result.WorkItem.Value.Metadata[RootFlowSubmissionService.IdempotencyMetadata]);
        Assert.AreEqual(1, fixture.Targets.ResolutionCount);
        Assert.AreEqual(2, result.WorkItem.Value.Inputs.Count);
        Assert.AreEqual(JsonValueKind.Object, result.WorkItem.Value.Inputs[0].Structured!.Value.ValueKind);
    }

    [TestMethod]
    public async Task TriggerCanPreserveItsOccurrenceWorkItemIdentity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var occurrenceId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var triggerUid = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var command = Command("occurrence", JsonSerializer.SerializeToElement(new { })) with
        {
            Origin = FlowInvocationOrigin.Trigger,
            Trigger = FlowRunTrigger.Schedule,
            WorkItemId = new WorkItemId(occurrenceId),
            VerifiedOrigin = new(new(InitiatorKind.Trigger, triggerUid), new(InitiatorKind.Trigger, occurrenceId), [])
        };

        var result = await fixture.Submissions.SubmitAsync(command, default);

        Assert.AreEqual(occurrenceId, result.WorkItem.Value.Id.Value);
        Assert.AreEqual($"flowrun-root-{occurrenceId:N}", result.FlowRun.Run.Id);
        Assert.AreEqual(new InitiatorIdentity(InitiatorKind.Trigger, triggerUid), result.WorkItem.Value.VerifiedOrigin?.Identity);
        Assert.AreEqual(new InitiatorRun(InitiatorKind.Trigger, occurrenceId), result.WorkItem.Value.VerifiedOrigin?.Occurrence);
    }

    [TestMethod]
    public async Task TriggerWithoutVerifiedOriginCannotInheritTheSubmittingPrincipal()
    {
        await using var fixture = await Fixture.CreateAsync();
        var command = Command("unverified-occurrence", JsonSerializer.SerializeToElement(new { })) with
        {
            Origin = FlowInvocationOrigin.Trigger,
            Trigger = FlowRunTrigger.Schedule
        };
        var failure = await Assert.ThrowsExactlyAsync<WorkValidationException>(() => fixture.Submissions.SubmitAsync(command, default));
        Assert.AreEqual("work_origin_invalid", failure.Code);
    }

    [TestMethod]
    public async Task LogicalAdministrationScopeWinsOverPhysicalOperationalWorkspaceScope()
    {
        var logicalScope = Scope with { LogicalScopeRef = ResourceScopeRef.Instance };
        await using var fixture = await Fixture.CreateAsync([
            new ScopeAccessor(Scope),
            new ScopeAccessor(logicalScope)
        ]);

        var result = await fixture.Submissions.SubmitAsync(
            Command("logical-scope", JsonSerializer.SerializeToElement(new { })), default);

        Assert.AreEqual(ResourceScopeRef.Instance, fixture.Authorizer.LastScope?.LogicalScopeRef);
        Assert.AreEqual(ResourceScopeRef.Instance, result.FlowRun.Run.Scope.LogicalScopeRef);
        Assert.AreEqual(ResourceScopeRef.Instance, fixture.Execution.LastRequest?.ExecutionScope?.LogicalScopeRef);
        Assert.AreEqual(Scope.ScopeRef, result.WorkItem.Value.ExecutionScopeRef);
    }

    [TestMethod]
    public async Task ScopeIsAuthorizedAndCannotBeSuppliedThroughInvocationInput()
    {
        await using var fixture = await Fixture.CreateAsync();
        var otherWorkspace = new WorkspaceId(Guid.NewGuid());

        var exception = await Assert.ThrowsExactlyAsync<WorkValidationException>(() => fixture.Submissions.SubmitAsync(
            Command("wrong-scope", JsonSerializer.SerializeToElement(new { tenantId = Guid.NewGuid(), workspaceId = otherWorkspace.Value })) with
            {
                WorkspaceId = otherWorkspace
            }, default));

        Assert.AreEqual("flow_invocation_scope_mismatch", exception.Code);
        Assert.AreEqual(0, fixture.Authorizer.CallCount);
    }

    private static SubmitRootFlowCommand Command(string key, JsonElement input) => new(
        Scope.WorkspaceId,
        new FlowReference(new FlowId("news")),
        input,
        FlowInvocationOrigin.Api,
        "api-user",
        FlowRunTrigger.Api,
        key,
        "request-42",
        "correlation-42",
        WorkInputs: [new WorkInput("visible request")]);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string directory;
        private readonly ServiceProvider provider;

        private Fixture(string directory, ServiceProvider provider, IWorkItemRepository repository, RootFlowSubmissionService submissions, TargetResolver targets, RunGateway runs, Authorizer authorizer, ExecutionGateway execution)
        {
            this.directory = directory;
            this.provider = provider;
            Repository = repository;
            Submissions = submissions;
            Targets = targets;
            Runs = runs;
            Authorizer = authorizer;
            Execution = execution;
        }

        public IWorkItemRepository Repository { get; }
        public RootFlowSubmissionService Submissions { get; }
        public TargetResolver Targets { get; }
        public RunGateway Runs { get; }
        public Authorizer Authorizer { get; }
        public ExecutionGateway Execution { get; }

        public static async Task<Fixture> CreateAsync(IReadOnlyList<IWorkExecutionScopeAccessor>? accessors = null,
            IModelInputOverrideAdmission? overrideAdmission = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"agentstration-root-flow-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var services = new ServiceCollection();
            services.AddSqliteWorkPlane($"Data Source={Path.Combine(directory, "work.db")};Pooling=False");
            var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IWorkItemRepository>();
            await repository.InitializeAsync(default);
            var execution = new ExecutionGateway();
            accessors ??= [new ScopeAccessor(Scope)];
            var work = new WorkItemService(repository, execution, TimeProvider.System, NullLogger<WorkItemService>.Instance, [], accessors);
            var targets = new TargetResolver();
            var runs = new RunGateway();
            var authorizer = new Authorizer();
            var submissions = new RootFlowSubmissionService(work, repository, targets, runs, authorizer, accessors, overrideAdmission);
            return new(directory, provider, repository, submissions, targets, runs, authorizer, execution);
        }

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private sealed class ScopeAccessor(FlowRunScope scope) : IWorkExecutionScopeAccessor
    {
        public FlowRunScope Current => scope;
    }

    private sealed class Authorizer : IRootFlowSubmissionAuthorizer
    {
        public int CallCount { get; private set; }
        public FlowRunScope? LastScope { get; private set; }
        public Task AuthorizeAsync(FlowRunScope scope, CancellationToken cancellationToken)
        {
            CallCount++;
            LastScope = scope;
            return Task.CompletedTask;
        }
    }

    private sealed class TargetResolver : IRootFlowTargetResolver
    {
        public int ResolutionCount { get; private set; }
        public Task<ResolvedRootFlowTarget> ResolveAsync(FlowRunScope scope, FlowReference target, JsonElement input, CancellationToken cancellationToken)
        {
            ResolutionCount++;
            return Task.FromResult(new ResolvedRootFlowTarget(new FlowReference(target.FlowId, "2.1.0", false, target.FlowId.Namespace)));
        }
    }

    private sealed class ApprovingOverrideAdmission : IModelInputOverrideAdmission
    {
        public Task<ModelInputOverrides?> AdmitAsync(ModelInputOverrides? requested, ExactExecutionScope execution,
            ResourceScopeRef policyScope, bool delegated, CancellationToken cancellationToken) =>
            Task.FromResult(requested);
    }

    private sealed class RunGateway : IRootFlowRunGateway
    {
        private readonly Dictionary<string, RootFlowRunResult> runs = new(StringComparer.Ordinal);
        public IReadOnlyCollection<string> RunIds => runs.Keys;
        public List<RootFlowRunRequest> Requests { get; } = [];

        public Task<RootFlowRunResult> EnsureAsync(RootFlowRunRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (!runs.TryGetValue(request.RunId, out var result))
            {
                var version = new FlowVersion(ResourceScopeRef.Workspace(request.Scope.WorkspaceId.Value), request.Target.FlowId, request.Target.Version!, null,
                    new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "assistant")), new Dictionary<string, string>(), DateTimeOffset.UtcNow);
                var run = new FlowRun
                {
                    WorkspaceId = request.Scope.WorkspaceId,
                    Id = request.RunId,
                    FlowId = request.Target.FlowId,
                    FlowVersion = request.Target.Version!,
                    Trigger = request.Trigger,
                    InvocationOrigin = request.Origin,
                    CallerId = request.CallerId,
                    CausationId = request.CausationId,
                    IdempotencyKey = request.IdempotencyKey,
                    CorrelationId = request.CorrelationId,
                    WorkItemResourceId = request.WorkItemId.Value.ToString("D"),
                    ParentFlowRunId = request.ParentFlowRunId,
                    ToolInvocationOwner = request.ToolInvocationOwner,
                    ToolExecutionDeadline = request.ToolExecutionDeadline,
                    Scope = request.Scope,
                    Input = request.Input.Clone(),
                    CreatedAt = DateTimeOffset.UtcNow,
                    DefinitionSnapshot = version
                };
                result = new(run, "\"1\"");
                runs.Add(request.RunId, result);
            }
            return Task.FromResult(result);
        }
    }

    private sealed class ExecutionGateway : IWorkExecutionGateway
    {
        public WorkExecutionRequest? LastRequest { get; private set; }
        public Func<WorkExecutionRequest, CancellationToken, Task>? OnConfirmedAsync { get; set; }

        public Task<WorkExecutionAccepted> RequestExecutionAsync(WorkExecutionRequest request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new WorkExecutionAccepted(WorkExecutionId.New(), null, DateTimeOffset.UtcNow, Guid.NewGuid()));
        }

        public Task ConfirmQueuedAsync(WorkExecutionAccepted accepted, CancellationToken cancellationToken) =>
            OnConfirmedAsync?.Invoke(LastRequest!, cancellationToken) ?? Task.CompletedTask;
    }
}
