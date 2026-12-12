using System.Text.Json;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources.Contracts;

/// <summary>Exact consumed representation shared by Knowledge execution and its sample preparation.</summary>
public static class DataSourceDatasetContent
{
    public static IReadOnlyList<DataSourceConsumedArtifact> Artifacts(DataSourceAcquisitionResource acquisition, JsonElement records)
    {
        if (acquisition.ExpandedArtifacts is not { } expanded)
        {
            var count = acquisition.Publication?.DataSpace?.Members.Count;
            if (count is not null && records.GetArrayLength() != count)
                throw new ArgumentException("Consumed record count differs from the accepted publication.", nameof(records));
            var maximumRecords = count ?? StorageRecordSets.MaximumRecords;
            var bytes = StorageRecordSets.Encode(records.EnumerateArray().ToArray(), maximumRecords);
            return [new(acquisition.Manifest?.Artifacts.SingleOrDefault()?.ArtifactId ?? "direct-" + acquisition.Uid.ToString("N"),
                StorageRecordSets.Digest(bytes), Convert.ToBase64String(bytes),
                acquisition.RecordContract is { } contract ? JsonRecordProjection.Collection(contract, maximumRecords: maximumRecords) : null, acquisition.RecordContract)];
        }
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() != expanded.Count
            || acquisition.Manifest is { } manifest && manifest.Artifacts.Count != expanded.Count)
            throw new ArgumentException("Consumed Artifact membership differs from the accepted output.", nameof(records));
        return records.EnumerateArray().Select((value, index) =>
        {
            var bytes = StorageDocumentEncoding.Encode(value);
            var digest = StorageRecordSets.Digest(bytes);
            var artifact = acquisition.Manifest?.Artifacts[index];
            if (artifact?.Digest is { } expected && !string.Equals(expected, digest, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Consumed Artifact content differs from its publication.", nameof(records));
            return new DataSourceConsumedArtifact(artifact?.ArtifactId ?? "direct-" + acquisition.Uid.ToString("N") + "-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                digest, Convert.ToBase64String(bytes), expanded[index].DataContract, null)
            { Name = expanded[index].Name, Provenance = expanded[index].Provenance };
        }).ToArray();
    }
}

public sealed record DataSourceConsumedArtifact(string ArtifactId, string Digest, string ContentBase64,
    ResolvedDataContract? DataContract, ResolvedDataContract? RecordContract)
{
    public string Kind => "inline";
    public string Disposition => "publishable";
    public string MediaType => "application/json";
    public string? Name { get; init; }
    public IReadOnlyDictionary<string, string>? Provenance { get; init; }
}
