using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Functions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Functions.Builtins;

/// <summary>Reuses pure property projection while retaining governed record and Artifact consumption.</summary>
public sealed partial class JsonProjectContentFunction(ArtifactManagementService artifacts, IArtifactDurableStore durable,
    ICurrentRequestContext current, IRequestContextScopeFactory scopes, INativeFunctionExecutionContext execution) : INativeTransformationFunction
{
    private readonly JsonProjectFunction engine = new();
    private readonly ArtifactFunctionContentReader reader = new(artifacts, durable, current, scopes);
    public NativeFunctionDescriptor Descriptor => engine.Descriptor;

    public async ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken ct)
    {
        var value = input.GetProperty("value");
        if (!input.TryGetProperty("target", out var target) || target.GetString() == "value") return await ProjectAsync(input, value, ct);
        if (target.GetString() != "contents" || value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 1
            || !value.TryGetProperty("artifacts", out var entries)) throw Invalid();
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > 100 || execution.InvocationId is null)
            throw Invalid();
        var output = new List<object>();
        foreach (var entry in entries.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("artifactId", out var identityValue)
                || identityValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(identityValue.GetString())) throw Invalid();
            var parentId = identityValue.GetString()!;
            var bytes = await reader.ReadAsync(entry, parentId, ct);
            using var document = JsonDocument.Parse(bytes);
            var records = entry.TryGetProperty("recordContract", out var record) && record.ValueKind == JsonValueKind.Object
                ? record.Deserialize<ResolvedDataContract>(JsonSerializerOptions.Web) : null;
            var business = records is null ? document.RootElement : JsonSerializer.SerializeToElement(new JsonRecordProjection
            { Value = document.RootElement, SelectionPath = "", RecordContract = records }, JsonSerializerOptions.Web);
            var projected = await ProjectAsync(input, business, ct);
            var projection = JsonRecordProjection.Parse(projected);
            var payload = JsonSerializer.SerializeToUtf8Bytes(projection?.Value ?? projected);
            var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
            var identity = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { execution.InvocationId, parentId, input = input.GetRawText(), digest })));
            ResolvedDataContract? contract = projection?.CollectionContract;
            if (projection is null && entry.TryGetProperty("dataContract", out var original)
                && original.Deserialize<ResolvedDataContract>(JsonSerializerOptions.Web) is { Schema: { } schema } declared)
            {
                try
                {
                    var snapshot = Snapshot(declared, schema);
                    var produced = JsonProjectionContracts.Project(snapshot, input);
                    contract = DataContracts.Declared(produced.Content, "function:json.project", "application/json")! with { Validated = true, Derivation = produced.Derivation };
                }
                catch (Exception error) when (error is ArgumentException or SchemaSelectionException or DataContractException)
                { throw Invalid(); }
            }
            output.Add(new
            {
                artifactId = "projected-" + identity,
                kind = "inline",
                disposition = "publishable",
                name = "projected.json",
                mediaType = "application/json",
                contentBase64 = Convert.ToBase64String(payload),
                digest = "sha256:" + digest,
                dataContract = contract,
                recordContract = projection?.RecordContract,
                provenance = new Dictionary<string, string>
                {
                    ["inputArtifactId"] = parentId,
                    ["inputSha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes.Span)),
                    ["transformation"] = "json.project@1.0.0"
                }
            });
        }
        var result = JsonSerializer.SerializeToElement(new { artifacts = output });
        if (JsonSerializer.SerializeToUtf8Bytes(result).Length > 512 * 1024) throw Invalid();
        return result;
    }

    private async ValueTask<JsonElement> ProjectAsync(JsonElement input, JsonElement value, CancellationToken ct)
    {
        try
        {
            var records = JsonRecordProjection.Parse(value);
            if (execution.SchemaBindings?.TryGetValue("inputSchema", out var expected) == true)
                DataContracts.Validate(DataContracts.Declared(expected.Content, "json.project/input"), records?.Value ?? value, "function-input");
            var parameters = input.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            parameters["value"] = records?.Value ?? value;
            parameters["target"] = JsonSerializer.SerializeToElement("value");
            JsonElement output;
            if (records is not null && input.TryGetProperty("properties", out _))
            {
                var items = new List<JsonElement>();
                foreach (var item in records.Value.EnumerateArray())
                {
                    parameters["value"] = item;
                    items.Add(await engine.ExecuteAsync(JsonSerializer.SerializeToElement(parameters), ct));
                }
                output = JsonSerializer.SerializeToElement(items);
            }
            else output = await engine.ExecuteAsync(JsonSerializer.SerializeToElement(parameters), ct);
            if (records is null) return output;
            var produced = JsonProjectionContracts.Project(Snapshot(records.RecordContract, records.RecordContract.Schema!.Value), input);
            var contract = DataContracts.Declared(produced.Content, "function:json.project/record", "application/json")! with
            { Validated = true, Derivation = produced.Derivation };
            var result = records with { Value = output, RecordContract = contract };
            result.Validate(ct);
            return JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);
        }
        catch (Exception error) when (error is ArgumentException or SchemaSelectionException or DataContractException)
        { throw Invalid(); }
    }

    private static SchemaBindingSnapshot Snapshot(ResolvedDataContract contract, JsonElement schema)
    {
        var evidence = contract.SchemaEvidence;
        return new(contract.Origin, SchemaFormatIds.JsonSchema, BuiltinJsonSchemaFormatHandler.Draft202012, schema,
            JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, BuiltinJsonSchemaFormatHandler.Draft202012, schema),
            evidence is null ? null : new() { Name = evidence.Name, Version = evidence.Version, ScopeRef = evidence.ScopeRef, Namespace = evidence.Namespace, SchemaPath = evidence.SchemaPath },
            evidence?.SchemaUid, evidence?.SchemaGeneration)
        { ParentDefinitionHash = evidence?.ParentDefinitionHash, Derivation = contract.Derivation };
    }
    private static TransformationFunctionException Invalid() => new("function_projection_contract_invalid", "Projection requires bounded object contents and a declared compatible record contract.");
}
