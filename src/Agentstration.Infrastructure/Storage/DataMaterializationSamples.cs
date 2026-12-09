using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.DataSources.Contracts;
using Agentstration.DataSpaces;
using Agentstration.Functions;
using Agentstration.Schemas;
using Agentstration.Storage;

namespace Agentstration.Infrastructure.Storage;

internal sealed class DataMaterializationSamples(ISourceAuthoringSamples samples, DataMaterializationService materializations,
    TransformationFunctionService transformations, AscStructuredIngestionLimits limits, StorageContentOptions contentLimits,
    TimeProvider clock) : IDataMaterializationSamples
{
    public async Task<DataMaterializationSamplePreview> PreviewAsync(PreviewDataMaterializationSampleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        SourceSample sample;
        try { sample = await samples.GetAsync(request.SampleId, ct); }
        catch (SourceSampleUnavailableException) { throw Unavailable(); }
        if (sample is not { IsRawOperationResponse: true, State: SourceSampleState.Ready, Value: { } captured })
            throw Unavailable();
        var review = await materializations.PreviewAsync(request.Design, ct);
        if (review.Fingerprint is null || review.Fingerprint != request.ExpectedFingerprint || review.Target is null || review.Mapping is null)
            throw new DataSpaceException("data_materialization_preview_stale", "Review the mapping before projecting the sample.", 409);
        if (request.Design.ScopeRef != sample.Consumer)
            throw Unavailable();

        try
        {
            var logical = captured;
            if (request.TechnicalAdaptation is { } reference)
            {
                var adaptation = await transformations.ResolveContentAdaptationAsync(reference, request.Design.ScopeRef, request.Design.Namespace, sample.Consumer, ct);
                if (!DataMaterializationService.SameDefinition(adaptation.Output, review.Source)
                    || captured.ValueKind != JsonValueKind.Object || !captured.TryGetProperty("content", out var content)
                    || content.ValueKind != JsonValueKind.String)
                    throw Unavailable();
                logical = await transformations.AdaptContentAsync(adaptation, content, request.Design.ScopeRef, request.Design.Namespace, sample.Consumer, ct);
            }
            var model = Definition(review.Target.Format, review.Target.Dialect!, review.Target.Content);
            var source = Definition(review.Source.Format, review.Source.Dialect ?? BuiltinJsonSchemaFormatHandler.Draft202012, review.Source.Content);
            var mapping = Definition("structural-selection", DataMaterializationService.MappingVersion, JsonSerializer.SerializeToElement(review.Mapping, JsonSerializerOptions.Web));
            var target = new AscDataSpaceTarget("sample", "sample", "sample", model.Digest);
            var binding = new AscModelBinding(target, review.Mapping.TargetEntitySet, model, source, mapping, CsdlDocumentModel.Ingestion);
            var context = new AscDocumentContext(new("sample", "sample", "sample"), new("sample") { Target = target },
                "sample", "sample", new("sample"))
            { ModelBinding = binding };
            var input = new AscStructuredIngest("sample", sample.ExpiresAt, "sample", logical,
                new("application/json", AscStructuredEvidence.Digest(logical)));
            if (clock.GetUtcNow() >= sample.ExpiresAt)
                throw Unavailable();
            var result = new CsdlDocumentModel(binding, limits).Materialize(context, input, ct);
            return new(result.Count, result.Take(contentLimits.MaximumPageSize).Select(record => record.Value).ToArray());
        }
        catch (AscException error)
        {
            throw new DataSpaceException("data_materialization_sample_invalid", error.Message);
        }
    }

    private static AscModelDefinition Definition(string format, string dialect, JsonElement content) =>
        new(format, dialect, "1", AscStructuredEvidence.Digest(content), content);

    private static DataSpaceException Unavailable() =>
        new("data_materialization_sample_unavailable", "The exact authorized sample is unavailable.", 404);
}
