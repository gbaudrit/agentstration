using System.Text.Json;
using Agentstration.DataSpaces;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.AspNetCore.DataProtection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DataSpaceIngestionToolTests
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
        var target = new DataSpaceReference(new(owner, ResourceNamespace.Default, "DataSpace", "items"), Guid.NewGuid(), Guid.NewGuid());
        var design = new StructuredIngestionDesign(target, Guid.NewGuid());
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"array","items":{"type":"string"},"maxItems":1}""");
        var plan = new AcceptedStructuredIngestion(target, design.EntitySetUid, new("input", "json-schema", null, schema, "source"),
            JsonSerializer.SerializeToElement(new { }), "1", producer, null);
        var protection = new EphemeralDataProtectionProvider();
        var exposure = protection.CreateProtector(DataSpaceIngestionExposure.Purpose).Protect(JsonSerializer.Serialize(
            new DataSpaceIngestionExposure(design, producer, DataSpaceIngestionExposure.Digest(plan)), JsonSerializerOptions.Web));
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
        DataSpaceIngestionTool Handler() => new(port.Object, current, TimeProvider.System, protection);
        var args = JsonSerializer.SerializeToElement(new { exposure, data = new[] { "private-value" }, idempotencyKey = "same" });
        var call = new InternalMcpToolInvocation(caller.TenantId, new(caller.WorkspaceId), caller.PrincipalId, "first", null, args,
            kind, "caller", "run", kind == ToolDefinitionCallerKind.Flow ? "step" : null);
        await Assert.ThrowsAsync<TimeoutException>(() => Handler().ExecuteAsync(call, default));
        var result = await Handler().ExecuteAsync(call with { CallId = "retry" }, default);
        Assert.IsNotNull(result);
        var output = result.Value;
        Assert.AreEqual(target.Uid, output.GetProperty("dataSpaceUid").GetGuid());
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

        await DeniedAsync(call with { WorkspaceId = new(Guid.NewGuid()) }, "data_space_tool_context_mismatch");
        await DeniedAsync(call with { Simulation = true }, "data_space_tool_simulation_read_only");
        await DeniedAsync(call with
        {
            Arguments = JsonSerializer.SerializeToElement(new
            { exposure, data = new[] { "one" }, idempotencyKey = "same", target = "other" })
        }, "data_space_tool_input_invalid");
        await DeniedAsync(call with
        {
            Arguments = JsonSerializer.SerializeToElement(new
            { exposure, data = new[] { "one", "two" }, idempotencyKey = "same" })
        }, "data_space_tool_input_invalid");
        port.Setup(service => service.AdmitAsync(design, producer, default))
            .ReturnsAsync(plan with { Destination = target with { Uid = Guid.NewGuid() } });
        await DeniedAsync(call, "data_space_tool_binding_changed");
        port.Setup(service => service.AdmitAsync(design, producer, default))
            .ThrowsAsync(new AuthorizationDeniedException("use"));
        await DeniedAsync(call, "data_space_tool_access_denied");
    }
}
