using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed record FlowOrchestrationExecutionRequest(
    WorkspaceId WorkspaceId,
    string RunId,
    OrchestrationFlowDefinition Definition,
    JsonElement Input,
    string CorrelationId,
    IReadOnlyList<RuntimeExecutionBinding>? RuntimeBindings = null,
    DurableRuntimeStateReference? RuntimeState = null,
    InputRequest? AnsweredInput = null,
    FlowRunScope? Scope = null)
{
    public Agentstration.Schemas.InvocationDataContracts? ContractContext { get; init; }
}

public abstract record FlowExecutionEvent;

public sealed record FlowParticipantTurnStarted(string ParticipantId, int Turn) : FlowExecutionEvent;

public sealed record FlowParticipantDelta(string ParticipantId, string Content) : FlowExecutionEvent;

public sealed record FlowParticipantTurnCompleted(string ParticipantId, int Turn) : FlowExecutionEvent;

public sealed record FlowParticipantHandoff(string FromParticipantId, string ToParticipantId) : FlowExecutionEvent;

public sealed record FlowParticipantCompleted(FlowParticipantResult Result) : FlowExecutionEvent;

public sealed record FlowExecutionCompleted(FlowOrchestrationResult Result) : FlowExecutionEvent;

public sealed record FlowRuntimeBindingsResolved(IReadOnlyList<RuntimeExecutionBinding> Bindings) : FlowExecutionEvent;

public sealed record FlowExternalInputRequested(
    string RuntimeRequestId,
    string Prompt,
    InputRequestType Type,
    IReadOnlyList<string> Options,
    string? Source,
    DurableRuntimeStateReference RuntimeState) : FlowExecutionEvent;

public interface IFlowOrchestrationEngine
{
    IAsyncEnumerable<FlowExecutionEvent> ExecuteAsync(
        FlowOrchestrationExecutionRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class UnsupportedFlowOrchestrationEngine : IFlowOrchestrationEngine
{
    public async IAsyncEnumerable<FlowExecutionEvent> ExecuteAsync(
        FlowOrchestrationExecutionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        await Task.CompletedTask;
        throw new FlowValidationException(
            "flow_orchestration_engine_unavailable",
            $"No execution engine is configured for '{request.Definition.Strategy}' orchestration.");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
}
