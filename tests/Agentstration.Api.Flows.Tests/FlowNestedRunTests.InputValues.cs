using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChildTextInputReceivesTextOrASerializedObject(bool objectInput)
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var childGraph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = FlowInputValues.StringSchema,
            Steps = [new InputFlowStepDefinition { Name = "input" }, new OutputFlowStepDefinition { Name = "output", Schema = FlowInputValues.StringSchema, OutputMapping = JsonSerializer.SerializeToElement("${transition.output}") }],
            Transitions = [new("complete", "input", "completed", "output")]
        };
        await CreatePublishedGraphAsync(fixture, "child", childGraph);
        var parent = await CreatePublishedGraphAsync(fixture, "parent", ParentGraph());
        var runs = Service(fixture, new TestFlowRunQueue());
        var value = objectInput ? JsonSerializer.SerializeToElement(new { article = "Nantes", count = 2 }) : JsonSerializer.SerializeToElement("<rss>\n</rss>");
        var root = await runs.CreateAsync(parent.Value.Id, "1.0.0", "local", FlowRunTrigger.Manual,
            "tester", "text-child", JsonSerializer.SerializeToElement(new { article = "Nantes" }), TestScope, default);
        var child = await runs.CreateOrGetAssignedChildAsync(TestScope.WorkspaceId, root.Value.Id, "analyze", value, "flowCall", null, default);
        Assert.AreEqual(JsonValueKind.String, child.Value.Input.ValueKind);
        Assert.AreEqual(objectInput ? JsonSerializer.Serialize(value) : value.GetString(), child.Value.Input.GetString());
        Assert.AreEqual(root.Value.Scope, child.Value.Scope);
    }

    [TestMethod]
    public void ObjectWithoutBusinessContractStillRejectsTextAndTextIsNotParsedAsJson()
    {
        var graph = new FlowGraphDefinition { EntryStep = "input", Steps = [new InputFlowStepDefinition { Name = "input" }] };
        var text = JsonSerializer.SerializeToElement("{\"id\":1}");
        Assert.ThrowsExactly<FlowValidationException>(() => FlowRunService.ValidateInput(graph.ResolveInputSchema(), text));
        var unchanged = FlowInputValues.AdaptChildInput(text, FlowInputValues.ObjectSchema);
        Assert.AreEqual(JsonValueKind.String, unchanged.ValueKind);
        Assert.ThrowsExactly<FlowValidationException>(() => FlowRunService.ValidateInput(FlowInputValues.ObjectSchema, unchanged));
        Assert.ThrowsExactly<FlowValidationException>(() => FlowInputValues.AdaptChildInput(JsonSerializer.SerializeToElement(new { content = new string('x', 64) }), FlowInputValues.StringSchema, 16));
        Assert.AreEqual("object", graph.ResolveInputSchema()!.Value.GetProperty("type").GetString());
    }
}
