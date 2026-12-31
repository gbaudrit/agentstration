using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

/// <summary>Server-only evidence for the exact page of a governed Query. No source values.</summary>
public sealed record RuntimeDirectQueryRead(Guid Tenant, Guid Workspace, Guid Principal, ResourceScopeRef Consumer, string QueryReference,
    Guid VersionUid, string DefinitionDigest, string ContractDigest, string Acquisition, Guid AcquisitionUid,
    string Publication, string ProtectedPage)
{
    public bool IsSnapshot { get; init; }
    public bool IsMaterialized { get; init; }
    public bool IsStandalone { get; init; }
    public override string ToString() => "[query receipt]";
}

public sealed record RuntimeQuerySourceTool(ResourceScopeRef Scope, ResourceNamespace Namespace, string Name, Guid Uid, long Generation,
    Guid ProviderUid, long ProviderGeneration);
/// <summary>Evidence carried in-process from an exact, observed Query result to capture storage.</summary>
public sealed record RuntimeQueryCaptureSource(RuntimeDirectQueryRead Read, RuntimeQuerySourceTool Tool);
