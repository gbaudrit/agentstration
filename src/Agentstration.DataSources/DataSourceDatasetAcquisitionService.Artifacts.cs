using System.Text.Json;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources;

public sealed partial class DataSourceDatasetAcquisitionService
{
    internal static (JsonRecordProjection Records, IReadOnlyList<DataSourceExpandedArtifact> Artifacts)? ExpandedOutput(JsonElement output)
    {
        try { return ExpandedOutputCore(output); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException
            || error is ArgumentException and not DataContractException)
        { throw Invalid("data_source_artifact_output_invalid", "Invalid inline Artifact result."); }
    }

    private static (JsonRecordProjection Records, IReadOnlyList<DataSourceExpandedArtifact> Artifacts)? ExpandedOutputCore(JsonElement output)
    {
        // An explicit inline publishable manifest is distinct from an ordinary business object containing artifacts.
        if (output.ValueKind != JsonValueKind.Object || output.EnumerateObject().Count() != 1
            || !output.TryGetProperty("artifacts", out var entries) || entries.ValueKind != JsonValueKind.Array
            || !entries.EnumerateArray().Any(entry => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("contentBase64", out _)
                && entry.TryGetProperty("kind", out var entryKind) && entryKind.ValueKind == JsonValueKind.String && entryKind.GetString() == "inline")) return null;
        if (entries.GetArrayLength() is < 1 or > JsonRecordProjection.MaximumRecords)
            throw Invalid("data_source_artifact_output_invalid", "An Artifact result requires a bounded non-empty manifest.");
        var records = new List<JsonElement>();
        var metadata = new List<DataSourceExpandedArtifact>();
        var total = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("artifactId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString()!.Length is < 1 or > 200
                || !entry.TryGetProperty("kind", out var kind) || kind.GetString() != "inline"
                || !entry.TryGetProperty("disposition", out var disposition) || disposition.GetString() != "publishable"
                || !entry.TryGetProperty("mediaType", out var media) || media.GetString() != "application/json"
                || !entry.TryGetProperty("contentBase64", out var content) || content.ValueKind != JsonValueKind.String || content.GetString()!.Length > 87384)
                throw Invalid("data_source_artifact_output_invalid", "Dataset Artifact outputs require bounded inline publishable JSON objects.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(content.GetString()!); }
            catch (FormatException) { throw Invalid("data_source_artifact_output_invalid", "Invalid Artifact content encoding."); }
            total = checked(total + bytes.Length);
            if (bytes.Length > 65536 || total > 512 * 1024
                || !entry.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String
                || !SameDigest(digest.GetString()!.Replace("sha256:", "", StringComparison.OrdinalIgnoreCase), Digest(bytes)))
                throw Invalid("data_source_artifact_output_invalid", "Artifact content differs from its bounded digest evidence.");
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw Invalid("data_source_artifact_output_invalid", "Dataset Artifact outputs must contain JSON objects.");
            var contract = entry.TryGetProperty("dataContract", out var declared) && declared.ValueKind == JsonValueKind.Object
                ? declared.Deserialize<ResolvedDataContract>(JsonSerializerOptions.Web) : null;
            if (contract is not null && DataContracts.Declared(contract.Schema, contract.Origin, contract.MediaType)?.Digest != contract.Digest)
                throw Invalid("data_source_artifact_output_invalid", "Artifact contract evidence is inconsistent.");
            DataContracts.Validate(contract, document.RootElement, "data-source-artifact-output");
            var provenance = entry.TryGetProperty("provenance", out var origin) && origin.ValueKind == JsonValueKind.Object
                ? origin.Deserialize<Dictionary<string, string>>(JsonSerializerOptions.Web) : null;
            var name = entry.TryGetProperty("name", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null;
            if (name?.Length > 256 || provenance?.Count > 32 || provenance?.Any(pair => pair.Key.Length > 128 || pair.Value is null || pair.Value.Length > 2048) == true)
                throw Invalid("data_source_artifact_output_invalid", "Artifact metadata exceeds its bounds.");
            records.Add(document.RootElement.Clone());
            metadata.Add(new(id.GetString()!, name, contract, provenance));
        }
        if (metadata.Select(item => item.Identity).Distinct(StringComparer.Ordinal).Count() != metadata.Count)
            throw Invalid("data_source_artifact_output_invalid", "Artifact output identities must be unique.");
        var common = metadata[0].DataContract;
        if (common?.Schema is null || metadata.Any(item => item.DataContract?.Digest != common.Digest))
            common = DataContracts.Declared(JsonSerializer.SerializeToElement(new { type = "object" }), "data-source-artifact-output", "application/json")!;
        var projection = new JsonRecordProjection { Value = JsonSerializer.SerializeToElement(records), RecordContract = common, SelectionPath = "" };
        projection.Validate();
        return (projection, metadata);
    }

    private async Task<DataSourceAcquisitionManifest> RegisterPublicationArtifactsAsync(DataSourceAcquisitionResource acquisition,
        StoragePublicationReference publication, ResolvedDataContract recordContract, string? step, CancellationToken ct)
    {
        var outputs = acquisition.ExpandedArtifacts;
        var members = outputs is null ? [publication] : StorageRecordSets.Members(publication);
        if (outputs is not null && members.Count != outputs.Count)
            throw Invalid("data_source_publication_conflict", "Artifact membership differs from the accepted expansion.");
        var result = new List<DataSourceAcquisitionArtifact>();
        for (var index = 0; index < members.Count; index++)
        {
            var member = members[index];
            var output = outputs?[index];
            var artifactContract = output?.DataContract;
            if (output is null)
                artifactContract = member.DataSpace is { } retained
                    ? DataContracts.Declared(JsonSerializer.SerializeToElement(new
                    {
                        type = "array",
                        minItems = retained.Members.Count,
                        maxItems = retained.Members.Count,
                        items = recordContract.Schema
                    }), "data-space/materialization", "application/json")! with
                    { Validated = true }
                    : JsonRecordProjection.Collection(recordContract);
            var materialization = new ArtifactStorageMaterialization(new(acquisition.WorkspaceId), member.Target,
                member.Key, member.Version, member.Length, member.Sha256, member)
            { RecordContract = outputs is null ? recordContract : null };
            var artifact = await execution.InWorkspaceAsync(() => artifacts.RegisterStoredAsync(new(
                "dataset:" + acquisition.Uid.ToString("N") + (output is null ? "" : ":member:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)), acquisition.FlowRunId,
                new(acquisition.DataSourceScopeRef, acquisition.DataSourceNamespace, DataSourceResourceKinds.DataSource, acquisition.DataSourceName),
                acquisition.Name, "application/json", materialization, ProducerFlowStepId: step, ProducerUid: acquisition.DataSourceUid,
                ProducerGeneration: acquisition.DataSourceGeneration, DataContract: artifactContract,
                Provenance: output?.Provenance), ct));
            result.Add(new()
            {
                ArtifactId = artifact.ArtifactId.ToString(),
                Kind = DataSourceArtifactKind.Durable,
                Disposition = DataSourceArtifactDisposition.Publishable,
                Name = output?.Name ?? acquisition.Name,
                MediaType = artifact.Receipt.MediaType,
                Digest = artifact.Receipt.Sha256
            });
        }
        return new() { Artifacts = result };
    }
}
