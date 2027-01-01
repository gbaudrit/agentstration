using System.Text.Json.Serialization;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Bootstrap.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<BootstrapDeclarativeStepState>))]
public enum BootstrapDeclarativeStepState
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("committed")] Committed,
    [JsonStringEnumMemberName("retained")] Retained,
    [JsonStringEnumMemberName("uncertain")] Uncertain,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("blocked")] Blocked,
    [JsonStringEnumMemberName("awaitingApproval")] AwaitingApproval,
    [JsonStringEnumMemberName("awaitingProvider")] AwaitingProvider,
    [JsonStringEnumMemberName("cancelled")] Cancelled
}

public sealed record BootstrapDeclarativeResumeRequest(string ExpectedFingerprint);

public sealed record BootstrapDeclarativeExecutionLease(string Worker, long Fence, DateTimeOffset ExpiresAt);

/// <summary>Exact native effect evidence, recorded separately from an approved logical action.</summary>
public sealed record BootstrapDeclarativeEffectReceipt(string ActionKey, ScopedResourceAddress? Address,
    BootstrapCompositionDependencyRevision? Revision, BootstrapApplicationTarget? CreatedWorkspace = null,
    string? ProviderReceipt = null, string? WorkspaceName = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapDerivedEffectReceipt? Derived { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapAepEnrollmentReceipt? AepEnrollment { get; init; }
    /// <summary>Canonical native Store state before a separately approved producer binding, excluding storage version fields.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeStateDigest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapUnlistReceipt? Unlist { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapDerivedNativeRevision? DataSourceProfilePublication { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapDerivedNativeRevision? ToolSetPublication { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackVariantNativeRevision? VariantPublication { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackVariantNativeRevision? VariantStoreProducer { get; init; }
}

public sealed record BootstrapUnlistReceipt(string LifecycleETag, bool Observed);

public sealed record BootstrapDerivedNativeRevision(ScopedResourceAddress Address, BootstrapCompositionDependencyRevision Revision);

public sealed record BootstrapDerivedEffectReceipt(string Kind, string NativeKey, Guid? OperationUid,
    string? RunId, IReadOnlyList<BootstrapDerivedNativeRevision> Outputs);

public sealed record BootstrapDeclarativeStep(string Id, string Key, BootstrapDeclarativeStepState State,
    int Attempts, DateTimeOffset? StartedAt = null, DateTimeOffset? CompletedAt = null,
    BootstrapDeclarativeEffectReceipt? Receipt = null, string? Code = null);

public sealed record BootstrapDeclarativeExecution(Guid ApplicationId, BootstrapDeclarativePlan ApprovedPlan,
    IReadOnlyList<BootstrapDeclarativeStep> Steps, long Fence = 0, BootstrapDeclarativeExecutionLease? Lease = null,
    BootstrapApplicationTarget? CreatedWorkspace = null, bool CancellationRequested = false,
    Guid? ReservedWorkspaceUid = null);
