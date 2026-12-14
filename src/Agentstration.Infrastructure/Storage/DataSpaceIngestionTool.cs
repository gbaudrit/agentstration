using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Notifications;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Tools;
using Microsoft.AspNetCore.DataProtection;

namespace Agentstration.Infrastructure.Storage;

/// <summary>Native target for a published relay that pins a structured ingestion design.</summary>
internal sealed class DataSpaceIngestionTool(IStructuredIngestion ingestion, ICurrentRequestContext current, TimeProvider clock,
    IDataProtectionProvider protection)
    : IInternalMcpToolHandler
{
    internal const string ToolName = "dataspace.publications.ingest";
    internal static InternalMcpToolDefinition NativeDefinition { get; } = new(ToolName, "Ingest a DataSpace publication",
        "Publish bounded structured records through the DataSpace and mapping fixed by a governed Tool relay. Use the same idempotency key for retries.",
        JsonSerializer.Deserialize<JsonElement>("""
            {
              "type":"object","additionalProperties":false,
              "properties":{
                "exposure":{"type":"string","maxLength":65536},
                "data":{},
                "idempotencyKey":{"type":"string","minLength":1,"maxLength":128}
              },
              "required":["exposure","data","idempotencyKey"]
            }
            """),
        JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","additionalProperties":false,"required":["dataSpaceUid","modelRevisionUid","entitySetUid","producer","receipt"],
             "properties":{"dataSpaceUid":{"type":"string"},"modelRevisionUid":{"type":"string"},"entitySetUid":{"type":"string"},
               "producer":{"type":"object"},"receipt":{"type":"object"}}}
            """), ExposeThroughMcp: false);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public InternalMcpToolDefinition Definition => NativeDefinition;

    public async Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken ct)
    {
        if (invocation.Simulation)
            throw Invalid("data_space_tool_simulation_read_only");
        if (invocation.CallerKind is not (ToolDefinitionCallerKind.Agent or ToolDefinitionCallerKind.Flow)
            || current.AccessMode != ControlPlaneAccessMode.Workspace || current.Current.PrincipalId != invocation.PrincipalId
            || current.Current.TenantId != invocation.TenantId || current.Current.WorkspaceId != invocation.WorkspaceId.Value
            || string.IsNullOrEmpty(invocation.CallerId) || string.IsNullOrEmpty(invocation.RunId))
            throw Invalid("data_space_tool_context_mismatch");
        try
        {
            ToolInputSchemaValidator.Validate(Definition.InputSchema, invocation.Arguments);
            var encoded = invocation.Arguments.GetProperty("exposure").GetString()!;
            var exposure = JsonSerializer.Deserialize<DataSpaceIngestionExposure>(
                protection.CreateProtector(DataSpaceIngestionExposure.Purpose).Unprotect(encoded), Json) ?? throw new JsonException();
            if (exposure.Producer.ScopeRef != ResourceScopeRef.Workspace(invocation.WorkspaceId.Value))
                throw Invalid("data_space_tool_context_mismatch");
            var plan = await ingestion.AdmitAsync(exposure.Design, exposure.Producer, ct);
            if (exposure.PlanDigest != DataSpaceIngestionExposure.Digest(plan))
                throw Invalid("data_space_tool_binding_changed");
            var data = invocation.Arguments.GetProperty("data");
            DataContracts.Validate(DataContracts.Declared(plan.LogicalSource.Content, "dataspace-tool-input"), data, "dataspace-tool-input");
            var origin = new
            {
                invocation.TenantId,
                WorkspaceId = invocation.WorkspaceId.Value,
                invocation.PrincipalId,
                invocation.CallerKind,
                invocation.CallerId,
                invocation.RunId,
                invocation.FlowStepId
            };
            var identity = AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new
            {
                Origin = origin,
                plan.Destination.Uid,
                plan.Destination.ModelRevisionUid,
                plan.EntitySetUid,
                Key = invocation.Arguments.GetProperty("idempotencyKey").GetString()
            }, Json));
            using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(data), writable: false);
            var receipt = await ingestion.PrepareAsync(plan, "tool-" + identity, "application/json", stream,
                clock.GetUtcNow().AddMinutes(2), ct);
            await ingestion.SealAsync(plan, receipt, ct);
            return JsonSerializer.SerializeToElement(new
            {
                dataSpaceUid = plan.Destination.Uid,
                modelRevisionUid = plan.Destination.ModelRevisionUid,
                plan.EntitySetUid,
                producer = origin,
                receipt
            }, Json);
        }
        catch (DataSpaceException exception) { throw Invalid(exception.Code); }
        catch (AuthorizationDeniedException) { throw Invalid("data_space_tool_access_denied"); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or FormatException
            or ToolInputValidationException or DataContractException or CryptographicException)
        {
            throw Invalid("data_space_tool_input_invalid");
        }
    }

    private static ToolDefinitionInvocationException Invalid(string code) =>
        new(code, "The governed DataSpace Tool could not publish this input.");
}

internal sealed class DataSpaceIngestionToolDefinition : IInternalMcpToolDefinitionProvider
{
    public InternalMcpToolDefinition Definition => DataSpaceIngestionTool.NativeDefinition;
}

internal sealed record DataSpaceIngestionExposure(
    StructuredIngestionDesign Design, ScopedResourceAddress Producer, string PlanDigest)
{
    internal const string Purpose = "Agentstration.DataSpace.IngestionTool.Exposure.v1";

    internal static string Digest(AcceptedStructuredIngestion plan) =>
        AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(plan, JsonSerializerOptions.Web));
}

internal sealed class DataSpaceIngestionToolPublisher(
    StructuredContentIngestion ingestion, ICurrentRequestContext current, IScopedAuthorizationService authorization,
    IResourceStore resources, InternalMcpToolProjectionService projection, ToolDefinitionService definitions,
    IDataProtectionProvider protection) : IDataSpaceIngestionToolPublisher
{
    public async Task<ResourceReference> PublishAsync(DataSpaceReference destination, PublishDataSpaceIngestionToolRequest request,
        CancellationToken ct)
    {
        if (current.AccessMode != ControlPlaneAccessMode.Workspace || destination is null || request.Design is null
            || request.Design.Destination != destination || request.Design.TechnicalAdaptation is not null
            || request.Name is not { Length: > 0 and <= 100 } || request.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            || string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 200)
            throw new DataSpaceException("data_space_tool_definition_invalid", "Choose a bounded Tool name, an exact DataSpace and a logical input mapping.");
        var caller = current.Current;
        var scope = ResourceScopeRef.Workspace(caller.WorkspaceId);
        await authorization.EnsureAsync(DataSpacePermissions.PublishIngestionTool, scope, ct);
        var ns = destination.Address.Namespace;
        var producer = new ScopedResourceAddress(scope, ns, ToolResourceKinds.ToolDefinition, request.Name);
        var plan = await ingestion.ResolveDesignAsync(request.Design, producer, ct);
        var exposure = new DataSpaceIngestionExposure(request.Design, producer, DataSpaceIngestionExposure.Digest(plan));
        var encoded = protection.CreateProtector(DataSpaceIngestionExposure.Purpose)
            .Protect(JsonSerializer.Serialize(exposure, JsonSerializerOptions.Web));
        if (encoded.Length > 65536)
            throw new DataSpaceException("data_space_tool_definition_limit", "Use a published source Schema and a smaller structural mapping.");
        await projection.EnsureAsync(scope, ResourceNamespace.Default, ct);
        var nativeName = AgentstrationToolProvider.ToolResourceName(DataSpaceIngestionTool.ToolName);
        var nativeTool = (await resources.GetExactAsync<ToolResource>(
            new(scope, ResourceNamespace.Default, ToolResourceKinds.Tool, nativeName), ct))?.Value
            ?? throw new DataSpaceException("data_space_tool_unavailable", "The governed ingestion Tool is unavailable.", 503);
        await definitions.PutAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            ScopeRef = scope,
            Metadata = new() { Name = request.Name, Namespace = ns },
            Definition = new RelayToolDefinitionProperties
            {
                DisplayName = request.DisplayName,
                Publish = true,
                Version = request.Version,
                RequiresApproval = request.RequiresApproval,
                Target = new()
                {
                    Name = nativeName,
                    ScopeRef = scope,
                    Namespace = ResourceNamespace.Default,
                    Uid = nativeTool.Uid,
                    Generation = nativeTool.Generation
                },
                Bindings = [new LiteralToolArgumentBinding { Path = "/exposure", Value = JsonSerializer.SerializeToElement(encoded) }]
            }
        }, null, true, ct, DataSpacePermissions.PublishIngestionTool);
        return new(AgentstrationToolProvider.ToolResourceName(ToolDefinitionService.VersionName(request.Name, request.Version)), scope, ns);
    }
}
