using System.Data.Common;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task MetricProjectionsRollBackWithTheirEventsAndSurviveRestart()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var trace = new MetricReadTrace();
            ServiceProvider Open()
            {
                var services = new ServiceCollection();
                services.AddSingleton(TimeProvider.System);
                services.AddSqliteRuntimeRuns($"Data Source={directory.FullName}/runtime.db;Pooling=False");
                services.AddSqliteFlowStorage($"Data Source={directory.FullName}/flow.db;Pooling=False");
                services.ConfigureDbContext<RuntimeRunDbContext>(options => options.AddInterceptors(trace), ServiceLifetime.Singleton);
                services.ConfigureDbContext<FlowDbContext>(options => options.AddInterceptors(trace), ServiceLifetime.Singleton);
                return services.BuildServiceProvider();
            }

            var caller = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
            var other = caller with { WorkspaceId = Guid.NewGuid() };
            var otherScope = ResourceScopeRef.Workspace(other.WorkspaceId);
            const string id = "shared-id";
            var call = new RuntimeModelCall(Guid.NewGuid(), "agent", null, Now, true, false, false, new(1, 2, 3));
            var model = new RuntimeRunEvent
            {
                ScopeRef = scope,
                RunId = id,
                EventId = call.Id,
                Kind = RuntimeRunEventKind.ModelCallCompleted,
                Timestamp = Now,
                ModelCall = call
            };
            var flowModel = new FlowRunEvent(scope, id, 0, FlowRunEventType.ModelCallCompleted, "collect",
                JsonSerializer.SerializeToElement(call, JsonOptions), Now);
            await using (var first = Open())
            {
                var runs = first.GetRequiredService<IRuntimeRunStore>();
                var flows = first.GetRequiredService<IFlowRepository>();
                await runs.InitializeAsync(default);
                await flows.InitializeAsync(default);
                foreach (var owner in new[] { caller, other })
                {
                    await runs.CreateAsync(ComparisonAgent(owner, id, RuntimeRunState.Succeeded), default);
                    await flows.CreateRunAsync(ComparisonFlow(owner, id, [AgentStep("collect", FlowStepRunStatus.Succeeded, null)]), default);
                }

                await using var runtime = await first.GetRequiredService<IDbContextFactory<RuntimeRunDbContext>>().CreateDbContextAsync();
                await using var flow = await first.GetRequiredService<IDbContextFactory<FlowDbContext>>().CreateDbContextAsync();
                await runtime.Database.ExecuteSqlRawAsync("""
                    CREATE TRIGGER interrupt BEFORE UPDATE ON RuntimeExecutionStates
                    BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
                    """);
                await flow.Database.ExecuteSqlRawAsync("""
                    CREATE TRIGGER interrupt BEFORE UPDATE ON FlowResources
                    BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
                    """);
                await Assert.ThrowsExactlyAsync<RuntimeRunConcurrencyException>(() => runs.AppendEventAsync(model, default));
                await Assert.ThrowsExactlyAsync<FlowConcurrencyException>(() => flows.AppendRunEventAsync(flowModel, default));
                Assert.IsEmpty(await runs.ListEventsExactAsync(scope, id, 0, default));
                Assert.IsEmpty(await flows.ListRunEventsExactAsync(scope, id, 0, default));
                Assert.IsEmpty((await runs.ReadMetricsExactAsync(scope, id, default)).Observations);
                Assert.IsEmpty((await flows.ReadMetricsExactAsync(scope, id, default)).Observations);
                await runtime.Database.ExecuteSqlRawAsync("DROP TRIGGER interrupt");
                await flow.Database.ExecuteSqlRawAsync("DROP TRIGGER interrupt");
                Assert.AreEqual(1L, (await runs.AppendEventAsync(model, default)).Sequence);
                Assert.AreEqual(1L, (await flows.AppendRunEventAsync(flowModel, default)).Sequence);
                await first.GetRequiredService<IRuntimeExecutionStateStore>().DeleteExactAsync(scope, id, null, default);
            }

            await using var restarted = Open();
            var agents = restarted.GetRequiredService<IRuntimeRunStore>();
            var repository = restarted.GetRequiredService<IFlowRepository>();
            trace.Reads.Clear();
            var agentMetrics = await agents.ReadMetricsExactAsync(scope, id, default);
            var flowMetrics = await repository.ReadMetricsExactAsync(scope, id, default);
            Assert.IsTrue(agentMetrics.IsComplete && flowMetrics.IsComplete);
            Assert.AreEqual(call.Id, agentMetrics.Observations.Single().ModelCall!.Id);
            Assert.AreEqual(call.Id, FlowModelCall.Read(flowMetrics.Observations.Single())!.Id);
            Assert.HasCount(2, trace.Reads);
            Assert.Contains("RuntimeExecutionStates", trace.Reads[0]);
            Assert.Contains("FlowResources", trace.Reads[1]);
            Assert.IsTrue(trace.Reads.All(sql => sql.Contains(ExecutionMetricCursor.Kind, StringComparison.Ordinal)));
            Assert.IsEmpty((await agents.ReadMetricsExactAsync(otherScope, id, default)).Observations);
            Assert.IsEmpty((await repository.ReadMetricsExactAsync(otherScope, id, default)).Observations);

            await using var damaged = await restarted.GetRequiredService<IDbContextFactory<RuntimeRunDbContext>>().CreateDbContextAsync();
            await damaged.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM RuntimeExecutionStates WHERE ScopeRef = {scope.Value} AND RunId = {id}
                    AND RuntimeType = {ExecutionMetricCursor.Kind} AND StateId <> {ExecutionMetricCursor.Header}
                """);
            Assert.IsFalse((await agents.ReadMetricsExactAsync(scope, id, default)).IsComplete);
            Assert.IsTrue((await agents.ReadMetricsExactAsync(otherScope, id, default)).IsComplete);
            await using var stale = await restarted.GetRequiredService<IDbContextFactory<FlowDbContext>>().CreateDbContextAsync();
            await stale.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE FlowResources SET Payload = {new ExecutionMetricCursor().Serialize()} WHERE ScopeRef = {scope.Value}
                    AND FlowId = {id} AND Kind = {ExecutionMetricCursor.Kind} AND Version = {ExecutionMetricCursor.Header}
                """);
            Assert.IsFalse((await repository.ReadMetricsExactAsync(scope, id, default)).IsComplete);
            Assert.IsTrue((await repository.ReadMetricsExactAsync(otherScope, id, default)).IsComplete);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class MetricReadTrace : DbCommandInterceptor
    {
        public List<string> Reads { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Reads.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
