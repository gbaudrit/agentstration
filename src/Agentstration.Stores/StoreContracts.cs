using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Stores;

public static class StoreResourceKinds
{
    public const string Store = "Store";
}

public sealed record StoreDefinition(string DisplayName, StorageRevisionReference Storage, string? Description = null, bool Enabled = true)
{
    public IReadOnlyList<StoreDocumentCollection> Collections { get; init; } = [];
    public StoreProfileVersionReference? ProfileVersion { get; init; }
}

public sealed record StoreEntitySet(Guid Uid, string Name);

public sealed record StoreModelRevision(Guid Uid, string Version, SchemaBindingSnapshot Model,
    IReadOnlyList<StoreEntitySet> EntitySets, DateTimeOffset AdoptedAt);

public sealed record StoreResource : Resource
{
    public StoreDefinition Definition { get; init; } = null!;
    public IReadOnlyList<StoreModelRevision> ModelRevisions { get; init; } = [];
    public StoreProvisioningIntent? Provisioning { get; init; }
    public IReadOnlyList<StoreProducerBinding> Producers { get; init; } = [];
    public bool RequiresExplicitProducerBinding { get; init; }
}

public sealed record StoreReference(ScopedResourceAddress Address, Guid Uid, Guid ModelRevisionUid);

public sealed record StoreModelTarget(StoreResource Space, StoreModelRevision Revision, StoreEntitySet EntitySet);
public sealed record StoreCollectionTarget(StoreResource Store, StoreDocumentCollection Collection);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateStoreRequest(string Name, string DisplayName,
    ResourceScopeRef? ScopeRef = null, ResourceNamespace? Namespace = null, string? Description = null,
    IReadOnlyList<StoreDocumentCollection>? Collections = null, StoreProfileVersionReference? ProfileVersion = null,
    StoreProfileProperties? NewProfile = null);

public sealed record StoreProvisioningIntent(string ExpectedConfigurationDigest, bool RequiresEnsure)
{
    public InstanceResolutionKey? ResolutionKey { get; init; }
    public StoreBindingPolicy? Policy { get; init; }
    public DateTimeOffset? RetryAfter { get; init; }
    public string? Observation { get; init; }
    public IReadOnlyList<StoreUseReference> RetainedReferences { get; init; } = [];
    public IReadOnlyList<StoreUseLease> UseLeases { get; init; } = [];
}

public sealed record StoreUseReference(Guid GrantUid, DateTimeOffset? ExpiresAt)
{
    public long BindingGeneration { get; init; }
}

public sealed record StoreUseLease(Guid GrantUid, DateTimeOffset? ExpiresAt)
{
    public ResourceScopeRef? ExecutionScope { get; init; }
}

public interface IStoreExecutionLeaseReader
{
    Task<bool> IsActiveAsync(ResourceScopeRef scope, Guid assignmentUid, CancellationToken ct);
}

public sealed record AdoptStoreModelRequest(string Version, string Format, SchemaBinding Model,
    string? ExpectedSchemaHash = null);

public sealed record StoreModelChange(string EntitySet, string? PropertyPath, bool Added,
    string? PreviousDefault = null, string? Default = null);

public sealed record StoreModelAdoptionPreview(string? PreviousVersion, string Version, string DefinitionHash,
    IReadOnlyList<StoreModelChange> Changes, int ProducerCount, int MappingCount, int PublicationCount,
    bool HasMoreChanges = false)
{
    public const int MaximumChanges = 64;
}

public interface IStoreModelFormat
{
    string Format { get; }
    IReadOnlyList<string> EntitySets(SchemaBindingSnapshot model, CancellationToken cancellationToken);
    void EnsureAdditive(StoreModelRevision previous, SchemaBindingSnapshot next, CancellationToken ct);

    IReadOnlyList<StoreModelChange> CompareAdditive(StoreModelRevision previous, SchemaBindingSnapshot next, CancellationToken ct)
    {
        EnsureAdditive(previous, next, ct);
        return [];
    }
}

public interface IStoreCollectionSchemaValidator
{
    void Validate(StoreDocumentCollection collection, int index);
}

public interface IStoreProviderValidation
{
    Task CheckAsync(StoreModelTarget target, StorageResolutionContext consumer, CancellationToken cancellationToken);
}

public interface IStorePublicationQuery
{
    Task<StorageDocumentDescription> DescribeModelAsync(StoreReference reference, Guid entitySetUid,
        StorageResolutionContext consumer, CancellationToken ct) =>
        throw new StoreException("store_query_profile_unavailable", "The model query profile is unavailable.");
    Task<StorageQueryProfilePin> ValidateQueryAsync(StoreReference reference, Guid entitySetUid, JsonElement query,
        StorageQueryProfilePin? requestedProfile, CancellationToken ct) =>
        throw new StoreException("store_query_profile_unavailable", "The model query profile is unavailable.");
    Task<JsonElement> DescribeRecordSchemaAsync(StoreReference reference, Guid entitySetUid, CancellationToken ct) =>
        throw new StoreException("store_query_profile_unavailable", "The model query profile is unavailable.");
    Task<StorageDocumentDescription> DescribeRetainedModelAsync(StoreMaterializationReference publication,
        StorageResolutionContext consumer, CancellationToken ct) =>
        DescribeModelAsync(new(publication.Address, publication.StoreUid, publication.ModelRevisionUid), publication.EntitySetUid, consumer, ct);
    Task<StorageDocumentDescription> DescribeAsync(StoreMaterializationReference publication,
        StorageResolutionContext consumer, CancellationToken ct, Guid? readModelRevisionUid = null);
    Task<StorageDocumentPage> QueryAsync(StoreMaterializationReference publication,
        StorageResolutionContext consumer, StorageDocumentQuery request, CancellationToken ct, Guid? readModelRevisionUid = null);
}

public sealed class StoreException(string code, string message, int status = 422) : Exception(message)
{
    public bool IsPublicDiagnostic { get; init; }
    public string Code { get; } = code;
    public int Status { get; } = status;
}
