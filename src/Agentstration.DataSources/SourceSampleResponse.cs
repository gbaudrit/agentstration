using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Schemas;

namespace Agentstration.DataSources;

internal static class SourceSampleResponse
{
    internal static async Task<SourceSample> CaptureAsync(SourceSample sample, JsonElement value,
        JsonElement declared, string operationName, OperationContentContract? adoptedContent, ISchemaFormatRegistry formats,
        CancellationToken ct)
    {
        var validTransport = true;
        try
        {
            DataSourceDatasetCompositionService.ValidateValue(declared, value, SourceSampleService.MaximumSampleBytes);
            if (sample.Acquisition.OutputSchemaSnapshot is { } raw)
                DataContracts.Validate(DataContracts.Declared(JsonSchemaSelection.Select(raw.Content), raw.Path), value, "sample-operation");
        }
        catch (DataSourceValidationException) { validTransport = false; }
        catch (DataContractException) { validTransport = false; }
        var content = await OperationContentValidation.ValidateAsync(adoptedContent, value, formats, ct);
        return sample with
        {
            ContentContract = adoptedContent?.Schema,
            State = validTransport && content.IsValid ? SourceSampleState.Ready : SourceSampleState.Invalid,
            Value = value.Clone(),
            Contract = sample.Acquisition.OutputSchemaSnapshot ?? new("operation:" + operationName, SchemaFormatIds.JsonSchema,
                BuiltinJsonSchemaFormatHandler.Draft202012, declared.Clone(),
                JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, BuiltinJsonSchemaFormatHandler.Draft202012, declared)),
            ErrorCode = !validTransport ? "source_sample_transport_invalid" : content.Issues.FirstOrDefault()?.Code
        };
    }

    internal static JsonElement RequireConformantValue(SourceSample sample) =>
        sample.State == SourceSampleState.Ready && sample.Value is { } value
            ? value
            : throw DataSourceAcquisitionException.ForSample("source_sample_not_conformant");
}
