using Agentstration.Flows;
using Agentstration.Functions.Contracts;

namespace Agentstration.Web.FlowDesigner.Components;

public partial class FlowDesigner
{
    private FlowContentAnalysis? contentAnalysis;
    private string? contentAnalysisKey;
    private long contentAnalysisRevision;
    private bool contentContractsUpdating;

    private SequenceStepContract? ContentContractFor(string name) => contentAnalysis?.Functions.GetValueOrDefault(name);

    private async Task RefreshContentContractsAsync()
    {
        if (disposed || Editor.State.Resource is not { } resource) return;
        var consumer = ConsumerScopeRef ?? OwnerScope;
        var key = FunctionDigests.Compute(new { consumer, resource.ScopeRef, resource.FlowId, resource.Definition });
        if (key == contentAnalysisKey) return;
        contentAnalysisKey = key;
        var revision = ++contentAnalysisRevision;
        if (!resource.Definition.Steps.OfType<TransformFlowStepDefinition>().Any(step => step.Function is not null && step.Mode == "Content"))
        { contentAnalysis = null; contentContractsUpdating = false; return; }
        contentContractsUpdating = true;
        try
        {
            var result = await Resources.AnalyzeContentContractsAsync(new(consumer, resource.FlowId.Namespace, resource.Definition), targetCancellation?.Token ?? cancellation.Token);
            var current = Editor.State.Resource;
            if (disposed || revision != contentAnalysisRevision || current is null || current.FlowId != resource.FlowId
                || current.ScopeRef != resource.ScopeRef
                || FunctionDigests.Compute(new { consumer = ConsumerScopeRef ?? OwnerScope, resource.ScopeRef, resource.FlowId, Definition = current.Definition }) != key) return;
            contentAnalysis = result;
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (revision == contentAnalysisRevision) contentAnalysis = null;
        }
        finally
        {
            if (!disposed && revision == contentAnalysisRevision)
            {
                contentContractsUpdating = false;
                await InvokeAsync(StateHasChanged);
            }
        }
    }
}
