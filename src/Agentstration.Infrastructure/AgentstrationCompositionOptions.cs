using Agentstration.Infrastructure.Agents;
using Agentstration.Infrastructure.Sources;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure;

/// <summary>Configuration for the standalone application's module composition.</summary>
public sealed record AgentstrationCompositionOptions
{
    public required string DataDirectory { get; init; }
    public string? LocalStorageRootDirectory { get; init; }
    public AiProviderOptions Ai { get; init; } = new("Deterministic", new Uri("http://localhost/"), "deterministic", null);
    public AgentstrationStorageOptions Storage { get; init; } = new();
    public Agentstration.Asc.Abstractions.AscStructuredIngestionLimits StructuredIngestion { get; init; } = new();
    public Agentstration.Artifacts.Contracts.ArtifactStorageReferenceLimits ArtifactStorageReferences { get; init; } = new();
    public Agentstration.Storage.StorageContentOptions StorageContent { get; init; } = new();
    public Agentstration.Knowledge.KnowledgeAccessOptions KnowledgeAccess { get; init; } = new();
    public Agentstration.DataSources.DataSourceContentOptions DataSourceContent { get; init; } = new();
    public Agentstration.Schemas.XmlContentOptions XmlContent { get; init; } = new();
    public Agentstration.Functions.FunctionContentOptions FunctionContent { get; init; } = new();
    public Agentstration.Flows.Application.FlowContentOptions FlowContent { get; init; } = new();
    public string? ControlPlaneConnectionString { get; init; }
    public string? WorkPlaneConnectionString { get; init; }
    public string? FlowConnectionString { get; init; }
    public string? RuntimeConnectionString { get; init; }
    public bool EnableHostedServices { get; init; } = true;
    public SourceVerificationIndexOptions SourceVerificationIndex { get; init; } = new();
    public SourceRegistryTransportOptions SourceRegistryTransport { get; init; } = new();
    public RuntimeWorkerLeaseOptions RuntimeWorkerLease { get; init; } = new();
    public RuntimeWorkerDispatchOptions RuntimeWorkerDispatch { get; init; } = new();
    public RuntimeDeferredToolOptions? DeferredTools { get; init; }
    public ReferenceProcessingOptions ReferenceProcessing { get; init; } = new();
    public Agentstration.Runtime.Abstractions.ToolRetryDefaults? ToolRetries { get; init; }
}
