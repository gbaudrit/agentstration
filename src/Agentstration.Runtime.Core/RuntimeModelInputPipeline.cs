using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed record RuntimeModelInput(
    IReadOnlyList<RuntimeGovernedModelMessage> Messages,
    IReadOnlyList<string> PreparedContext);

public sealed partial record RuntimeModelInputContext(
    ResourceScopeRef Scope,
    Guid PrincipalId,
    string RunId,
    string RootRunId,
    Guid TurnId,
    Guid TurnAttemptId,
    Guid? StepExecutionId,
    RuntimeExecutionAgentMaterial Agent,
    bool TransientPayloads);

public interface IRuntimeModelInputProcessor
{
    string Id { get; }
    int Order { get; }

    // Keep source records intact and preserve order, roles, Tool call IDs and protocol fields.
    ValueTask<RuntimeModelInput> ProcessAsync(RuntimeModelInput input, RuntimeModelInputContext context,
        CancellationToken cancellationToken);
}

public sealed class RuntimeModelInputPipeline
{
    private readonly IRuntimeModelInputProcessor[] processors;

    public RuntimeModelInputPipeline(IEnumerable<IRuntimeModelInputProcessor> processors)
    {
        this.processors = processors.OrderBy(processor => processor.Order)
            .ThenBy(processor => processor.Id, StringComparer.Ordinal).ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var processor in this.processors)
        {
            if (string.IsNullOrWhiteSpace(processor.Id) || !ids.Add(processor.Id))
                throw new InvalidOperationException("Model input processors require unique non-empty identifiers.");
        }
    }

    public async ValueTask<RuntimeModelInput> ProcessAsync(RuntimeModelInput input, RuntimeModelInputContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var processor in processors)
        {
            input = await processor.ProcessAsync(input, context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return input;
    }
}
