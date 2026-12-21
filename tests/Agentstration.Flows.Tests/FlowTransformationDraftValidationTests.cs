using System.Text.Json;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowTransformationDraftValidationTests
{
    [TestMethod]
    [DataRow("""{"type":"object","oneOf":[]}""")]
    [DataRow("""{"type":"invalid"}""")]
    public async Task InvalidTransformationContractsCreateNeitherResourceNorDraft(string schema)
    {
        var workspace = new WorkspaceId(Guid.Parse("a1d20520-06fb-4c7a-9b2b-ef3fb794a5a9"));
        var owner = ResourceScopeRef.Workspace(workspace.Value);
        var id = new FlowId("invalid-transformation");
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        repository.Setup(r => r.GetDraftExactAsync(workspace, owner, id, default)).ReturnsAsync((StoredFlowDraft?)null);
        repository.Setup(r => r.GetExactAsync(owner, id, default)).ReturnsAsync((StoredFlow?)null);
        var flows = new FlowService(repository.Object, TimeProvider.System, [], schemaBindingResolver: null!);
        var drafts = new FlowDraftService(repository.Object, flows, validator: null!, TimeProvider.System);
        using var invalid = JsonDocument.Parse(schema);
        var input = JsonSerializer.SerializeToElement(new { type = "object" });
        var command = new CreateFlowDraftCommand(id.Value, "Invalid transformation", null, null, "EmptyFlow")
        {
            Transformation = new(input, invalid.RootElement)
        };

        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => drafts.CreateAsync(workspace, command, default));

        Assert.AreEqual("flow_transformation_contract_invalid", error.Code);
        repository.Verify(r => r.CreateAsync(It.IsAny<FlowResource>(), It.IsAny<CancellationToken>()), Times.Never());
        repository.Verify(r => r.CreateDraftAsync(It.IsAny<FlowDraft>(), It.IsAny<CancellationToken>()), Times.Never());
    }
}
