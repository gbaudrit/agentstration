using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task ExactAgentAdoptionPublishesOneInactiveFlowVersionAndReplaysItsReceipt()
    {
        var agent = AdoptableAgentTarget();
        var successor = agent with { Version = "2", RevisionUid = Guid.NewGuid(), DefinitionHash = new string('b', 64) };
        var resolver = new AdoptionAgentResolver(agent.RevisionUid!.Value, successor);
        await using var fixture = await FlowFixture.CreateAsync(agentReferenceResolver: resolver);
        var (flow, source) = await SeedAdoptableFlowAsync(fixture.Repository, agent);

        var evidence = await fixture.Service.ReviewAgentAdoptionAsync(flow.Value.ScopeRef, flow.Value.Id,
            source.Value.Version, "1.1.0", agent, default);
        Assert.AreEqual(flow.ETag, evidence.DefinitionETag);
        Assert.AreEqual(source.ETag, evidence.SourceETag);
        Assert.IsNull(await fixture.Repository.GetVersionExactAsync(evidence.Owner, evidence.Flow, evidence.TargetVersion, default));
        Assert.AreEqual(0, resolver.Resolutions);

        var actionId = Guid.NewGuid();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            fixture.Service.PublishAgentAdoptionAsync(actionId, evidence, successor, default))));
        var result = attempts[0];
        Assert.IsTrue(attempts.All(attempt => attempt.ETag == result.ETag));
        Assert.AreEqual("1.1.0", result.Version);
        var publication = await fixture.Repository.GetVersionExactAsync(evidence.Owner, evidence.Flow, result.Version, default);
        Assert.IsNotNull(publication);
        Assert.AreEqual(flow.Value.Uid, publication.Value.ResourceUid);
        Assert.AreEqual(successor, ((DirectFlowDefinition)publication.Value.Definition).Target);
        Assert.AreEqual(FlowDefinitionHash.Compute(publication.Value.Definition), result.DefinitionHash);
        Assert.AreEqual(publication.ETag, result.ETag);
        Assert.AreEqual(2, (await fixture.Repository.ListVersionsExactAsync(evidence.Owner, evidence.Flow, default)).Count);

        var retained = await fixture.Repository.GetVersionExactAsync(evidence.Owner, evidence.Flow, source.Value.Version, default);
        Assert.AreEqual(source.ETag, retained?.ETag);
        Assert.AreEqual(agent, ((DirectFlowDefinition)retained!.Value.Definition).Target);
        var unchanged = await fixture.Repository.GetExactAsync(evidence.Owner, evidence.Flow, default);
        Assert.AreEqual(flow.ETag, unchanged?.ETag);
        Assert.AreEqual(source.Value.Version, unchanged?.Value.ActiveVersion);

        await fixture.Repository.UpdateAsync(flow.Value with { Description = "Later authoring edit" }, flow.ETag, default);
        await using var context = await fixture.ContextFactory.CreateDbContextAsync();
        const string readReceipt = """SELECT "Payload" AS "Value" FROM "FlowResources" WHERE "Kind" = 'agentAdoptionReceipt'""";
        var payload = await context.Database.SqlQueryRaw<string>(readReceipt).SingleAsync();
        Assert.DoesNotContain("authored fixture note", payload);
        Assert.AreEqual("authored fixture note", publication.Value.Metadata["note"]);

        // Earlier development builds stored the publication inside the receipt. Startup repairs that payload in place.
        var legacy = JsonNode.Parse(payload)!.AsObject();
        legacy["publication"] = JsonSerializer.SerializeToNode(publication, JsonSerializerOptions.Web);
        var legacyPayload = legacy.ToJsonString();
        Assert.Contains("authored fixture note", legacyPayload);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "FlowResources" SET "Payload" = {legacyPayload} WHERE "Kind" = 'agentAdoptionReceipt'
            """);
        var repository = new SqliteFlowRepository(fixture.ContextFactory, TimeProvider.System);
        await repository.InitializeAsync(default);
        var repaired = await context.Database.SqlQueryRaw<string>(readReceipt).SingleAsync();
        Assert.DoesNotContain("authored fixture note", repaired);
        var restarted = new FlowService(repository, TimeProvider.System, [], new TestSchemaBindingResolver(), agentReferences: resolver);
        Assert.AreEqual(result, await restarted.PublishAgentAdoptionAsync(actionId, evidence, successor, default));
        var conflict = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => fixture.Service.PublishAgentAdoptionAsync(
            actionId, evidence with { TargetVersion = "1.2.0" }, successor, default));
        Assert.AreEqual("flow_agent_adoption_conflict", conflict.Code);
        resolver.ReplayAllowed = false;
        var denied = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => fixture.Service.PublishAgentAdoptionAsync(
            actionId, evidence, successor, default));
        Assert.AreEqual("flow_agent_adoption_denied", denied.Code);

        await repository.DeleteExactAsync(evidence.Owner, evidence.Flow, null, default);
        Assert.IsNull(await repository.GetVersionExactAsync(evidence.Owner, evidence.Flow, result.Version, default));
        Assert.AreEqual(repaired, await context.Database.SqlQueryRaw<string>(readReceipt).SingleAsync());
        var technicalReceipt = await repository.FindAgentAdoptionAsync(evidence.Owner, actionId, default);
        Assert.AreEqual(result, technicalReceipt?.Publication);
    }

    [TestMethod]
    public async Task AgentAdoptionRechecksFlowEvidenceAfterResolvingTheSuccessor()
    {
        var agent = AdoptableAgentTarget();
        var successor = agent with { Version = "2", RevisionUid = Guid.NewGuid(), DefinitionHash = new string('b', 64) };
        var resolver = new AdoptionAgentResolver(agent.RevisionUid!.Value, successor);
        await using var fixture = await FlowFixture.CreateAsync(agentReferenceResolver: resolver);
        var (flow, source) = await SeedAdoptableFlowAsync(fixture.Repository, agent);
        var evidence = await fixture.Service.ReviewAgentAdoptionAsync(flow.Value.ScopeRef, flow.Value.Id,
            source.Value.Version, "1.1.0", agent, default);

        resolver.BeforeResolve = async ct =>
            await fixture.Repository.UpdateAsync(flow.Value with { Description = "Concurrent change" }, flow.ETag, ct);
        var actionId = Guid.NewGuid();
        await Assert.ThrowsExactlyAsync<FlowConcurrencyException>(() => fixture.Service.PublishAgentAdoptionAsync(actionId, evidence, successor, default));
        Assert.IsNull(await fixture.Repository.GetVersionExactAsync(evidence.Owner, evidence.Flow, evidence.TargetVersion, default));
        Assert.IsNull(await fixture.Repository.FindAgentAdoptionAsync(evidence.Owner, actionId, default));
        Assert.AreEqual(1, (await fixture.Repository.ListVersionsExactAsync(evidence.Owner, evidence.Flow, default)).Count);
    }

    private static FlowTargetReference AdoptableAgentTarget() => new(FlowTargetKind.Agent, "assistant", "1", ResourceNamespace.Default,
        ResourceScopeRef.Instance, Guid.NewGuid(), Guid.NewGuid(), new string('a', 64));

    private static async Task<(StoredFlow, StoredFlowVersion)> SeedAdoptableFlowAsync(IFlowRepository repository, FlowTargetReference agent)
    {
        var scope = ResourceScopeRef.Instance;
        var id = new FlowId("selected-flow");
        var definition = new DirectFlowDefinition(agent);
        var metadata = new Dictionary<string, string> { ["note"] = "authored fixture note" };
        var flow = await repository.CreateAsync(new(scope, id, id.Value, null, "1.0.0", true, "1.0.0",
            definition, metadata, Now, Now), default);
        var publication = await repository.CreateVersionAsync(new(scope, id, "1.0.0", null, definition, metadata, Now,
            DefinitionHash: FlowDefinitionHash.Compute(definition))
        { ResourceUid = flow.Value.Uid }, default);
        return (flow, publication);
    }

    private sealed class AdoptionAgentResolver(Guid sourceRevision, FlowTargetReference successor) : IFlowAgentReferenceResolver
    {
        private int resolutions;
        public int Resolutions => Volatile.Read(ref resolutions);
        public bool ReplayAllowed { get; set; } = true;
        public Func<CancellationToken, Task>? BeforeResolve { get; set; }

        public Task<FlowTargetReference> ResolveAsync(ResourceScopeRef ownerScopeRef, ResourceNamespace ownerNamespace,
            FlowTargetReference reference, CancellationToken cancellationToken) => throw new InvalidOperationException("The ordinary pinning path is outside adoption.");

        public async Task<FlowTargetReference> ResolvePublishedAdoptionAsync(ResourceScopeRef owner, FlowTargetReference target,
            Guid sourceRevisionUid, FlowAgentAdoptionOrigin origin, FlowAgentAdoptionRevisionStamps? stamps, CancellationToken cancellationToken)
        {
            Assert.AreEqual(sourceRevision, sourceRevisionUid);
            Assert.AreEqual(successor.ScopeRef, owner);
            Assert.AreEqual(successor, target);
            Interlocked.Increment(ref resolutions);
            if (BeforeResolve is { } before) await before(cancellationToken);
            return successor;
        }

        public Task ValidateAdoptionReplayAsync(ResourceScopeRef owner, FlowTargetReference target, CancellationToken cancellationToken)
        {
            if (!ReplayAllowed) throw new FlowValidationException("flow_agent_adoption_denied", "The reviewed Agent is unavailable.");
            Assert.AreEqual(successor.ScopeRef, owner);
            Assert.AreEqual(successor, target);
            return Task.CompletedTask;
        }
    }
}
