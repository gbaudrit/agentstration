using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge.Contracts;

public static class ProjectionKinds
{
    public const string Projection = "Projection";
    public const string Run = "ProjectionRun";
}

public record ProjectionDefinition
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KnowledgeVersionReference? KnowledgeVersion { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public bool Enabled { get; init; } = true;
    public JsonElement ProjectionParameters { get; init; } = JsonSerializer.SerializeToElement(new { });
    public IReadOnlyList<KnowledgeDataSourceBinding> DataSources { get; init; } = [];
    public KnowledgeFlowTarget? ProjectionFlow { get; init; }
    public KnowledgeFlowTarget? RetrievalFlow { get; init; }
    public KnowledgeOutputStorage? Output { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StructuredIngestionDesign? StructuredOutput { get; init; }
    public KnowledgeProjectionPolicy? Lifecycle { get; init; }
    public FlowCallReference? Orchestration { get; init; }
    public IReadOnlyList<FlowCompositionCall> Transformations { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<FlowCompositionCall>> Compositions { get; init; }
        = new Dictionary<string, IReadOnlyList<FlowCompositionCall>>();
}

public sealed record ProjectionResource : Resource
{
    public required ProjectionDefinition Definition { get; init; }
    public ResolvedProjectionComposition? Composition { get; init; }
    public string Digest { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectionPackVariantReceipt? PackVariantReceipt { get; init; }

    [JsonIgnore]
    public bool CanProduceSnapshot => Definition.RetrievalFlow is not null || Definition.Output is not null
        || Definition.StructuredOutput is not null || Composition is null
        || Composition.DataSources.Any(input => input.Store is not null);
}

public sealed record ProjectionPackVariantReceipt(Guid ApplicationId, string ActionKey, string PreviousETag,
    Guid FlowUid, string FlowVersion, string FlowETag, string FlowDefinitionHash)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectionStoreProducerReceipt? StoreProducer { get; init; }
}

public sealed record ProjectionStoreProducerPin(ScopedResourceAddress Address, Guid StoreUid, long StoreGeneration,
    string PreviousETag, Guid BindingUid);

public sealed record ProjectionStoreProducerReceipt(ProjectionStoreProducerPin Previous, string ETag);

public sealed record ProjectionReference(ScopedResourceAddress Address, Guid Uid, long Generation, string Digest);

public sealed record CreateProjectionRequest(string Name, ProjectionDefinition Definition, ResourceScopeRef? ScopeRef = null,
    ResourceNamespace? Namespace = null);

public sealed record ProjectionStoreEvidence(ScopedResourceAddress Address, Guid StoreUid, StoreProfileVersionReference ProfileVersion,
    Guid ModelRevisionUid, Guid EntitySetUid, DataMaterializationReference Materialization);
