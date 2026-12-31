using System.Text.Json.Serialization;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Tools;

[JsonConverter(typeof(JsonStringEnumConverter<ToolExecutionMode>))]
public enum ToolExecutionMode
{
    [JsonStringEnumMemberName("immediate")]
    Immediate,
    [JsonStringEnumMemberName("deferred")]
    Deferred
}

public sealed record ToolExecutionPolicy
{
    public ToolExecutionMode Mode { get; init; }
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromMinutes(15);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RetryPolicy? ModelCorrection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RetryPolicy? TechnicalRetry { get; init; }

    public TimeSpan GetAttemptBudget(TimeSpan elapsed)
    {
        var remaining = TotalTimeout - elapsed;
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        return remaining < AttemptTimeout ? remaining : AttemptTimeout;
    }

    public async ValueTask<T> ExecuteWithinBudgetAsync<T>(TimeProvider clock, long admittedAt, DateTimeOffset? runDeadline,
        Func<DateTimeOffset, CancellationToken, ValueTask<T>> invoke, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var remaining = GetAttemptBudget(clock.GetElapsedTime(admittedAt));
        if (runDeadline is { } limit && limit - now < remaining) remaining = limit - now;
        if (remaining <= TimeSpan.Zero) throw ExecutionTimedOut();
        using var budget = new CancellationTokenSource(remaining, clock);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, cancellationToken);
        try
        {
            var result = await invoke(now + remaining, execution.Token);
            execution.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw ExecutionTimedOut();
        }
    }

    private static ToolDefinitionInvocationException ExecutionTimedOut() =>
        new("tool_definition_timed_out", "The Tool exceeded its published execution budget.");

    public static void Validate(ToolExecutionPolicy? policy)
    {
        if (policy is null || !Enum.IsDefined(policy.Mode))
            throw new ToolDefinitionValidationException("tool_execution_mode_invalid", "A valid Tool execution mode is required.");
        if (policy.ModelCorrection is { IsValid: false } || policy.TechnicalRetry is { IsValid: false })
            throw new ToolDefinitionValidationException("tool_retry_policy_invalid", "Retry counts and delays must be nonnegative and the maximum delay must cover the initial delay.");
        if (policy.AttemptTimeout < TimeSpan.FromSeconds(1)
            || policy.AttemptTimeout > TimeSpan.FromMinutes(15)
            || policy.AttemptTimeout > policy.TotalTimeout
            || policy.TotalTimeout > TimeSpan.FromHours(1))
            throw new ToolDefinitionValidationException("tool_definition_timeout_invalid",
                "The Tool attempt timeout must be between one second and 15 minutes. The total timeout must cover an attempt and be at most one hour.");
    }
}
