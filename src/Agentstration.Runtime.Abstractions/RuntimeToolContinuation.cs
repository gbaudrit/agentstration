using System.Text.Json.Serialization;

namespace Agentstration.Runtime.Abstractions;

/// <summary>Versioned contract for an opaque string continuation on a governed Tool.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RuntimeToolContinuation(int Version, string InputPath, string ResultPath)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpiryPath { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LifetimeSeconds { get; init; }
}
