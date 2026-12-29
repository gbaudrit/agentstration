using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Contracts;

public static class RuntimeReferenceTransport
{
    public const string BasePath = "/api/internal/runtime/v1/references";
    public const string RegisterPath = BasePath + "/register";
    public const string ResolvePath = BasePath + "/resolve";
    public const int MaximumBodyBytes = 65_536;
    public const int MaximumBatchSize = 64;
}

public sealed class RuntimeReferenceTransportOptions
{
    public const string SectionName = "Agentstration:RuntimeReferences:Transport";

    public string? Origin { get; set; }
    public bool AllowInsecureHttp { get; set; }
    public int? InternalPort { get; set; }
    public int TimeoutSeconds { get; set; } = 10;

    public bool IsValid() => InternalPort is null or > 0 and <= 65_535
        && TimeoutSeconds is >= 1 and <= 30
        && (Origin is null || ParseOrigin() is not null);

    public Uri? ParseOrigin() =>
        Uri.TryCreate(Origin, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || AllowInsecureHttp && uri.Scheme == Uri.UriSchemeHttp)
        && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri : null;
}

public sealed record RuntimeReferenceRegistrationItem(ReferenceOrigin Origin, string Location, string Value);

public sealed record RuntimeReferenceRegistrationRequest(RuntimeAssignmentOwnershipProof Ownership,
    Guid TenantId, string RunId, IReadOnlyList<RuntimeReferenceRegistrationItem> Values);

public sealed record RuntimeReferenceRegistrationResponse(IReadOnlyList<string> Handles);

public sealed record RuntimeReferenceResolutionRequest(ResourceScopeRef Scope, string RootRunId,
    Guid RecipientId, IReadOnlyList<RuntimeReferenceResolutionItem> References)
{
    public RuntimeAssignmentTargetKind TargetKind { get; init; }
}

public sealed record RuntimeReferenceResolutionItem(string Handle, string Field);

public sealed record RuntimeReferenceResolutionResponse(IReadOnlyList<RuntimeReferenceResolutionResult> Results);

public sealed record RuntimeReferenceResolutionResult(string? Value, string? ErrorCode);
