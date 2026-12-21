using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Functions.Contracts;
using Agentstration.Web.FlowDesigner.Backend;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.FlowDesigner.Components.Functions;

public abstract class FunctionContentEditorBase : ComponentBase
{
    [Parameter, EditorRequired] public ResolvedTransformationFunction Function { get; set; } = default!;
    [Parameter, EditorRequired] public FlowCompositionCall Value { get; set; } = default!;
    [Parameter] public SequenceStepContract? Contract { get; set; }
    [Parameter] public bool ReadOnly { get; set; }
    [Parameter] public IReadOnlyList<FlowDesignerSchemaVersion> SchemaVersions { get; set; } = [];
    [Parameter] public EventCallback<FlowCompositionCall> ValueChanged { get; set; }
    protected Task ChangeAsync(FlowCompositionCall value) => ReadOnly ? Task.CompletedTask : ValueChanged.InvokeAsync(value);
    protected Task ParametersAsync(JsonElement value) => ChangeAsync(FlowFunctionConfiguration.UpdateParameters(Value, value));
}
