using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class StoreIngestionToolTests
{
    [TestMethod]
    [DataRow(ToolDefinitionCallerKind.Agent)]
    [DataRow(ToolDefinitionCallerKind.Flow)]
    public async Task RechecksTheProtectedPlanAndReusesThePublicationAfterAnUnacknowledgedSeal(ToolDefinitionCallerKind kind)
    {
        var current = new CurrentRequestContext();
        var caller = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var scope = current.Push(caller);
        var owner = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var producer = new ScopedResourceAddress(owner, ResourceNamespace.Default, ToolResourceKinds.ToolDefinition, "ingest");
        var target = new StoreReference(new(owner, ResourceNamespace.Default, "Store", "items"), Guid.NewGuid(), Guid.NewGuid());
        var design = new StructuredIngestionDesign(target, Guid.NewGuid());
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"array","items":{"type":"string"},"maxItems":1}""");
        var plan = new AcceptedStructuredIngestion(target, design.EntitySetUid, new("input", "json-schema", null, schema, "source"),
            JsonSerializer.SerializeToElement(new { }), "1", producer, null);
        var protection = new EphemeralDataProtectionProvider();
        var exposure = protection.CreateProtector(StoreIngestionExposure.Purpose).Protect(JsonSerializer.Serialize(
            new StoreIngestionExposure(design, producer, StoreIngestionExposure.Digest(plan)), JsonSerializerOptions.Web));
        var port = new Mock<IStructuredIngestion>(MockBehavior.Strict);
        var admission = port.Setup(service => service.AdmitAsync(design, producer, default));
        admission.ReturnsAsync(plan);
        var publications = new List<string>();
        port.Setup(service => service.PrepareAsync(plan, It.IsAny<string>(), "application/json", It.IsAny<Stream>(),
                It.IsAny<DateTimeOffset>(), default))
            .Returns(async (AcceptedStructuredIngestion _, string id, string mediaType, Stream data, DateTimeOffset _, CancellationToken ct) =>
            {
                var values = await JsonSerializer.DeserializeAsync<string[]>(data, cancellationToken: ct);
                Assert.AreEqual("private-value", values!.Single());
                publications.Add(id);
                return new StructuredIngestionReceipt(id, "seal", "model", 1, "source", "input", "logical", "mapping", mediaType, null,
                    [new("member", "content")]);
            });
        port.SetupSequence(service => service.SealAsync(plan, It.IsAny<StructuredIngestionReceipt>(), default))
            .ThrowsAsync(new TimeoutException()).Returns(Task.CompletedTask);
        var clock = new FakeTimeProvider();
        StoreIngestionTool Handler() => new(port.Object, current, clock, protection);
        var args = JsonSerializer.SerializeToElement(new { exposure, data = new[] { "private-value" }, idempotencyKey = "same" });
        var call = new InternalMcpToolInvocation(caller.TenantId, new(caller.WorkspaceId), caller.PrincipalId, "first", null, args,
            kind, "caller", "run", kind == ToolDefinitionCallerKind.Flow ? "step" : null);
        await Assert.ThrowsAsync<TimeoutException>(() => Handler().ExecuteAsync(call, default));
        clock.Advance(TimeSpan.FromSeconds(5));
        var result = await Handler().ExecuteAsync(call with { CallId = "retry" }, default);
        Assert.IsNotNull(result);
        var output = result.Value;
        Assert.AreEqual(target.Uid, output.GetProperty("storeUid").GetGuid());
        Assert.AreEqual(target.ModelRevisionUid, output.GetProperty("modelRevisionUid").GetGuid());
        Assert.AreEqual(design.EntitySetUid, output.GetProperty("entitySetUid").GetGuid());
        Assert.AreEqual("run", output.GetProperty("producer").GetProperty("runId").GetString());
        Assert.AreEqual("caller", output.GetProperty("producer").GetProperty("callerId").GetString());
        Assert.AreEqual((int)kind, output.GetProperty("producer").GetProperty("callerKind").GetInt32());
        Assert.HasCount(2, publications);
        Assert.AreEqual(publications[0], publications[1]);
        Assert.AreEqual(publications[0], output.GetProperty("receipt").GetProperty("publicationId").GetString());
        Assert.AreEqual("member", output.GetProperty("receipt").GetProperty("members")[0].GetProperty("id").GetString());
        Assert.IsFalse(output.GetRawText().Contains("private-value", StringComparison.Ordinal));
        Assert.IsFalse(output.GetRawText().Contains(exposure, StringComparison.Ordinal));

        async Task DeniedAsync(InternalMcpToolInvocation request, string code)
        {
            var error = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => Handler().ExecuteAsync(request, default));
            Assert.AreEqual(code, error.Code);
            Assert.HasCount(2, publications);
        }

        await DeniedAsync(call with { WorkspaceId = new(Guid.NewGuid()) }, "store_tool_context_mismatch");
        await DeniedAsync(call with { Simulation = true }, "store_tool_simulation_read_only");
        await DeniedAsync(call with
        {
            Arguments = JsonSerializer.SerializeToElement(new
            { exposure, data = new[] { "one" }, idempotencyKey = "same", target = "other" })
        }, "store_tool_input_invalid");
        await DeniedAsync(call with
        {
            Arguments = JsonSerializer.SerializeToElement(new
            { exposure, data = new[] { "one", "two" }, idempotencyKey = "same" })
        }, "store_tool_input_invalid");
        port.Setup(service => service.AdmitAsync(design, producer, default))
            .ReturnsAsync(plan with { Destination = target with { Uid = Guid.NewGuid() } });
        await DeniedAsync(call, "store_tool_binding_changed");
        port.Setup(service => service.AdmitAsync(design, producer, default))
            .ThrowsAsync(new AuthorizationDeniedException("use"));
        await DeniedAsync(call, "store_tool_access_denied");
    }
}
