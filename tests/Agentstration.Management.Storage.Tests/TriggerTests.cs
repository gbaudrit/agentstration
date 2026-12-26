using System.Text.Json;
using Agentstration.Application.Work;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Triggers;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Security.Contracts;
using Agentstration.Triggers;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;
using Agentstration.Work.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class TriggerTests
{
    [TestMethod]
    public async Task TriggerCreateUpdateAndDisableUseEtagAndReconcileAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var scope = fixture.Context.Push(fixture.Request);
        var service = fixture.Services.GetRequiredService<TriggerManagementService>();
        var created = await service.CreateAsync(Resource("morning", true), CancellationToken.None);

        Assert.AreEqual(1, created.Value.Generation);
        Assert.IsNotNull(created.Value.Definition.ExecutionScope);
        Assert.AreEqual(fixture.Request.PrincipalId, created.Value.Definition.ExecutionScope.PrincipalId);
        var updated = await service.UpdateAsync(ResourceNamespace.Default, "morning", created.Value.Definition with { Enabled = false }, created.ETag, CancellationToken.None);
        Assert.AreEqual(2, updated.Value.Generation);
        Assert.IsFalse(updated.Value.Definition.Enabled);
        Assert.AreEqual(2, fixture.Scheduler.Reconciled.Count);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => service.UpdateAsync(ResourceNamespace.Default, "morning", updated.Value.Definition, created.ETag, CancellationToken.None));
    }

    [TestMethod]
    public async Task InstanceAdministrationStoresTriggerInOperationalWorkspaceAndPreservesLogicalScopeAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var scope = fixture.Context.PushInstance(fixture.Request);
        var service = fixture.Services.GetRequiredService<TriggerManagementService>();

        var created = await service.CreateAsync(Resource("instance-trigger", true), CancellationToken.None);

        Assert.AreEqual(ResourceScopeRef.Workspace(fixture.Request.WorkspaceId), created.Value.ScopeRef);
        Assert.AreEqual(ResourceScopeRef.Instance, created.Value.Definition.ExecutionScope!.LogicalScopeRef);
        Assert.HasCount(1, await service.ListAsync(CancellationToken.None));
        Assert.IsNotNull(await service.GetAsync(ResourceNamespace.Default, "instance-trigger", CancellationToken.None));
    }

    [TestMethod]
    public async Task ScheduledFiringUsesExactOperationalWorkspaceForHomonymousTriggersAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var management = fixture.Services.GetRequiredService<TriggerManagementService>();
        using (fixture.Context.Push(fixture.Request))
            await management.CreateAsync(Resource("shared-name", true), CancellationToken.None);

        var other = fixture.Request with { WorkspaceId = Guid.NewGuid() };
        await fixture.Services.GetRequiredService<IIdentityStore>().AddWorkspaceAsync(
            new(other.WorkspaceId, other.TenantId, "other", "Other", WorkspaceStatus.Active, DateTimeOffset.UtcNow), CancellationToken.None);
        using (fixture.Context.Push(other))
            await management.CreateAsync(Resource("shared-name", true), CancellationToken.None);

        using var system = fixture.Context.PushSystem();
        var occurrence = await fixture.Services.GetRequiredService<TriggerFiringService>().FireScheduledAsync(
            other.WorkspaceId, ResourceNamespace.Default, "shared-name", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.AreEqual(other.WorkspaceId, occurrence.WorkspaceId);
    }

    [TestMethod]
    public async Task AncestorFlowRequiresDiscoverAndUseAndRejectsStaleIdentityAsync()
    {
        await using var fixture = await FlowTargetFixture.CreateAsync();
        var packNamespace = new ResourceNamespace("agentstration.instance-pack");
        await fixture.CreatePublishedExactAsync(ResourceScopeRef.Instance, packNamespace, "ancestor-flow");
        var consumer = ResourceScopeRef.Tenant(fixture.TenantId);

        fixture.Access.AllowDiscover = false;
        await Assert.ThrowsExactlyAsync<TriggerValidationException>(() => fixture.Validator.ResolveAsync(
            ResourceNamespace.Default, Target("ancestor-flow", packNamespace) with { ScopeRef = ResourceScopeRef.Instance },
            consumer, false, CancellationToken.None));

        fixture.Access.AllowDiscover = true;
        fixture.Access.AllowUse = false;
        var discovered = await fixture.Validator.ResolveAsync(ResourceNamespace.Default,
            Target("ancestor-flow", packNamespace) with { ScopeRef = ResourceScopeRef.Instance },
            consumer, false, CancellationToken.None);
        await Assert.ThrowsExactlyAsync<TriggerValidationException>(() => fixture.Validator.ResolveAsync(
            ResourceNamespace.Default, discovered, consumer, true, CancellationToken.None));

        fixture.Access.AllowUse = true;
        _ = await fixture.Validator.ResolveAsync(ResourceNamespace.Default, discovered, consumer, true, CancellationToken.None);
        await Assert.ThrowsExactlyAsync<TriggerValidationException>(() => fixture.Validator.ResolveAsync(
            ResourceNamespace.Default, discovered with { Uid = Guid.NewGuid() }, consumer, true, CancellationToken.None));
    }

    [TestMethod]
    public async Task OccurrenceStoreIsIdempotentWorkspaceScopedAndSurvivesRestartAsync()
    {
        var database = Path.Combine(Path.GetTempPath(), $"agentstration-trigger-{Guid.NewGuid():N}.db");
        try
        {
            var workspace = Guid.NewGuid();
            var trigger = Guid.NewGuid();
            var occurrence = Occurrence(workspace, trigger);
            await using (var first = await OccurrenceFixture.CreateAsync(database))
            {
                Assert.IsTrue(await first.Store.TryCreateAsync(occurrence, CancellationToken.None));
                Assert.IsFalse(await first.Store.TryCreateAsync(occurrence, CancellationToken.None));
                await first.Store.CompleteAsync(workspace, occurrence.Id, TriggerOccurrenceOutcome.Submitted, occurrence.ScheduledAt, occurrence.Id.ToString(), null, null, CancellationToken.None);
            }
            await using (var restarted = await OccurrenceFixture.CreateAsync(database))
            {
                var restored = await restarted.Store.ListAsync(workspace, trigger, 10, CancellationToken.None);
                Assert.HasCount(1, restored);
                Assert.AreEqual(TriggerOccurrenceOutcome.Submitted, restored[0].Outcome);
                Assert.IsEmpty(await restarted.Store.ListAsync(Guid.NewGuid(), trigger, 10, CancellationToken.None));
            }
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(database); }
    }

    [TestMethod]
    public async Task ScheduledFiringSubmitsAtMostOneWorkForTheOccurrenceAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var scope = fixture.Context.Push(fixture.Request);
        await fixture.Services.GetRequiredService<TriggerManagementService>().CreateAsync(Resource("deduplicated", true), CancellationToken.None);
        var firing = fixture.Services.GetRequiredService<TriggerFiringService>();
        var scheduledAt = DateTimeOffset.Parse("2026-08-21T06:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        var first = await firing.FireScheduledAsync(fixture.Request.WorkspaceId, ResourceNamespace.Default, "deduplicated", scheduledAt, CancellationToken.None);
        var duplicate = await firing.FireScheduledAsync(fixture.Request.WorkspaceId, ResourceNamespace.Default, "deduplicated", scheduledAt, CancellationToken.None);

        Assert.AreEqual(first.Id, duplicate.Id);
        Assert.AreEqual(TriggerOccurrenceOutcome.Submitted, duplicate.Outcome);
        Assert.AreEqual(1, fixture.Work.Submissions);

        var manual = await firing.RunNowAsync(ResourceNamespace.Default, "deduplicated", CancellationToken.None);
        var next = await firing.FireScheduledAsync(fixture.Request.WorkspaceId, ResourceNamespace.Default,
            "deduplicated", scheduledAt.AddDays(1), CancellationToken.None);
        Assert.AreEqual(TriggerOccurrenceKind.Manual, manual.Kind);
        Assert.AreEqual(TriggerOccurrenceKind.Scheduled, next.Kind);
        Assert.AreEqual(first.TriggerUid, manual.TriggerUid);
        Assert.AreEqual(first.TriggerUid, next.TriggerUid);
        Assert.HasCount(3, new[] { first.Id, manual.Id, next.Id }.Distinct().ToArray());
        Assert.AreEqual(3, fixture.Work.Submissions);
        var audit = (RecordingAuditWriter)fixture.Services.GetRequiredService<ISecurityAuditWriter>();
        Assert.AreEqual($"submitted:{manual.Id:N}", audit.Events.Single().ReasonCode);
    }

    [TestMethod]
    public async Task RunNowAuditsTheOperatorIndependentlyOfTheTriggerExecutionIdentity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var management = fixture.Services.GetRequiredService<TriggerManagementService>();
        var firing = fixture.Services.GetRequiredService<TriggerFiringService>();
        var audit = (RecordingAuditWriter)fixture.Services.GetRequiredService<ISecurityAuditWriter>();
        using (fixture.Context.Push(fixture.Request))
        {
            await management.CreateAsync(Resource("manual", true), CancellationToken.None);
            await management.CreateAsync(Resource("disabled", false), CancellationToken.None);
        }

        var caller = fixture.Request with { PrincipalId = Guid.NewGuid() };
        using var scope = fixture.Context.Push(caller);
        var submitted = await firing.RunNowAsync(ResourceNamespace.Default, "manual", CancellationToken.None);
        Assert.AreEqual(TriggerOccurrenceOutcome.Submitted, submitted.Outcome);
        Assert.AreEqual(fixture.Request, fixture.Work.SubmissionContext);
        Assert.AreEqual(new SecurityAuditWrite(SecurityAuditActions.TriggerRunNow, ActorPrincipalId: caller.PrincipalId,
            TenantId: caller.TenantId, WorkspaceId: caller.WorkspaceId, ReasonCode: $"submitted:{submitted.Id:N}"), audit.Events.Single());

        fixture.Authorizer.Deny = true;
        var failed = await firing.RunNowAsync(ResourceNamespace.Default, "manual", CancellationToken.None);
        Assert.AreEqual(TriggerOccurrenceOutcome.Failed, failed.Outcome);
        Assert.AreEqual(new SecurityAuditWrite(SecurityAuditActions.TriggerRunNow, SecurityAuditOutcome.Failed,
            ActorPrincipalId: caller.PrincipalId, TenantId: caller.TenantId, WorkspaceId: caller.WorkspaceId,
            ReasonCode: $"failed:{failed.Id:N}"), audit.Events[1]);

        await Assert.ThrowsExactlyAsync<TriggerExecutionException>(() =>
            firing.RunNowAsync(ResourceNamespace.Default, "disabled", CancellationToken.None));
        Assert.HasCount(3, audit.Events);
        Assert.AreEqual(SecurityAuditOutcome.Failed, audit.Events[2].Outcome);
        Assert.AreEqual(caller.PrincipalId, audit.Events[2].ActorPrincipalId);
        StringAssert.StartsWith(audit.Events[2].ReasonCode!, "rejected:");
        Assert.AreEqual(1, fixture.Work.Submissions);
    }

    [TestMethod]
    public async Task RunNowRecordsAnInterruptionWithoutConvertingItToASuccess()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var scope = fixture.Context.Push(fixture.Request);
        await fixture.Services.GetRequiredService<TriggerManagementService>().CreateAsync(Resource("manual", true), CancellationToken.None);
        var work = new Mock<ITriggerWorkSubmitter>();
        work.Setup(value => value.SubmitAsync(It.IsAny<TriggerResource>(), It.IsAny<TriggerOccurrence>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var firing = ActivatorUtilities.CreateInstance<TriggerFiringService>(fixture.Services, work.Object);
        await Assert.ThrowsAsync<OperationCanceledException>(() => firing.RunNowAsync(ResourceNamespace.Default, "manual", CancellationToken.None));

        var audit = (RecordingAuditWriter)fixture.Services.GetRequiredService<ISecurityAuditWriter>();
        var interrupted = audit.Events.Single();
        Assert.AreEqual(SecurityAuditOutcome.Failed, interrupted.Outcome);
        Assert.AreEqual(fixture.Request.PrincipalId, interrupted.ActorPrincipalId);
        StringAssert.StartsWith(interrupted.ReasonCode!, "interrupted:");
    }

    [TestMethod]
    public async Task PendingReplayRecoversExistingWorkInTheAuthorizedTriggerWorkspaceAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var request = fixture.Request;
        var (occurrences, pending) = await PersistPendingOccurrenceAsync(fixture);
        var later = pending.ScheduledAt.AddDays(1);
        using (fixture.Context.Push(request))
            await fixture.Services.GetRequiredService<TriggerFiringService>().FireScheduledAsync(
                request.WorkspaceId, pending.TriggerNamespace, pending.TriggerName, later, CancellationToken.None);
        var identities = fixture.Services.GetRequiredService<IIdentityStore>();
        var principal = new Principal(request.PrincipalId, PrincipalKind.Human, "Owner", null, PrincipalStatus.Active, pending.ScheduledAt);
        await identities.AddPrincipalAsync(principal, CancellationToken.None);
        var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
        authorization.Setup(value => value.EnsurePermissionAsync(request, AuthorizationPermissions.RunsExecute, CancellationToken.None))
            .Returns(Task.CompletedTask);
        var scopes = new WorkspaceFlowRunExecutionScope(identities, authorization.Object, Mock.Of<IPlatformAuthorizationService>(), fixture.Context);
        var authorizer = new WorkspaceTriggerExecutionAuthorizer(scopes, fixture.Context);

        await using var connection = new SqliteConnection($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddSqliteWorkPlane(connection.ConnectionString).BuildServiceProvider();
        var repository = services.GetRequiredService<IWorkItemRepository>();
        await repository.InitializeAsync(CancellationToken.None);
        var work = new WorkItemService(repository, Mock.Of<IWorkExecutionGateway>(), TimeProvider.System,
            NullLogger<WorkItemService>.Instance, [], [scopes]);
        var submissions = new Mock<IRootFlowSubmissionAuthorizer>(MockBehavior.Strict);
        var rootFlows = new RootFlowSubmissionService(work, repository, Mock.Of<IRootFlowTargetResolver>(),
            Mock.Of<IRootFlowRunGateway>(), submissions.Object, [scopes]);
        var firing = ActivatorUtilities.CreateInstance<TriggerFiringService>(fixture.Services, occurrences, authorizer,
            new TriggerWorkSubmitter(rootFlows, repository, scopes));
        Task<TriggerOccurrence> ReplayAsync() => firing.FireScheduledAsync(request.WorkspaceId, pending.TriggerNamespace,
            pending.TriggerName, pending.ScheduledAt, CancellationToken.None);

        using var system = fixture.Context.PushSystem();
        var id = new WorkItemId(pending.Id);
        await repository.CreateAsync(WorkItem.Create(id, WorkspaceId.New(), principal.Id,
            "trigger", "Other workspace", pending.ScheduledAt), CancellationToken.None);
        Assert.AreEqual(pending, await ReplayAsync());

        await repository.CreateAsync(WorkItem.Create(id, new WorkspaceId(request.WorkspaceId), principal.Id,
            "trigger", "Already submitted", pending.ScheduledAt), CancellationToken.None);
        var recovered = await ReplayAsync();

        Assert.AreEqual(TriggerOccurrenceOutcome.Submitted, recovered.Outcome);
        Assert.AreEqual(id.ToString(), recovered.WorkItemId);
        Assert.AreEqual(pending.Id, recovered.Id);
        using (fixture.Context.Push(request))
        {
            var current = await fixture.Services.GetRequiredService<TriggerManagementService>().GetAsync(
                pending.TriggerNamespace, pending.TriggerName, CancellationToken.None);
            Assert.AreEqual(later, current!.Value.Observed.LastScheduledAt);
        }
        Assert.AreEqual(recovered, (await firing.ListHistoryAsync(request.WorkspaceId, pending.TriggerUid, 10, CancellationToken.None)).Single());
        Assert.IsNull(scopes.Current);
        Assert.AreEqual(ControlPlaneAccessMode.System, fixture.Context.AccessMode);

        await identities.UpdatePrincipalAsync(principal with { Status = PrincipalStatus.Disabled }, CancellationToken.None);
        Assert.AreEqual(recovered, await ReplayAsync());
        authorization.Verify(value => value.EnsurePermissionAsync(request, AuthorizationPermissions.RunsExecute, CancellationToken.None), Times.Exactly(2));
        submissions.Verify(value => value.AuthorizeAsync(It.IsAny<FlowRunScope>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task PendingReplayRejectsRevokedIdentityBeforeWorkLookupAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (occurrences, pending) = await PersistPendingOccurrenceAsync(fixture);
        fixture.Authorizer.Deny = true;
        var work = new Mock<ITriggerWorkSubmitter>(MockBehavior.Strict);
        var firing = ActivatorUtilities.CreateInstance<TriggerFiringService>(fixture.Services, occurrences, work.Object);

        using var system = fixture.Context.PushSystem();
        var denied = await Assert.ThrowsExactlyAsync<TriggerExecutionException>(() => firing.FireScheduledAsync(
            pending.WorkspaceId, pending.TriggerNamespace, pending.TriggerName, pending.ScheduledAt, CancellationToken.None));

        Assert.AreEqual("trigger_authorization_denied", denied.Code);
        Assert.AreEqual(pending, (await firing.ListHistoryAsync(pending.WorkspaceId, pending.TriggerUid, 10, CancellationToken.None)).Single());
        work.Verify(value => value.GetExistingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<(ITriggerOccurrenceStore Store, TriggerOccurrence Pending)> PersistPendingOccurrenceAsync(Fixture fixture)
    {
        using var scope = fixture.Context.Push(fixture.Request);
        var management = fixture.Services.GetRequiredService<TriggerManagementService>();
        var trigger = (await management.CreateAsync(Resource("interrupted", true), CancellationToken.None)).Value;
        var scheduledAt = new DateTimeOffset(2026, 8, 21, 6, 0, 0, TimeSpan.Zero);
        var occurrence = new TriggerOccurrence
        {
            Id = TriggerFiringService.DeterministicOccurrenceId(trigger, scheduledAt),
            TenantId = fixture.Request.TenantId,
            WorkspaceId = fixture.Request.WorkspaceId,
            TriggerUid = trigger.Uid,
            Kind = TriggerOccurrenceKind.Scheduled,
            TriggerName = trigger.Name,
            TriggerNamespace = trigger.Namespace,
            TriggerGeneration = trigger.Generation,
            ScheduledAt = scheduledAt
        };
        var store = ActivatorUtilities.CreateInstance<SqliteTriggerOccurrenceStore>(fixture.Services);
        Assert.IsTrue(await store.TryCreateAsync(occurrence, CancellationToken.None));
        return (store, occurrence);
    }

    [TestMethod]
    public async Task ScheduledFiringEntersTheAuthorizedExecutionScopeBeforeWorkSubmissionAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using (fixture.Context.Push(fixture.Request))
        {
            await fixture.Services.GetRequiredService<TriggerManagementService>().CreateAsync(Resource("scoped", true), CancellationToken.None);
        }

        using (fixture.Context.PushSystem())
        {
            await fixture.Services.GetRequiredService<TriggerFiringService>().FireScheduledAsync(
                fixture.Request.WorkspaceId,
                ResourceNamespace.Default,
                "scoped",
                DateTimeOffset.Parse("2026-08-21T06:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None);
        }

        Assert.AreEqual(fixture.Request, fixture.Work.SubmissionContext);
    }

    [TestMethod]
    public async Task DisabledTriggerNeverRunsAndAuthorizationFailureIsRecordedBeforeWorkAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var scope = fixture.Context.Push(fixture.Request);
        var management = fixture.Services.GetRequiredService<TriggerManagementService>();
        var disabled = await management.CreateAsync(Resource("disabled", false), CancellationToken.None);
        var firing = fixture.Services.GetRequiredService<TriggerFiringService>();
        await Assert.ThrowsExactlyAsync<TriggerExecutionException>(() => firing.RunNowAsync(ResourceNamespace.Default, disabled.Value.Name, CancellationToken.None));

        await management.CreateAsync(Resource("revoked", true), CancellationToken.None);
        fixture.Authorizer.Deny = true;
        var failed = await firing.FireScheduledAsync(fixture.Request.WorkspaceId, ResourceNamespace.Default, "revoked", DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.AreEqual(TriggerOccurrenceOutcome.Failed, failed.Outcome);
        Assert.AreEqual("trigger_authorization_denied", failed.ErrorCode);
        Assert.AreEqual(0, fixture.Work.Submissions);
    }

    private static TriggerResource Resource(string name, bool enabled) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = TriggerResourceKinds.Trigger,
        Metadata = new() { Name = name },
        Definition = new()
        {
            DisplayName = name,
            Enabled = enabled,
            Source = new() { Schedule = new() { Type = TriggerScheduleType.Once, At = DateTimeOffset.UtcNow.AddHours(1) } },
            Target = new() { Flow = new() { Name = "test-flow" } }
        }
    };

    private static TriggerOccurrence Occurrence(Guid workspace, Guid trigger) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        WorkspaceId = workspace,
        TriggerUid = trigger,
        TriggerName = "test",
        TriggerNamespace = ResourceNamespace.Default,
        TriggerGeneration = 1,
        Kind = TriggerOccurrenceKind.Scheduled,
        ScheduledAt = DateTimeOffset.UtcNow
    };

    private static TriggerFlowTarget Target(string name, ResourceNamespace @namespace) =>
        new() { Name = name, Namespace = @namespace };

    private sealed class FlowTargetFixture : IAsyncDisposable
    {
        private readonly string directory;
        private readonly ServiceProvider services;
        public Guid TenantId { get; }
        public FlowTriggerTargetValidator Validator { get; }
        public AllowAccessPolicies Access { get; }

        private FlowTargetFixture(string directory, ServiceProvider services, AllowAccessPolicies access, Guid tenantId)
        {
            this.directory = directory;
            this.services = services;
            TenantId = tenantId;
            Access = access;
            Validator = new(services.GetRequiredService<FlowService>(), access);
        }

        public static async Task<FlowTargetFixture> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"agentstration-trigger-flow-target-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var access = new AllowAccessPolicies();
            var tenantId = Guid.NewGuid();
            var services = new ServiceCollection()
                .AddSingleton(TimeProvider.System)
                .AddSqliteFlowStorage($"Data Source={Path.Combine(directory, "flow.db")};Pooling=False")
                .AddSingleton<IFlowScopeHierarchy>(new TestFlowScopeHierarchy(tenantId))
                .AddSingleton<IFlowDiscoveryPolicy>(new TestFlowDiscoveryPolicy(access))
                .AddSingleton<ISchemaBindingResolver, TestSchemaBindingResolver>()
                .AddSingleton<FlowService>()
                .BuildServiceProvider();
            var fixture = new FlowTargetFixture(directory, services, access, tenantId);
            await services.GetRequiredService<FlowService>().InitializeAsync(CancellationToken.None);
            return fixture;
        }

        public async Task CreatePublishedExactAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name)
        {
            var flows = services.GetRequiredService<FlowService>();
            await flows.CreateExactAsync(scopeRef, new(name, null, "1.0.0", true,
                new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "deterministic-agent"))), @namespace, CancellationToken.None);
            await flows.PublishVersionExactAsync(scopeRef, new(name, @namespace), "1.0.0", true, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private sealed class TestSchemaBindingResolver : ISchemaBindingResolver
    {
        public ValueTask<SchemaBindingSnapshot> ResolveAsync(
            string path,
            SchemaBinding binding,
            SchemaBindingResolutionContext context,
            CancellationToken cancellationToken)
        {
            var inline = binding.Inline ?? throw new SchemaBindingResolutionException(
                "schema_reference_not_supported",
                "This test fixture only supports inline bindings.");
            return ValueTask.FromResult(new SchemaBindingSnapshot(
                path,
                inline.Format,
                inline.Dialect,
                inline.Content.Clone(),
                $"test:{inline.Content.GetRawText()}"));
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required string Database { get; init; }
        public required ServiceProvider Services { get; init; }
        public required CurrentRequestContext Context { get; init; }
        public required RequestContext Request { get; init; }
        public required RecordingScheduler Scheduler { get; init; }
        public required RecordingWorkSubmitter Work { get; init; }
        public required RecordingAuthorizer Authorizer { get; init; }

        public static async Task<Fixture> CreateAsync()
        {
            var database = Path.Combine(Path.GetTempPath(), $"agentstration-trigger-management-{Guid.NewGuid():N}.db");
            var context = new CurrentRequestContext();
            var scheduler = new RecordingScheduler();
            var work = new RecordingWorkSubmitter(context);
            var authorizer = new RecordingAuthorizer(context);
            var request = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var services = new ServiceCollection().AddSingleton(TimeProvider.System).AddSingleton(context).AddSingleton<ICurrentRequestContext>(context)
                .AddSingleton<IRequestContextScopeFactory>(context)
                .AddSqliteControlPlane($"Data Source={database}")
                .AddSingleton<ITriggerScheduleCalculator, QuartzTriggerScheduleCalculator>()
                .AddSingleton<ITriggerOperationalContext, TriggerOperationalContextAdapter>()
                .AddSingleton<ITriggerTargetValidator, AcceptingTargetValidator>()
                .AddSingleton<ITriggerSchedulerProjection>(scheduler)
                .AddSingleton<ITriggerOccurrenceStore, RecordingOccurrenceStore>()
                .AddSingleton<ITriggerWorkSubmitter>(work)
                .AddSingleton<ITriggerExecutionAuthorizer>(authorizer)
                .AddSingleton<TriggerManagementService>()
                .AddSingleton<ISecurityAuditWriter, RecordingAuditWriter>()
                .AddSingleton<TriggerFiringService>()
                .BuildServiceProvider();
            await services.GetRequiredService<IResourceStore>().InitializeAsync(CancellationToken.None);
            var identities = services.GetRequiredService<IIdentityStore>();
            var now = DateTimeOffset.UtcNow;
            await identities.AddTenantAsync(new(request.TenantId, "test", "Test", TenantStatus.Active, now), CancellationToken.None);
            await identities.AddWorkspaceAsync(new(request.WorkspaceId, request.TenantId, "default", "Default", WorkspaceStatus.Active, now), CancellationToken.None);
            return new() { Database = database, Services = services, Context = context, Request = request, Scheduler = scheduler, Work = work, Authorizer = authorizer };
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            File.Delete(Database);
        }
    }

    private sealed class OccurrenceFixture : IAsyncDisposable
    {
        public required ServiceProvider Services { get; init; }
        public ITriggerOccurrenceStore Store => Services.GetRequiredService<ITriggerOccurrenceStore>();
        public static async Task<OccurrenceFixture> CreateAsync(string database)
        {
            var services = new ServiceCollection().AddSingleton(TimeProvider.System).AddSingleton<ICurrentRequestContext, SystemOperationRequestContext>()
                .AddSqliteControlPlane($"Data Source={database}").BuildServiceProvider();
            await services.GetRequiredService<IResourceStore>().InitializeAsync(CancellationToken.None);
            return new() { Services = services };
        }
        public async ValueTask DisposeAsync() => await Services.DisposeAsync();
    }

    private sealed class AcceptingTargetValidator : ITriggerTargetValidator
    {
        public Task<TriggerFlowTarget> ResolveAsync(ResourceNamespace ownerNamespace, TriggerFlowTarget target,
            ResourceScopeRef consumerScopeRef, bool requireUse, CancellationToken cancellationToken) =>
            Task.FromResult(target with
            {
                Namespace = target.Namespace ?? ownerNamespace,
                ScopeRef = target.ScopeRef ?? consumerScopeRef,
                Version = target.Version ?? "1.0.0",
                Uid = target.Uid ?? Guid.NewGuid(),
                DefinitionHash = target.DefinitionHash ?? "test-hash"
            });
    }

    private sealed class AllowAccessPolicies : IResourceAccessPolicyService
    {
        public bool AllowDiscover { get; set; } = true;
        public bool AllowUse { get; set; } = true;
        public Task<IReadOnlyList<ResourceAccessPolicyResponse>> ListAsync(ResourceScopeRef ownerScopeRef, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ResourceAccessPolicyResponse>>([]);
        public Task<ResourceAccessPolicyResponse?> GetAsync(Guid resourceUid, CancellationToken cancellationToken) => Task.FromResult<ResourceAccessPolicyResponse?>(null);
        public Task<ResourceAccessPolicyResponse> PutAsync(ResourceAccessPolicy policy, string? ifMatch, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid resourceUid, string? ifMatch, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceAccessDecision> EvaluateAsync(ResourceAccessIdentity resource, ResourceScopeRef consumerScopeRef, ResourceAccessAction action, CancellationToken cancellationToken)
        {
            var allowed = action == ResourceAccessAction.Discover ? AllowDiscover : AllowUse;
            return Task.FromResult(new ResourceAccessDecision(allowed,
                allowed ? ResourceAccessDecisionReasons.ExactGrant : ResourceAccessDecisionReasons.GrantMissing));
        }
    }

    private sealed class TestFlowDiscoveryPolicy(AllowAccessPolicies access) : IFlowDiscoveryPolicy
    {
        public async Task<bool> CanDiscoverAsync(FlowResource flow, ResourceScopeRef consumerScopeRef, CancellationToken cancellationToken) =>
            (await access.EvaluateAsync(new ResourceAccessIdentity(flow.Uid, flow.ScopeRef, flow.Id.Namespace,
                FlowResourceKinds.Flow, Version: flow.ActiveVersion ?? flow.Version), consumerScopeRef,
                ResourceAccessAction.Discover, cancellationToken)).Allowed;
    }

    private sealed class TestFlowScopeHierarchy(Guid tenantId) : IFlowScopeHierarchy
    {
        public Task<IReadOnlyList<ResourceScopeRef>> ListVisibleAsync(ResourceScopeRef consumerScopeRef, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ResourceScopeRef>>(consumerScopeRef.Kind switch
            {
                ResourceScopeKind.Workspace => [consumerScopeRef, ResourceScopeRef.Tenant(tenantId), ResourceScopeRef.Instance],
                ResourceScopeKind.Tenant => [consumerScopeRef, ResourceScopeRef.Instance],
                _ => [consumerScopeRef]
            });
    }

    private sealed class RecordingScheduler : ITriggerSchedulerProjection
    {
        public List<TriggerResource> Reconciled { get; } = [];
        public Task ReconcileAsync(TriggerResource trigger, CancellationToken cancellationToken) { Reconciled.Add(trigger); return Task.CompletedTask; }
        public Task RemoveAsync(Guid workspaceId, Guid triggerUid, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingOccurrenceStore : ITriggerOccurrenceStore
    {
        private readonly Dictionary<Guid, TriggerOccurrence> values = [];
        public Task<bool> TryCreateAsync(TriggerOccurrence occurrence, CancellationToken cancellationToken) { if (values.ContainsKey(occurrence.Id)) return Task.FromResult(false); values.Add(occurrence.Id, occurrence); return Task.FromResult(true); }
        public Task CompleteAsync(Guid workspaceId, Guid occurrenceId, TriggerOccurrenceOutcome outcome, DateTimeOffset firedAt, string? workItemId, string? errorCode, string? errorMessage, CancellationToken cancellationToken) { values[occurrenceId] = values[occurrenceId] with { Outcome = outcome, FiredAt = firedAt, WorkItemId = workItemId, ErrorCode = errorCode, ErrorMessage = errorMessage }; return Task.CompletedTask; }
        public Task<IReadOnlyList<TriggerOccurrence>> ListAsync(Guid workspaceId, Guid triggerUid, int take, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TriggerOccurrence>>(values.Values.Where(value => value.WorkspaceId == workspaceId && value.TriggerUid == triggerUid).Take(take).ToArray());
    }

    private sealed class RecordingWorkSubmitter(CurrentRequestContext context) : ITriggerWorkSubmitter
    {
        public int Submissions { get; private set; }
        public RequestContext? SubmissionContext { get; private set; }
        public Task<bool> HasActiveWorkAsync(Guid workspaceId, Guid triggerUid, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<TriggerSubmission?> GetExistingAsync(Guid workspaceId, Guid occurrenceId, CancellationToken cancellationToken) => Task.FromResult<TriggerSubmission?>(null);
        public Task<TriggerSubmission> SubmitAsync(TriggerResource trigger, TriggerOccurrence occurrence, CancellationToken cancellationToken) { Submissions++; SubmissionContext = context.IsInitialized ? context.Current : null; return Task.FromResult(new TriggerSubmission(occurrence.Id.ToString())); }
    }

    private sealed class RecordingAuditWriter : ISecurityAuditWriter
    {
        public List<SecurityAuditWrite> Events { get; } = [];

        public Task WriteAsync(SecurityAuditWrite entry, CancellationToken cancellationToken)
        {
            Events.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAuthorizer(CurrentRequestContext context) : ITriggerExecutionAuthorizer
    {
        public bool Deny { get; set; }
        public Task AuthorizeAsync(TriggerExecutionScope executionScope, CancellationToken cancellationToken) => Deny
            ? throw new TriggerExecutionException("trigger_authorization_denied", "Permission was revoked.")
            : Task.CompletedTask;
        public IDisposable Enter(TriggerExecutionScope executionScope) =>
            context.Push(new RequestContext(executionScope.PrincipalId, executionScope.TenantId, executionScope.WorkspaceId));
    }
}
