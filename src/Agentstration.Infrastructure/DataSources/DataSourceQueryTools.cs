using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Notifications;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Core;
using Agentstration.Storage;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.DataSources;

public sealed class DataSourceQueryToolResolver(InternalMcpToolProjectionService projection, IResourceStore resources) : IDataSourceQueryToolResolver
{
    public Task<ToolRelayTarget> ResolveAsync(ResourceScopeRef consumer, CancellationToken ct) =>
        ResolveAsync(consumer, DataSourceQueryToolDefinitionProvider.Name, ct);
    public Task<ToolRelayTarget> ResolveSnapshotAsync(ResourceScopeRef consumer, CancellationToken ct) =>
        ResolveAsync(consumer, SnapshotQueryToolDefinitionProvider.Name, ct);
    public Task<ToolRelayTarget> ResolveGovernedAsync(ResourceScopeRef consumer, CancellationToken ct) =>
        ResolveAsync(consumer, GovernedDataSourceQueryToolDefinitionProvider.Name, ct);

    private async Task<ToolRelayTarget> ResolveAsync(ResourceScopeRef consumer, string name, CancellationToken ct)
    {
        var scope = consumer.Kind == ResourceScopeKind.Workspace ? consumer : ResourceScopeRef.Instance;
        await projection.EnsureAsync(scope, ResourceNamespace.Default, ct);
        name = AgentstrationToolProvider.ToolResourceName(name);
        var tool = (await resources.GetExactAsync<ToolResource>(new(scope, ResourceNamespace.Default, ToolResourceKinds.Tool, name), ct))!.Value;
        return new() { Name = name, ScopeRef = scope, Namespace = ResourceNamespace.Default, Uid = tool.Uid, Generation = tool.Generation };
    }
}

