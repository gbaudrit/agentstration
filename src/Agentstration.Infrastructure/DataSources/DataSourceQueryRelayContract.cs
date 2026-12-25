using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.DataSources;

internal sealed class DataSourceQueryRelayContract(IServiceProvider services) : IToolRelayContract
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string SnapshotTarget = AgentstrationToolProvider.ToolResourceName(SnapshotQueryToolDefinitionProvider.Name);
    private static readonly string Target = AgentstrationToolProvider.ToolResourceName(GovernedDataSourceQueryToolDefinitionProvider.Name);

    public async Task<(JsonElement Input, JsonElement? Output)> ResolveAsync(RelayToolDefinitionProperties relay,
        JsonElement input, JsonElement? output, CancellationToken cancellationToken)
    {
        var binding = GetBinding(relay);
        if (binding is null) return (input, output);
        var shape = (await ResolveVersionAsync(binding.Value, cancellationToken)).Shape;
        if (shape is null || relay.InputEnvelope is not null) return (input, output);
        if (relay.Target.Name == SnapshotTarget)
        {
            var offer = relay.Bindings.OfType<LiteralToolArgumentBinding>().Single(b => b.Path == "/offer")
                .Value.Deserialize<DataSourceSnapshotTool>(Json) ?? throw new JsonException();
            var limits = services.GetService<AscStructuredIngestionLimits>() ?? new();
            return (SnapshotQueryToolDefinitionProvider.Input(shape, offer, limits),
                JsonSerializer.SerializeToElement(new { type = "object" }));
        }
        var schema = JsonNode.Parse(input.GetRawText())!.AsObject();
        var request = JsonNode.Parse(shape.RequestSchema.GetRawText())!.AsObject();
        // Older published Query shapes can still contain an acquisition selector omitted by this relay.
        if (relay.Bindings.Any(value => value.Path == "/request/acquisitionId" || value is LiteralToolArgumentBinding { Path: "/acquisition" }))
            request["properties"]?.AsObject().Remove("acquisitionId");
        schema["properties"]!["request"] = request;
        return (JsonSerializer.SerializeToElement(schema, Json), shape.ResultSchema);
    }

    public async Task<bool> IsAvailableAsync(RelayToolDefinitionProperties relay, CancellationToken cancellationToken)
    {
        try
        {
            var binding = GetBinding(relay);
            if (binding is null) return true;
            var version = await ResolveVersionAsync(binding.Value, cancellationToken);
            await services.GetRequiredService<DataSourceDocumentAccessService>().EnsureSourceUseAsync(
                version.Definition.Selection, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is DataSourceValidationException or DataSourceAcquisitionException or ToolDefinitionValidationException
            or AuthorizationDeniedException or ResourceScopeAccessDeniedException or JsonException)
        {
            return false;
        }
    }

    private async Task<DataSourceQueryVersionResource> ResolveVersionAsync(
        (DataSourceQueryReference Reference, string Contract) binding, CancellationToken ct)
    {
        var version = await services.GetRequiredService<DataSourceQueryService>().ResolveAsync(binding.Reference, binding.Contract, ct);
        if (version.ContractDigest != binding.Contract)
            throw new ToolDefinitionValidationException("data_source_query_contract_mismatch", "The Query cannot satisfy the pinned Tool contract.");
        return version;
    }

    private static (DataSourceQueryReference Reference, string Contract)? GetBinding(RelayToolDefinitionProperties relay)
    {
        if (relay.Target.Name != Target && relay.Target.Name != SnapshotTarget) return null;
        var literals = relay.Bindings.OfType<LiteralToolArgumentBinding>().ToArray();
        if (relay.Target.Name == SnapshotTarget && (!literals.Any(b => b.Path == "/offer")
            || relay.InputEnvelope is not null || literals.Length != 3 || relay.Bindings.Count != 3))
            throw new ToolDefinitionValidationException("data_source_query_snapshot_tool", "Choose a reviewed Snapshot offer.");
        if (relay.Target.Name != SnapshotTarget && !literals.Any(value => value.Path == "/followCompatible" && value.Value.ValueKind == JsonValueKind.True)) return null;
        var reference = literals.FirstOrDefault(value => value.Path == "/query")?.Value.Deserialize<DataSourceQueryReference>(Json);
        var contract = literals.FirstOrDefault(value => value.Path == "/contract")?.Value.GetString();
        return reference is null || string.IsNullOrEmpty(contract)
            ? throw new ToolDefinitionValidationException("data_source_query_invalid", "The Tool must bind a Query and its contract.")
            : (reference, contract);
    }
}
