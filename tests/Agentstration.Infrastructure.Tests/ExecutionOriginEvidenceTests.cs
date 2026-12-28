using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class ExecutionOriginEvidenceTests
{
    [TestMethod]
    public void PersistedAdmissionRetainsOriginAndDelegationWithoutSerializingThemInThePublicContract()
    {
        var principal = Guid.NewGuid();
        var delegation = new ExecutionDelegationEvidence(Guid.NewGuid(), Guid.NewGuid(), ["runs.execute"]);
        var origin = ExecutionOriginEvidence.User(principal, "original-runtime-run", LogicalContextKind.RuntimeRun) with { Delegation = delegation };
        var run = new RuntimeRunProperties
        {
            Agent = new("test-agent", 1),
            Input = new() { Messages = [] },
            Execution = new(),
            VerifiedOrigin = origin
        };
        var publicJson = JsonSerializer.SerializeToElement(run, JsonSerializerOptions.Web);
        Assert.IsFalse(publicJson.TryGetProperty("verifiedOrigin", out _));
        var options = ExecutionOriginPersistence.Options();
        var durable = JsonSerializer.Serialize(run, options);
        var restored = JsonSerializer.Deserialize<RuntimeRunProperties>(durable, options)!;
        var restoredOrigin = restored.VerifiedOrigin!;
        Assert.AreEqual(origin.Identity, restoredOrigin.Identity);
        Assert.AreEqual(origin.Occurrence, restoredOrigin.Occurrence);
        CollectionAssert.AreEqual(origin.Contexts.ToArray(), restoredOrigin.Contexts.ToArray());
        Assert.AreEqual(delegation.TokenUid, restoredOrigin.Delegation?.TokenUid);
        Assert.AreEqual(delegation.WorkspaceUid, restoredOrigin.Delegation?.WorkspaceUid);
        Assert.IsNull(JsonSerializer.Deserialize<RuntimeRunProperties>(durable, JsonSerializerOptions.Web)!.VerifiedOrigin);
    }

    [TestMethod]
    public void ChildContextAndBusinessDataCannotReplaceTheAcceptedPair()
    {
        var origin = new ExecutionOriginEvidence(new(InitiatorKind.Trigger, Guid.NewGuid()), new(InitiatorKind.Trigger, Guid.NewGuid()), []);
        var work = Guid.NewGuid().ToString();
        var parent = origin.WithContext(LogicalContextKind.Work, work).WithCurrentContext(LogicalContextKind.FlowRun, "root");
        var child = parent.WithCurrentContext(LogicalContextKind.FlowRun, "child");
        Assert.AreEqual(parent.Identity, child.Identity);
        Assert.AreEqual(parent.Occurrence, child.Occurrence);
        Assert.AreEqual(parent.Contexts.Single(context => context.Kind == LogicalContextKind.Work),
            child.Contexts.Single(context => context.Kind == LogicalContextKind.Work));
        Assert.AreNotEqual(parent.Contexts.Single(context => context.Kind == LogicalContextKind.FlowRun),
            child.Contexts.Single(context => context.Kind == LogicalContextKind.FlowRun));
    }
}
