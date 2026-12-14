using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.PostgreSql;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class PostgreSqlFlowRecoveryTests
{
    [TestMethod]
    public async Task FlowRecoveryRepairsLegacyStatusesAndDrainsChangingPages()
    {
        var connectionString = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");

        // An isolated database lets this test exercise an actual upgrade without touching other stores.
        var databaseName = $"flow_recovery_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            var isolated = new NpgsqlConnectionStringBuilder(connectionString) { Database = databaseName, Pooling = false };
            await AssertRecoveryAsync(isolated.ConnectionString);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{databaseName}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertRecoveryAsync(string connectionString)
    {
        var now = new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new RecoveryClock(now));
        services.AddPostgreSqlFlowStorage(connectionString);
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<FlowDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync();
        var repository = provider.GetRequiredService<IFlowRepository>();
        await repository.InitializeAsync(default);
        var principal = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var delegated = FlowRunScope.Workspace(tenantId, new(Guid.NewGuid()), principal) with
        {
            LogicalScopeRef = ResourceScopeRef.Tenant(tenantId),
            DelegatingCredentialId = Guid.NewGuid()
        };
        var scopes = new[] { FlowRunScope.Instance(principal), FlowRunScope.Tenant(tenantId, principal), delegated };
        var expected = new List<FlowRunKey>();
        var original = new List<StoredFlowRun>();
        for (var index = 0; index < 621; index++)
        {
            var scope = scopes[index % scopes.Length];
            var status = index < 200 ? FlowRunStatus.Succeeded : (FlowRunStatus)(index % Enum.GetValues<FlowRunStatus>().Length);
            var stored = await repository.CreateRunAsync(new FlowRun
            {
                Id = $"same-id-{index / scopes.Length:D4}",
                Scope = scope,
                WorkspaceId = scope.WorkspaceId,
                FlowId = new("recovery"),
                FlowVersion = "1.0.0",
                DefinitionSnapshot = new(scope.ScopeRef, new("recovery"), "1.0.0", null,
                    new DirectFlowDefinition(new(FlowTargetKind.Agent, "assistant")), new Dictionary<string, string>(), now),
                Status = status,
                CreatedAt = now,
                Input = JsonSerializer.SerializeToElement(new { })
            }, default);
            original.Add(stored);
            if (!status.IsTerminal()) expected.Add(new(scope.ScopeRef, stored.Value.Id));
        }

        // Model the old PostgreSQL bug in both directions: active payload/terminal metadata and vice versa.
        await migrator.MigrateAsync("20261024063319_AddHierarchicalFlowScopes");
        await context.Database.ExecuteSqlRawAsync("UPDATE flow.\"FlowResources\" SET \"Status\" = CASE WHEN \"Status\" IN (0, 1, 2, 7) THEN 3 ELSE 0 END WHERE \"Kind\" = 'run'");
        await context.Database.MigrateAsync();
        foreach (var scope in scopes)
            Assert.AreEqual(scope, await repository.GetRunScopeExactAsync(scope.ScopeRef, "same-id-0000", default));
        Assert.IsNull(await repository.GetRunScopeExactAsync(ResourceScopeRef.Workspace(Guid.NewGuid()), "same-id-0000", default));
        foreach (var stored in original)
        {
            var repaired = (await repository.GetRunExactAsync(stored.Value.Scope.ScopeRef, stored.Value.Id, default))!;
            Assert.AreEqual(stored.ETag, repaired.ETag);
            Assert.AreEqual(stored.UpdatedAt, repaired.UpdatedAt);
            Assert.AreEqual(JsonSerializer.Serialize(stored.Value), JsonSerializer.Serialize(repaired.Value), "The upgrade must preserve run payloads.");
        }

        var actual = new List<FlowRunKey>();
        FlowRunKey? after = null;
        while (true)
        {
            var page = await repository.ListRecoverableRunsAsync(after, 200, default);
            actual.AddRange(page);
            foreach (var key in page)
            {
                var stored = (await repository.GetRunExactAsync(key.ScopeRef, key.RunId, default))!;
                var terminal = await repository.UpdateRunAsync(stored.Value with { Status = FlowRunStatus.Succeeded }, stored.ETag, default);
                await repository.DeleteRunExactAsync(key.ScopeRef, key.RunId, terminal.ETag, default);
            }
            if (page.Count < 200) break;
            after = page[^1];
        }
        CollectionAssert.AreEquivalent(expected.ToArray(), actual.ToArray());
        Assert.IsEmpty(await repository.ListRecoverableRunsAsync(null, 200, default));

        // Updates must maintain metadata after the repair, including transitions back to an active state.
        var candidate = original.First(value => value.Value.Status.IsTerminal());
        var pending = await repository.UpdateRunAsync(candidate.Value with { Status = FlowRunStatus.Pending }, candidate.ETag, default);
        CollectionAssert.AreEqual(new[] { new FlowRunKey(pending.Value.Scope.ScopeRef, pending.Value.Id) }, (await repository.ListRecoverableRunsAsync(null, 200, default)).ToArray());
        await repository.UpdateRunAsync(pending.Value with { Status = FlowRunStatus.Failed }, pending.ETag, default);
        Assert.IsEmpty(await repository.ListRecoverableRunsAsync(null, 200, default));

        await AssertRunScopeWithNullCharacterAsync(repository, context, migrator, original[2].Value);
    }

    private static async Task AssertRunScopeWithNullCharacterAsync(
        IFlowRepository repository, FlowDbContext context, IMigrator migrator, FlowRun template)
    {
        const string input = "before\0after";
        var run = template with { Id = "null-character-input", Input = JsonSerializer.SerializeToElement(new { text = input }) };
        var otherWorkspace = new WorkspaceId(Guid.NewGuid());
        var otherScope = FlowRunScope.Workspace(run.Scope.TenantId, otherWorkspace, run.Scope.PrincipalId);
        var stored = await repository.CreateRunAsync(run, default);
        await repository.CreateRunAsync(run with { WorkspaceId = otherWorkspace, Scope = otherScope }, default);
        Assert.AreEqual(run.Scope, await repository.GetRunScopeExactAsync(run.Scope.ScopeRef, run.Id, default));
        Assert.AreEqual(otherScope, await repository.GetRunScopeExactAsync(otherScope.ScopeRef, run.Id, default));

        // Exercise the preceding schema with the original payload, then apply the additive migration.
        await migrator.MigrateAsync("20261103120000_RepairFlowRunStatuses");
        await migrator.MigrateAsync();
        var scopes = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => repository.GetRunScopeExactAsync(run.Scope.ScopeRef, run.Id, default)));
        foreach (var scope in scopes) Assert.AreEqual(run.Scope, scope);
        var key = $"scope:{run.Scope.ScopeRef.Value}:run:{run.Id}";
        var projected = await context.Database.SqlQuery<bool>($"""
            SELECT "RunScopePayload" IS NOT NULL AS "Value" FROM flow."FlowResources" WHERE "Key" = {key}
            """).SingleAsync();
        Assert.IsTrue(projected);
        Assert.AreEqual(run.Scope, await repository.GetRunScopeExactAsync(run.Scope.ScopeRef, run.Id, default));
        Assert.AreEqual(otherScope, await repository.GetRunScopeExactAsync(otherScope.ScopeRef, run.Id, default));
        var restored = await repository.GetRunExactAsync(run.Scope.ScopeRef, run.Id, default);
        Assert.IsNotNull(restored);
        Assert.AreEqual(input, restored.Value.Input.GetProperty("text").GetString());
        Assert.AreEqual(stored.ETag, restored.ETag);
        Assert.AreEqual(stored.UpdatedAt, restored.UpdatedAt);
    }

    private sealed class RecoveryClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
