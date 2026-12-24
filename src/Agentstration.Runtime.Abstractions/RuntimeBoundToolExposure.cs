using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

public sealed record RuntimeBoundResourceReference(ScopedResourceAddress Address, Guid Uid);
public sealed record RuntimeBoundContractReference(ScopedResourceAddress Address, Guid Uid, string Digest);

public sealed record RuntimeKnowledgeDataSource(ScopedResourceAddress Address, Guid Uid, long Generation)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SnapshotRelease { get; init; }
    public string? Operation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewedDigest { get; init; }
}

public interface IRuntimeKnowledgeToolAcquisition
{
    Task PrepareAsync(ToolExecutionContext context, CancellationToken cancellationToken);
    Task<JsonElement> AcquireAsync(ToolExecutionContext context, CancellationToken cancellationToken);
}

/// <summary>Core-side admission evidence for one use of an existing operation.</summary>
public sealed record RuntimeBoundToolExposure(
    string Kind, ResourceScopeRef Scope, string RunId, string InvocationId, string ParticipantId, Guid BindingUid,
    string Alias, string Operation, string? Profile, string? ProfileVersion, string MappingDigest,
    RuntimeBoundContractReference Contract, IReadOnlyDictionary<string, RuntimeBoundResourceReference> Resources)
{
    [System.Text.Json.Serialization.JsonIgnore] public Guid? AssignmentId { get; init; }

    public string Id => "exposure-" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new
        {
            Kind,
            Scope,
            RunId,
            InvocationId,
            ParticipantId,
            BindingUid,
            Alias,
            Operation,
            Profile,
            ProfileVersion,
            MappingDigest,
            Contract,
            Resources = Resources.OrderBy(role => role.Key, StringComparer.Ordinal)
        },
        JsonSerializerOptions.Web)));
}

public interface IRuntimeBoundToolInvoker
{
    Task ValidateAsync(ToolExecutionContext context, CancellationToken cancellationToken);
    Task<JsonElement> InvokeAsync(ToolExecutionContext context, DateTimeOffset deadline, CancellationToken cancellationToken);
}
