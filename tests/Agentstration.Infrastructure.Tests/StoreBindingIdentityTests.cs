using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class StoreBindingIdentityTests
{
    [TestMethod]
    public void BindingRequiresAnExplicitIsolationChoice()
    {
        const string missing = """{"visibility":1,"lifetime":0}""";
        const string shared = """{"visibility":1,"lifetime":0,"isolation":0}""";
        Assert.ThrowsExactly<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<StoreBindingPolicy>(missing, System.Text.Json.JsonSerializerOptions.Web));
        var selection = System.Text.Json.JsonSerializer.Deserialize<StoreBindingPolicy>(shared, System.Text.Json.JsonSerializerOptions.Web);
        Assert.IsNotNull(selection);
        Assert.AreEqual(InitiatorIsolationMode.None, selection.Isolation);
    }

    [TestMethod]
    public void RepeatedTriggerSharesOnlyTheRequestedIsolationDimensions()
    {
        var installation = new InstallationUid(Guid.NewGuid());
        var origin = new InitiatorIdentity(InitiatorKind.Trigger, Guid.NewGuid());
        var context = new StoreBindingResolutionContext(new("KnowledgeUnit", Guid.NewGuid()), Guid.NewGuid(), [], origin,
            new(InitiatorKind.Trigger, Guid.NewGuid()));
        var other = context with { Occurrence = new(InitiatorKind.Trigger, Guid.NewGuid()) };
        var stable = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorIdentity);
        var perRun = stable with { Isolation = InitiatorIsolationMode.PerInitiatorRun };
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        Assert.AreEqual(StoreBindingIdentity.Resolve(installation, scope, stable, context),
            StoreBindingIdentity.Resolve(installation, scope, stable, other));
        Assert.AreNotEqual(StoreBindingIdentity.Resolve(installation, scope, perRun, context),
            StoreBindingIdentity.Resolve(installation, scope, perRun, other));
        Assert.AreNotEqual(StoreBindingIdentity.Resolve(installation, scope, stable, context),
            StoreBindingIdentity.Resolve(installation, ResourceScopeRef.Workspace(Guid.NewGuid()), stable, context));
        Assert.AreNotEqual(StoreBindingIdentity.Resolve(installation, scope, stable, context),
            StoreBindingIdentity.Resolve(new(Guid.NewGuid()), scope, stable, context));
        var first = StoreBindingIdentity.Resolve(installation, scope, stable, context, new("notes"));
        Assert.AreEqual(first, StoreBindingIdentity.Resolve(installation, scope, stable, context, new("NOTES")));
        var second = StoreBindingIdentity.Resolve(installation, scope, stable, context, new("reports"));
        Assert.AreNotEqual(first, second);
        Assert.AreNotEqual(StoreBindingIdentity.AddressName(first), StoreBindingIdentity.AddressName(second));
    }

    [TestMethod]
    public void MissingOriginOrAmbiguousContextFailsClosed()
    {
        var identity = new InstallationUid(Guid.NewGuid());
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var context = new StoreBindingResolutionContext(new("Agent", Guid.NewGuid()), Guid.NewGuid(),
            [new(LogicalContextKind.Work, Guid.NewGuid()), new(LogicalContextKind.Work, Guid.NewGuid())],
            null, new(InitiatorKind.User, Guid.NewGuid()));
        var policy = new StoreBindingPolicy(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorIdentity);
        Assert.ThrowsExactly<StoreException>(() => StoreBindingIdentity.Resolve(identity, scope, policy, context));
        Assert.ThrowsExactly<StoreException>(() => StoreBindingIdentity.Resolve(identity, scope,
            policy with { Lifetime = StoreLifetime.Contextual, ContextScope = LogicalContextKind.Work, Isolation = InitiatorIsolationMode.None },
            context));
    }

    [TestMethod]
    [DataRow(StoreVisibility.Shared)]
    [DataRow(StoreVisibility.Private)]
    public void StoreResolutionKeysCoverAllLifetimeContextAndIsolationCombinations(StoreVisibility visibility)
    {
        var installation = new InstallationUid(Guid.NewGuid());
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var initiator = new InitiatorIdentity(InitiatorKind.User, Guid.NewGuid());
        var occurrence = new InitiatorRun(InitiatorKind.User, Guid.NewGuid());
        var contexts = Enum.GetValues<LogicalContextKind>().Select(kind => new LogicalContextIdentity(kind, Guid.NewGuid())).ToArray();
        var evidence = new StoreBindingResolutionContext(new(visibility == StoreVisibility.Shared ? "KnowledgeUnit" : "Agent", Guid.NewGuid()),
            Guid.NewGuid(), contexts, initiator, occurrence);
        var resolved = new HashSet<InstanceResolutionKey>();
        var contextOptions = new LogicalContextKind?[] { null }.Concat(contexts.Select(value => (LogicalContextKind?)value.Kind));
        foreach (var contextKind in contextOptions)
        {
            foreach (var isolation in Enum.GetValues<InitiatorIsolationMode>())
            {
                var policy = new StoreBindingPolicy(visibility, contextKind is null ? StoreLifetime.Durable : StoreLifetime.Contextual,
                    isolation, contextKind);
                var key = StoreBindingIdentity.Resolve(installation, scope, policy, evidence);
                Assert.IsTrue(resolved.Add(key), $"Resolution key collision for {policy}.");
                Assert.AreEqual(contextKind is { } kind ? contexts.Single(value => value.Kind == kind) : (LogicalContextIdentity?)null, key.Context);
                Assert.AreEqual(isolation == InitiatorIsolationMode.PerInitiatorIdentity ? initiator : (InitiatorIdentity?)null, key.InitiatorIdentity);
                Assert.AreEqual(isolation == InitiatorIsolationMode.PerInitiatorRun ? occurrence : (InitiatorRun?)null, key.InitiatorRun);
                Assert.AreEqual(key, StoreBindingIdentity.Resolve(installation, scope, policy, evidence));
            }
        }
        Assert.HasCount(15, resolved);
    }

    [TestMethod]
    public void AgentsInTheSameInvocationRetainSeparatePrivateStores()
    {
        var installation = new InstallationUid(Guid.NewGuid());
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var first = new StoreBindingResolutionContext(new("Agent", Guid.NewGuid()), Guid.NewGuid(), [],
            new(InitiatorKind.User, Guid.NewGuid()), new(InitiatorKind.User, Guid.NewGuid()));
        var second = first with { Owner = new("Agent", Guid.NewGuid()) };
        var privateMemory = new StoreBindingPolicy(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorRun);
        Assert.AreNotEqual(StoreBindingIdentity.Resolve(installation, scope, privateMemory, first),
            StoreBindingIdentity.Resolve(installation, scope, privateMemory, second));
    }
}