public sealed class DataSourceQueryToolDefinitionProvider : IInternalMcpToolDefinitionProvider
{
    public const string Name = "datasource.queries.execute";
    public InternalMcpToolDefinition Definition => Value;
    internal static InternalMcpToolDefinition Value { get; } = new(Name, "Execute a published Data Source Query",
        "Execute a named Query. Omit its version to resolve the latest publication at the beginning of the call. Requires current Query/Source Use and execution rights. A relay may fix the Query, contract and acquisition. Continue with request.cursor only; the resolved Query version and acquisition stay fixed during pagination. Starts no acquisition.",
        JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{
          "query":{"type":"object","properties":{
            "query":{"type":"object","properties":{"name":{"type":"string"},"scopeRef":{"type":"string"},"namespace":{"type":"string"}},"required":["name","scopeRef","namespace"],"additionalProperties":false},
            "queryUid":{"type":"string"},"version":{"type":"string","maxLength":32}},"required":["query","queryUid"],"additionalProperties":false},
          "contract":{"type":"string"},
          "acquisition":{"type":"object","properties":{"id":{"type":"string","maxLength":128},"uid":{"type":"string"}},"required":["id","uid"],"additionalProperties":false},
          "request":{"type":"object","properties":{"pageSize":{"type":"integer","minimum":1},"acquisitionId":{"type":"string","maxLength":128},"cursor":{"type":"string"}},"additionalProperties":false}
        },"required":["query"],"additionalProperties":false}
        """), JsonSerializer.SerializeToElement(new { type = "object" }), ExposeThroughMcp: false);
}

public sealed class GovernedDataSourceQueryToolDefinitionProvider : IInternalMcpToolDefinitionProvider
{
    public const string Name = "datasource.queries.execute-governed";
    public InternalMcpToolDefinition Definition => Value;
    internal static InternalMcpToolDefinition Value { get; } = Build();

    private static InternalMcpToolDefinition Build()
    {
        var input = System.Text.Json.Nodes.JsonNode.Parse(DataSourceQueryToolDefinitionProvider.Value.InputSchema.GetRawText())!;
        var properties = input["properties"]!;
        properties["followCompatible"] = JsonSerializer.SerializeToNode(new { type = "boolean" });
        var request = properties["request"]!["properties"]!;
        request["pageSize"]!.AsObject().Remove("maximum");
        foreach (var name in new[] { "filters", "orderby" })
            request[name] = JsonSerializer.SerializeToNode(new { type = "array", items = new { type = "object" } });
        return new(Name, "Execute a governed Data Source Query",
            "Executes a published Query with its declared parameters. A direct Query reads the source at the start of pagination.",
            JsonSerializer.SerializeToElement(input), DataSourceQueryToolDefinitionProvider.Value.OutputSchema, ExposeThroughMcp: false);
    }
}

public sealed class GovernedDataSourceQueryMcpTool(DataSourceQueryMcpTool executor) : IInternalMcpToolHandler
{
    public InternalMcpToolDefinition Definition => GovernedDataSourceQueryToolDefinitionProvider.Value;
    public Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken ct) =>
        executor.ExecuteAsync(invocation, ct);
}

public sealed class DataSourceQueryMcpTool(DataSourceQueryService queries, ICurrentRequestContext current,
    Agentstration.Infrastructure.Runtime.ExecutionCausalEvidenceRecorder? usageEvidence = null) : IInternalMcpToolHandler
{
    public InternalMcpToolDefinition Definition => DataSourceQueryToolDefinitionProvider.Value;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal static JsonElement SerializeObserved(InternalMcpToolInvocation invocation, ICurrentRequestContext current,
        DataSourceQueryExecutionResult result)
    {
        var serialized = JsonSerializer.SerializeToElement(result, Json);
        var snapshot = result.Snapshot is not null;
        var evidence = snapshot ? result.Result.SnapshotPageEvidence
            : result.Result.DirectPageEvidence ?? result.Result.MaterializedPageEvidence ?? result.Result.StandalonePageEvidence;
        if (RuntimeDocumentReadCapture.IsActive && !invocation.Simulation)
        {
            RuntimeDocumentReadCapture.ObserveDirectQuery(serialized, new(
                invocation.TenantId, invocation.WorkspaceId.Value, invocation.PrincipalId,
                current.AccessMode switch
                {
                    ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
                    ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(invocation.TenantId),
                    _ => ResourceScopeRef.Workspace(invocation.WorkspaceId.Value)
                },
                JsonSerializer.Serialize(result.Query, Json), result.QueryVersionUid, result.DefinitionDigest,
                result.ContractDigest, result.Result.AcquisitionId, result.Result.AcquisitionUid,
                result.Result.PublicationId, evidence ?? string.Empty)
            {
                IsSnapshot = snapshot,
                IsMaterialized = result.Result.MaterializedPageEvidence is not null,
                IsStandalone = result.Result.StandalonePageEvidence is not null
            });
        }
        return serialized;
    }

    public async Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken ct)
    {
        if (current.AccessMode is not (ControlPlaneAccessMode.Workspace or ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.TenantAdministration)
            || current.Current.PrincipalId != invocation.PrincipalId || current.Current.TenantId != invocation.TenantId
            || current.Current.WorkspaceId != invocation.WorkspaceId.Value)
            throw new ToolDefinitionInvocationException("data_source_document_context_mismatch", "The query caller context does not match.");
        try
        {
            var input = invocation.Arguments;
            var query = input.GetProperty("query").Deserialize<DataSourceQueryReference>(Json) ?? throw new JsonException();
            var request = input.TryGetProperty("request", out var body) ? body.Deserialize<DataSourceQueryExecutionRequest>(Json) ?? throw new JsonException() : new();
            var acquisition = input.TryGetProperty("acquisition", out var fixedAcquisition) ? fixedAcquisition.Deserialize<DataSourceQueryAcquisitionPin>(Json) : null;
            var contract = input.TryGetProperty("contract", out var expected) ? expected.GetString() : null;
            var followCompatible = input.TryGetProperty("followCompatible", out var follow) && follow.GetBoolean();
            var observed = false;
            var result = await queries.ExecuteAsync(query, request, contract, acquisition, followCompatible,
                invocation.ContextPreparationId, ct, throughTool: true,
                observePreparation: usageEvidence is null ? null : ReportPreparationAsync);
            if (!observed && usageEvidence is not null && result.Result.AcquisitionUid != Guid.Empty)
                await usageEvidence.RecordPreparationAsync(invocation, ExecutionCausalEvidenceKind.ReusedPreparation, null, ct);
            return SerializeObserved(invocation, current, result);

            async Task ReportPreparationAsync(ExecutionCausalEvidenceKind kind, string runId, CancellationToken token)
            {
                await usageEvidence!.RecordPreparationAsync(invocation, kind, runId, token);
                observed = true;
            }
        }
        catch (DataSourceValidationException e) when (e.Code == "data_source_document_acquisition_unavailable")
        {
            throw new ToolDefinitionInvocationException(e.Code,
                "No retained acquisition is available for this Query. Verify that a successful Data Source acquisition is retained in the Query's scope.");
        }
        catch (DataSourceValidationException e) { throw new ToolDefinitionInvocationException(e.Code, "The published Data Source Query failed."); }
        catch (DataSourceAcquisitionException e) { throw new ToolDefinitionInvocationException(e.Code, "The acquisition is unavailable."); }
        catch (StorageException e) { throw new ToolDefinitionInvocationException(e.Code, "The Query storage operation failed."); }
        catch (AuthorizationDeniedException) { throw new ToolDefinitionInvocationException("data_source_query_access_denied", "The Query is not authorized."); }
        catch (ResourceScopeAccessDeniedException) { throw new ToolDefinitionInvocationException("data_source_query_access_denied", "The Query scope is not authorized."); }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        { throw new ToolDefinitionInvocationException("data_source_query_invalid", "The Query input is invalid."); }
    }
}
