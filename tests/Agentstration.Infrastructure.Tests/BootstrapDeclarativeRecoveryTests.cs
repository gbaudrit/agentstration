using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.PostgreSql;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapDeclarativeRecoveryTests
{
    [TestMethod]
    [DataRow(false, false, DisplayName = "Bootstrap interruption before the native commit on SQLite")]
    [DataRow(false, true, DisplayName = "Bootstrap native commit recovery on SQLite")]
    [DataRow(true, false, DisplayName = "Bootstrap interruption before the native commit on PostgreSQL")]
    [DataRow(true, true, DisplayName = "Bootstrap native commit recovery on PostgreSQL")]
    public async Task ResumedWorkerOnlyCheckpointsEffectsProvenByTheNativeStore(bool postgres, bool nativeCommit)
    {
        var root = Directory.CreateTempSubdirectory("bootstrap-journal-");
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            await RecoverAsync(connection!, postgres, nativeCommit, TestContext.CancellationToken);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task RecoverAsync(string connection, bool postgres, bool nativeCommit, CancellationToken token)
    {
        var clock = new FakeTimeProvider();
        var actor = Guid.NewGuid();
        var applicationId = Guid.NewGuid();
        var owner = ResourceScopeRef.Instance;
        var name = applicationId.ToString("N");
        var firstAddress = new ScopedResourceAddress(owner, ResourceNamespace.Default, ParameterResourceKinds.Parameter, $"committed-{name}");
        var secondAddress = firstAddress with { Name = $"retained-{name}" };
        StoredResource<ParameterResource>? first = null;
        StoredResource<ParameterResource> second;
        string fingerprint;
        await using (var host = CreateHost(connection, postgres, clock))
        {
            if (postgres)
            {
                await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync(token);
                await db.Database.MigrateAsync(token);
            }
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            var context = host.GetRequiredService<CurrentRequestContext>();
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            using var system = context.PushSystem();
            second = await SeedAsync(store, secondAddress, token);
            var retained = new BootstrapCompositionDependencyRevision(second.Value.Uid, second.Value.Generation, second.ETag, null);
            var plan = BootstrapDeclarativePlanBuilder.Build(actor, new(BootstrapDeclarativeSelectionMode.Explicit, 2),
                new(BootstrapProfileScope.Instance, owner, null), null, [],
                [new("create", BootstrapDeclarativeActionKind.Create, firstAddress.Address, owner,
                    new(firstAddress, new string('a', 64)), null, ResourceGovernance.User, [], ["selected"]),
                new("retain", BootstrapDeclarativeActionKind.Retain, secondAddress.Address, owner,
                    new(secondAddress, new string('b', 64)), retained, second.Value.Governance, ["create"], ["selected"])],
                [], token);
            fingerprint = plan.Fingerprint;
            var approved = BootstrapDeclarativeJournal.Approve(applicationId, plan, fingerprint, actor);
            var claimed = BootstrapDeclarativeJournal.Claim(approved, "departed", clock.GetUtcNow(), TimeSpan.FromSeconds(30));
            var running = BootstrapDeclarativeJournal.Begin(claimed, claimed.Lease!, "create", clock.GetUtcNow());
            await store.PutExactAsync(owner, new BootstrapApplicationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = BootstrapKinds.BootstrapApplication,
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = name },
                Definition = new()
                {
                    Scope = BootstrapProfileScope.Instance,
                    ActorPrincipalId = actor,
                    Digest = fingerprint,
                    Selection = new([]),
                    Status = BootstrapApplicationStatus.Running,
                    StartedAt = clock.GetUtcNow(),
                    DeclarativeExecution = running
                }
            }, null, true, token);
            if (nativeCommit)
            {
                var appliedBy = new ResourceBootstrapApplication("fixture", "fixture", "1.0.0", applicationId, owner, "fixture.json");
                using var approvedEffect = governance.PushBootstrap(appliedBy, (kind, ns, resource, _) => kind == firstAddress.Kind
                    && ns == firstAddress.Namespace && resource == firstAddress.Name, (_, _, _, _, _) => { });
                first = await SeedAsync(store, firstAddress, token);
            }
        }

        clock.Advance(TimeSpan.FromSeconds(31));
        await using var reopened = CreateHost(connection, postgres, clock);
        var resources = reopened.GetRequiredService<IResourceStore>();
        var contextAfterRestart = reopened.GetRequiredService<CurrentRequestContext>();
        var identity = reopened.GetRequiredService<IIdentityStore>();
        var platform = new Mock<IPlatformAuthorizationService>(MockBehavior.Strict);
        platform.Setup(service => service.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var firstWorker = BuildWorker(new());
        var secondWorker = BuildWorker(new());
        var before = (await firstWorker.GetApplicationAsync(name, actor, token))!.Definition.DeclarativeExecution!;
        Assert.AreEqual(BootstrapDeclarativeStepState.Running, before.Steps[0].State);

        var competed = await Task.WhenAll(firstWorker.ProcessNextAsync(token), secondWorker.ProcessNextAsync(token));
        Assert.AreEqual(1, competed.Count(didWork => didWork));
        var application = (await firstWorker.GetApplicationAsync(name, actor, token))!.Definition;
        var recovered = application.DeclarativeExecution!;
        var winner = competed[0] ? firstWorker : secondWorker;
        if (first is null)
        {
            Assert.AreEqual(BootstrapApplicationStatus.Interrupted, application.Status);
            Assert.AreEqual("bootstrap_execution_reconciliation_required", application.Error);
            Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, recovered.Steps[0].State);
            Assert.IsNull(recovered.Steps[0].Receipt);
            Assert.AreEqual(1, recovered.Steps[0].Attempts);
            Assert.AreEqual(BootstrapDeclarativeStepState.Pending, recovered.Steps[1].State);
            Assert.IsFalse(await winner.ProcessNextAsync(token));
            using var system = contextAfterRestart.PushSystem();
            Assert.IsNull(await resources.GetExactAsync<ParameterResource>(firstAddress, token));
            Assert.AreEqual(second.ETag, (await resources.GetExactAsync<ParameterResource>(secondAddress, token))?.ETag);
            return;
        }
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, recovered.Steps[0].State);
        Assert.AreEqual(first.Value.Uid, recovered.Steps[0].Receipt?.Revision?.Uid);
        Assert.AreEqual(first.ETag, recovered.Steps[0].Receipt?.Revision?.ETag);
        Assert.AreEqual(1, recovered.Steps[0].Attempts);
        Assert.AreEqual(BootstrapDeclarativeStepState.Pending, recovered.Steps[1].State);

        Assert.IsTrue(await winner.ProcessNextAsync(token));
        var completed = await winner.GetApplicationAsync(name, actor, token);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, completed!.Definition.Status);
        Assert.AreEqual(fingerprint, completed.Definition.DeclarativeExecution?.ApprovedPlan.Fingerprint);
        Assert.AreEqual(BootstrapDeclarativeStepState.Retained, completed.Definition.DeclarativeExecution?.Steps[1].State);
        Assert.AreEqual(second.ETag, completed.Definition.DeclarativeExecution?.Steps[1].Receipt?.Revision?.ETag);
        Assert.IsFalse(await winner.ProcessNextAsync(token));
        using var systemAfterRestart = contextAfterRestart.PushSystem();
        Assert.AreEqual(first.ETag, (await resources.GetExactAsync<ParameterResource>(firstAddress, token))?.ETag);
        Assert.AreEqual(second.ETag, (await resources.GetExactAsync<ParameterResource>(secondAddress, token))?.ETag);

        BootstrapProfileManagementService BuildWorker(BootstrapApplicationLock guard) =>
            new(null!, null!, null!, identity, platform.Object, contextAfterRestart, resources,
                Mock.Of<ISecurityAuditWriter>(), clock, guard);
    }

    private static Task<StoredResource<ParameterResource>> SeedAsync(IResourceStore store, ScopedResourceAddress target, CancellationToken token) =>
        store.PutExactAsync(target.ScopeRef, new ParameterResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = target.Kind,
            ScopeRef = target.ScopeRef,
            Generation = 1,
            Metadata = new() { Namespace = target.Namespace, Name = target.Name },
            Definition = new() { DisplayName = target.Name, ValueType = ParameterValueType.Text, Value = JsonSerializer.SerializeToElement("Retain this") }
        }, null, true, token);

    internal static ServiceProvider CreateHost(string connection, bool postgres, TimeProvider clock)
    {
        var services = new ServiceCollection()
            .AddSingleton(clock)
            .AddSingleton<CurrentRequestContext>()
            .AddSingleton<ICurrentRequestContext>(provider => provider.GetRequiredService<CurrentRequestContext>())
            .AddSingleton<IResourceGovernanceContext, ResourceGovernanceContext>();
        if (postgres) services.AddPostgreSqlResourceManagement(connection);
        else services.AddSqliteResourceManagement(connection);
        return services.BuildServiceProvider();
    }

    public TestContext TestContext { get; set; }
}
