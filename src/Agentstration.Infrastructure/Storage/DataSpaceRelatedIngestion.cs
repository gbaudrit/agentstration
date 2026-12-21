using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.DataSpaces;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Storage;

internal sealed class DataSpaceRelatedIngestion(IStructuredIngestion admission, DataSpaceService spaces,
    StructuredDataSpaceStorage storage, IResourceScopeOperations scopes, TimeProvider clock, AscStructuredIngestionLimits limits) : IDataSpaceRelatedIngestion
{
    public async Task<DataSpaceRelatedPublication> PublishAsync(ScopedResourceAddress owner,
        DataSpaceRelatedIngestionRequest request, CancellationToken ct)
    {
        if (request.Child is null || request.Parent is null || request.Child.Destination != request.Parent.Destination
            || request.Child.Destination.Address != owner || request.Child.EntitySetUid == request.Parent.EntitySetUid
            || request.Child.TechnicalAdaptation is not null || request.Parent.TechnicalAdaptation is not null
            || request.RequestId is not { Length: > 0 and <= 128 } || request.RequestId.Any(char.IsControl)
            || request.Navigation is not { Length: > 0 and <= 128 }
            || request.Data.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new DataSpaceException("data_space_related_ingestion_invalid", "Choose two distinct sets in one adopted model and supply bounded logical input.");
        var consumer = scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        if (consumer != owner.ScopeRef)
            throw new DataSpaceException("data_space_related_ingestion_owner_required", "Related ingestion requires the owning scope.", 403);
        var child = await admission.AdmitAsync(request.Child, owner, ct);
        var parent = await admission.AdmitAsync(request.Parent, owner, ct);
        if (parent.LogicalSource.DefinitionHash != child.LogicalSource.DefinitionHash)
            throw new DataSpaceException("data_space_related_ingestion_source_invalid", "Both mappings need the same accepted logical input schema.");
        var target = await spaces.ResolveAsync(child.Destination, child.EntitySetUid, ct);
        var parentTarget = await spaces.ResolveAsync(parent.Destination, parent.EntitySetUid, ct);
        var data = JsonSerializer.SerializeToUtf8Bytes(request.Data);
        if (data.Length > limits.MaximumLogicalBytes)
            throw new DataSpaceException("data_space_related_ingestion_limit", "The related input exceeds its byte limit.");
        var source = child.LogicalSource;
        var binding = new StructuredIngestionBinding(
            Definition(source.Format, source.Dialect ?? BuiltinJsonSchemaFormatHandler.Draft202012, source.Source?.Version ?? "inline", source.Content),
            Definition("structural-selection", child.MappingVersion, child.MappingVersion, child.Mapping), CsdlDocumentModel.Ingestion, null);
        var relation = new AscRelatedSetBinding(parent.EntitySetUid.ToString("N"), parentTarget.EntitySet.Name,
            Definition("structural-selection", parent.MappingVersion, parent.MappingVersion, parent.Mapping), request.Navigation);
        var id = "related-" + AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new { owner, child.Destination.Uid, request.RequestId }));
        var requestInput = new AscStructuredIngest(id, clock.GetUtcNow().AddMinutes(2), id, request.Data, new("application/json", AscValidation.Digest(data)));
        var result = await storage.ExecuteAsync(target, new StorageResolutionContext(consumer, target.Space.Address), binding, null, true,
            (client, token) => client.IngestRelatedAsync(requestInput, token), ct, related: relation);
        if (result.ParentTarget.EntitySetId != relation.EntitySetId || result.InputDigest != requestInput.Input.Digest)
            throw new DataSpaceException("data_space_related_ingestion_evidence_invalid", "The related publication changed the accepted evidence.");
        return new(child.Destination, child.EntitySetUid, parent.EntitySetUid, id, result.ChildPublication.Digest,
            result.ChildPublication.SchemaDigest, result.InputDigest, result.ChildPublication.Count, result.ParentPublication.Count);
    }

    private static AscModelDefinition Definition(string format, string dialect, string version, JsonElement content) =>
        new(format, dialect, version, AscStructuredEvidence.Digest(content), content);
}
