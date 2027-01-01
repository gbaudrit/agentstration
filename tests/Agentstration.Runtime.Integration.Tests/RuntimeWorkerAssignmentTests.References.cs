using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.AspNetCore.DataProtection;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ValueRegistryKeepsProtectedExactRunStateAndStableAliases(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var run = new RuntimeReferenceRun(assignment.ExecutionScopeRef, assignment.TargetRunId, assignment.Id, Guid.NewGuid(), false);
        var protector = new ReferenceTestProtector();
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, protector, fixture.Clock);
        var value = new RuntimeReferenceValue("UserMessages", "m0", "https://example.test/record");
        var separateOrigin = value with { Origin = "FlowInputs" };

        var register = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => registry.RegisterAsync(run, [value, value], default)));
        var first = register[0][0];
        Assert.IsTrue(register.All(result => result.SequenceEqual([first, first])));
        var separate = (await registry.RegisterAsync(run, [separateOrigin], default)).Single();
        Assert.AreNotEqual(first, separate);

        var stored = await fixture.ExecutionStates.ListExactAsync(run.Scope, run.RootRunId, "runtime-references", null, default);
        Assert.HasCount(1, stored);
        Assert.DoesNotContain(value.Value, stored[0].Payload.GetRawText());
        await using var reopenedStore = await database.OpenAsync();
        var reopened = new RuntimeReferenceRegistry(reopenedStore.ExecutionStates, protector, fixture.Clock);
        var alias = first[4..^2];
        Assert.AreEqual(value.Value, await reopened.ResolveAsync(run, alias, default));
        Assert.IsNull(await reopened.ResolveAsync(run with { RootRunId = "foreign" }, alias, default));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            reopened.ResolveAsync(run with { PrincipalId = Guid.NewGuid() }, alias, default));

        CollectionAssert.AreEqual(new[] { separate, first, separate },
            (await reopened.RegisterAsync(run, [separateOrigin, value, separateOrigin], default)).ToArray());
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => reopened.RegisterAsync(run, [value], new(true)));

        var deletedRun = run with { RootRunId = "deleted-run" };
        var deletedHandle = (await reopened.RegisterAsync(deletedRun, [value], default)).Single();
        await reopened.DeleteAsync(deletedRun.Scope, deletedRun.RootRunId, default);
        Assert.IsNull(await reopened.ResolveAsync(deletedRun, deletedHandle[4..^2], default));

        fixture.Clock.Advance(new ReferenceProcessingOptions().DurableLifetime + TimeSpan.FromSeconds(1));
        Assert.IsNull(await reopened.ResolveAsync(run, alias, default));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => reopened.RegisterAsync(run, [value], default));
        await reopened.PurgeExpiredAsync(default);
        Assert.IsEmpty(await reopenedStore.ExecutionStates.ListExactAsync(run.Scope, run.RootRunId, "runtime-references", null, default));
        Assert.IsNull(await reopened.ResolveAsync(run, alias, default));
    }

    [TestMethod]
    public async Task TransientValueReferencesNeverWriteExecutionState()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var run = new RuntimeReferenceRun(ResourceScopeRef.Workspace(Workspace.Value), fixture.RunId,
            new RuntimeAssignmentId(Guid.NewGuid()), Guid.NewGuid(), true);
        var protector = new ReferenceTestProtector();
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, protector, fixture.Clock);
        var handle = (await registry.RegisterAsync(run, [new("UserMessages", "m0", "ephemeral")], default)).Single();

        Assert.AreEqual("ephemeral", await registry.ResolveAsync(run, handle[4..^2], default));
        Assert.IsEmpty(await fixture.ExecutionStates.ListExactAsync(run.Scope, run.RootRunId, "runtime-references", null, default));
        var restarted = new RuntimeReferenceRegistry(fixture.ExecutionStates, protector, fixture.Clock);
        Assert.IsNull(await restarted.ResolveAsync(run, handle[4..^2], default));
    }

    [TestMethod]
    public async Task ValueReferencesRequireAnExplicitToolInputAndProtectEchoes()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var run = new RuntimeReferenceRun(ResourceScopeRef.Workspace(Workspace.Value), fixture.RunId,
            new RuntimeAssignmentId(Guid.NewGuid()), Guid.NewGuid(), true);
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock);
        const string url = "https://example.test/record";
        var handle = (await registry.RegisterAsync(run, [new("UserMessages", "m0", url)], default)).Single();
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{
                "value":{"type":"string","format":"uri","x-agentstration.acceptReference":true},
                "other":{"type":"string"}}}
            """);
        var tool = new RuntimeExecutionToolMaterial("reader", ResourceNamespace.Default, "reader", null,
            schema, null, false, null, null, null);
        var request = JsonSerializer.SerializeToElement(new { value = handle, other = "label" });
        var bound = await RuntimeToolReferenceBinding.ResolveAsync(registry, run, tool, request, default);

        Assert.IsTrue(bound.Resolved);
        Assert.AreEqual(url, bound.Arguments!.Value.GetProperty("value").GetString());
        Assert.AreEqual("label", bound.Arguments.Value.GetProperty("other").GetString());
        var result = await bound.ProtectOutputAsync(JsonSerializer.SerializeToElement(new { message = $"Selected {url}" }), default);
        Assert.AreEqual($"Selected {RuntimeReferenceDelivery.UnavailableValue}", result!.Value.GetProperty("message").GetString());

        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            RuntimeToolReferenceBinding.ResolveAsync(registry, run, tool, JsonSerializer.SerializeToElement(new { other = handle }), default));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            RuntimeToolReferenceBinding.ResolveAsync(registry, run with { RootRunId = "foreign" }, tool, request, default));
    }

    private sealed class ReferenceTestProtector : IRuntimeDeferredPayloadProtector
    {
        private readonly IDataProtectionProvider provider = new EphemeralDataProtectionProvider();

        public string Protect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, JsonElement value) =>
            For(scope, assignment, purpose).Protect(value.GetRawText());

        public JsonElement Unprotect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, string value) =>
            JsonSerializer.Deserialize<JsonElement>(For(scope, assignment, purpose).Unprotect(value));

        private IDataProtector For(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose) =>
            provider.CreateProtector(scope.Value, assignment.Value.ToString("N"), purpose);
    }
}
