using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSpaces;

public static class DataSpaceResourceKinds
{
    public const string DataSpace = "DataSpace";
}

public sealed record DataSpaceDefinition(string DisplayName, StorageRevisionReference Storage, string? Description = null, bool Enabled = true);

public sealed record DataSpaceEntitySet(Guid Uid, string Name);

public sealed record DataSpaceModelRevision(Guid Uid, string Version, SchemaBindingSnapshot Model,
    IReadOnlyList<DataSpaceEntitySet> EntitySets, DateTimeOffset AdoptedAt);

public sealed record DataSpaceResource : Resource
{
    public DataSpaceDefinition Definition { get; init; } = null!;
    public IReadOnlyList<DataSpaceModelRevision> ModelRevisions { get; init; } = [];
}

public sealed record DataSpaceReference(ScopedResourceAddress Address, Guid Uid, Guid ModelRevisionUid);

public sealed record DataSpaceModelTarget(DataSpaceResource Space, DataSpaceModelRevision Revision, DataSpaceEntitySet EntitySet);

public sealed record CreateDataSpaceRequest(string Name, DataSpaceDefinition Definition,
    ResourceScopeRef? ScopeRef = null, ResourceNamespace? Namespace = null);

public sealed record AdoptDataSpaceModelRequest(string Version, string Format, SchemaBinding Model,
    string? ExpectedSchemaHash = null);

public interface IDataSpaceModelFormat
{
    string Format { get; }
    IReadOnlyList<string> EntitySets(SchemaBindingSnapshot model, CancellationToken cancellationToken);
    void EnsureAdditive(DataSpaceModelRevision previous, SchemaBindingSnapshot next, CancellationToken ct);
}

public interface IDataSpaceProviderValidation
{
    Task CheckAsync(DataSpaceModelTarget target, StorageResolutionContext consumer, CancellationToken cancellationToken);
}

public interface IDataSpacePublicationQuery
{
    Task<StorageDocumentDescription> DescribeModelAsync(DataSpaceReference reference, Guid entitySetUid,
        StorageResolutionContext consumer, CancellationToken ct) =>
        throw new DataSpaceException("data_space_query_profile_unavailable", "The model query profile is unavailable.");
    Task<StorageQueryProfilePin> ValidateQueryAsync(DataSpaceReference reference, Guid entitySetUid, JsonElement query,
        StorageQueryProfilePin? requestedProfile, CancellationToken ct) =>
        throw new DataSpaceException("data_space_query_profile_unavailable", "The model query profile is unavailable.");
    Task<JsonElement> DescribeRecordSchemaAsync(DataSpaceReference reference, Guid entitySetUid, CancellationToken ct) =>
        throw new DataSpaceException("data_space_query_profile_unavailable", "The model query profile is unavailable.");
    Task<StorageDocumentDescription> DescribeRetainedModelAsync(DataSpaceMaterializationReference publication,
        StorageResolutionContext consumer, CancellationToken ct) =>
        DescribeModelAsync(new(publication.Address, publication.DataSpaceUid, publication.ModelRevisionUid), publication.EntitySetUid, consumer, ct);
    Task<StorageDocumentDescription> DescribeAsync(DataSpaceMaterializationReference publication,
        StorageResolutionContext consumer, CancellationToken ct, Guid? readModelRevisionUid = null);
    Task<StorageDocumentPage> QueryAsync(DataSpaceMaterializationReference publication,
        StorageResolutionContext consumer, StorageDocumentQuery request, CancellationToken ct, Guid? readModelRevisionUid = null);
}

public sealed class DataSpaceException(string code, string message, int status = 422) : Exception(message)
{
    public bool IsPublicDiagnostic { get; init; }
    public string Code { get; } = code;
    public int Status { get; } = status;
}
