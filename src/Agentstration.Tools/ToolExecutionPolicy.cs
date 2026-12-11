using System.Text.Json.Serialization;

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

    public static void Validate(ToolExecutionPolicy? policy)
    {
        if (policy is null || !Enum.IsDefined(policy.Mode))
            throw new ToolDefinitionValidationException("tool_execution_mode_invalid", "A valid Tool execution mode is required.");
        if (policy.AttemptTimeout < TimeSpan.FromSeconds(1)
            || policy.AttemptTimeout > TimeSpan.FromMinutes(15)
            || policy.AttemptTimeout > policy.TotalTimeout
            || policy.TotalTimeout > TimeSpan.FromHours(1))
            throw new ToolDefinitionValidationException("tool_definition_timeout_invalid",
                "The Tool attempt timeout must be between one second and 15 minutes. The total timeout must cover an attempt and be at most one hour.");
    }
}
