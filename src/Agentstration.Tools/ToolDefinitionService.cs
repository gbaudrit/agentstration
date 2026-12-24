using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Secrets.Abstractions;

namespace Agentstration.Tools;

public sealed class ToolDefinitionValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed partial class ToolDefinitionService(
    IResourceStore store,
    IToolDefinitionFlowResolver flows,
    TimeProvider timeProvider,
    IEnumerable<IInternalMcpToolDefinitionProvider>? internalTools = null,
    ISchemaBindingResolver? schemaBindingResolver = null,
    IResourceReferenceResolver? references = null,
    IToolDefinitionUsageReader? usages = null,
    IParameterResolver? parameters = null,
    ISecretAccessAuthorizer? secretAccess = null,
    IResourceScopeOperations? scopeOperations = null,
    ToolAccessService? toolAccess = null, IToolRelayContract? relayContract = null)
{
    private const string JsonSchemaFormat = "json-schema";

    public Task<IReadOnlyList<StoredResource<ToolDefinitionResource>>> ListAsync(CancellationToken cancellationToken) =>
        store.ListAllAsync<ToolDefinitionResource>(ToolResourceKinds.ToolDefinition, cancellationToken);

    public Task<StoredResource<ToolDefinitionResource>?> GetAsync(
        string name,
        ResourceNamespace @namespace,
        CancellationToken cancellationToken) =>
        store.GetAsync<ToolDefinitionResource>(new ResourceKey(ToolResourceKinds.ToolDefinition, name, @namespace), cancellationToken);

    public Task<StoredResource<ToolDefinitionResource>?> GetExactAsync(
        string name, ResourceNamespace @namespace, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        store.GetExactAsync<ToolDefinitionResource>(
            ScopedResourceAddress.Create(scopeRef, @namespace, ToolResourceKinds.ToolDefinition, name), cancellationToken);

    private async Task<(JsonElement Input, JsonElement? Output)> RelayContractAsync(
        RelayToolDefinitionProperties relay, ToolRelaySource source, CancellationToken ct)
    {
        var input = ToolRelayArguments.PublicSchema(source.Tool.Definition.Schema!.Input, relay.Bindings, relay.InputEnvelope);
        var output = source.Tool.Definition.Schema.Output?.Clone();
        return relayContract is null ? (input, output) : await relayContract.ResolveAsync(relay, input, output, ct);
    }

    public Task<bool> IsPublishedRelayAvailableAsync(ToolDefinitionProperties definition, CancellationToken ct) =>
        definition is RelayToolDefinitionProperties relay && relayContract is not null
            ? relayContract.IsAvailableAsync(relay, ct) : Task.FromResult(true);

    public Task<StoredResource<ToolDefinitionResource>> PutAsync(
        ToolDefinitionResource resource,
        string? ifMatch,
        bool ifNoneMatch,
        CancellationToken cancellationToken) =>
        WriteAsync(resource, ifMatch, ifNoneMatch, fromAcquisition: false, cancellationToken);

    public Task<StoredResource<ToolDefinitionResource>> CreateFromAcquisitionAsync(
        ToolDefinitionResource resource,
        CancellationToken cancellationToken) =>
        WriteAsync(resource, null, true, fromAcquisition: true, cancellationToken);

    private Task<StoredResource<ToolDefinitionResource>> WriteAsync(ToolDefinitionResource resource,
        string? ifMatch, bool ifNoneMatch, bool fromAcquisition, CancellationToken cancellationToken) =>
        scopeOperations is null || resource.ScopeRef is not { } scope
            ? PutCoreAsync(resource, ifMatch, ifNoneMatch, fromAcquisition, cancellationToken)
            : scopeOperations.WriteAsync(resource, scope, AuthorizationPermissions.ResourcesWrite,
                token => PutCoreAsync(resource, ifMatch, ifNoneMatch, fromAcquisition, token), cancellationToken);

    private async Task<StoredResource<ToolDefinitionResource>> PutCoreAsync(
        ToolDefinitionResource resource,
        string? ifMatch,
        bool ifNoneMatch,
        bool fromAcquisition,
        CancellationToken cancellationToken)
    {
        ValidateForWrite(resource);
        var scopeRef = resource.ScopeRef!.Value;
        if (resource.Definition is RelayToolDefinitionProperties relay)
        {
            var source = await ResolveRelaySourceAsync(relay.Target, scopeRef, cancellationToken);
            var (input, output) = await RelayContractAsync(relay, source, cancellationToken);
            resource = resource with
            {
                Definition = relay with
                {
                    InputSchema = input,
                    OutputSchema = output,
                    RequiresApproval = relay.RequiresApproval || source.Tool.Definition.RequiresApproval
                }
            };
        }
        var contracts = await ResolveContractsAsync(resource.Definition, scopeRef, resource.Namespace, cancellationToken);
        var existing = await GetExactAsync(resource.Name, resource.Namespace, scopeRef, cancellationToken);
        if (fromAcquisition && existing is not null)
            throw new ResourceConcurrencyException("If-None-Match prevented replacement of an existing resource.");
        if (!fromAcquisition && resource.Definition is AcquisitionToolDefinitionProperties acquisition
            && (existing?.Value.Definition is not AcquisitionToolDefinitionProperties previousAcquisition
                || acquisition.Acquisition != previousAcquisition.Acquisition))
            throw new ToolDefinitionValidationException("tool_definition_acquisition_binding_fixed",
                "The acquisition binding of a ToolDefinition can only be set during creation from an acquisition.");
        if (resource.Definition is FlowToolDefinitionProperties flowDefinition)
        {
            var resolved = await flows.ResolveAsync(scopeRef, resource.Namespace, flowDefinition.Flow, cancellationToken);
            ValidateContract(contracts.Definition, resolved);
            var normalized = (FlowToolDefinitionProperties)contracts.Definition;
            contracts = (normalized with { Flow = normalized.Flow with { ScopeRef = resolved.ScopeRef ?? normalized.Flow.ScopeRef ?? scopeRef } }, contracts.Snapshots);
        }
        var value = resource with
        {
            Definition = contracts.Definition,
            SchemaBindings = contracts.Snapshots,
            Uid = existing?.Value.Uid ?? Guid.Empty,
            Generation = existing is null ? 1 : checked(existing.Value.Generation + 1),
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded }
        };

        await EnsureProviderAsync(scopeRef, resource.Namespace, cancellationToken);
        var stored = await store.PutAsync(value, ifMatch ?? existing?.ETag,
            ifNoneMatch || (existing is null && ifMatch is null), cancellationToken);
        if (stored.Value.Definition.Publish)
            _ = await PublishAsync(scopeRef, stored.Value.Name, stored.Value.Namespace, stored.Value.Definition.Version, cancellationToken, stored.ETag);
        return stored;
    }

    public async Task<StoredResource<ToolDefinitionResource>> SetEnabledAsync(
        string name,
        ResourceNamespace @namespace,
        bool enabled,
        string? ifMatch,
        CancellationToken cancellationToken)
    {
        var current = await GetAsync(name, @namespace, cancellationToken)
            ?? throw new ResourceNotFoundException(new(ToolResourceKinds.ToolDefinition, name, @namespace));
        return await store.PutAsync(
            current.Value with
            {
                Generation = checked(current.Value.Generation + 1),
                Definition = current.Value.Definition with { Enabled = enabled, Publish = false }
            },
            ifMatch ?? current.ETag,
            false,
            cancellationToken);
    }

    public async Task DeleteAsync(string name, ResourceNamespace @namespace, string? ifMatch, CancellationToken cancellationToken)
    {
        var current = await GetAsync(name, @namespace, cancellationToken)
            ?? throw new ResourceNotFoundException(new(ToolResourceKinds.ToolDefinition, name, @namespace));
        await store.DeleteAsync(new ResourceKey(ToolResourceKinds.ToolDefinition, name, @namespace), ifMatch ?? current.ETag, cancellationToken);
    }

    public async Task<StoredResource<ToolDefinitionResource>> SetEnabledAsync(ResourceScopeRef ownerScope, string name,
        ResourceNamespace @namespace, bool enabled, string? ifMatch, CancellationToken cancellationToken)
    {
        var current = await GetExactAsync(name, @namespace, ownerScope, cancellationToken)
            ?? throw new ResourceNotFoundException(new(ToolResourceKinds.ToolDefinition, name, @namespace));
        return await store.PutAsync(current.Value with
        {
            Generation = checked(current.Value.Generation + 1),
            Definition = current.Value.Definition with { Enabled = enabled, Publish = false }
        }, ifMatch ?? current.ETag, false, cancellationToken);
    }

    public async Task DeleteAsync(ResourceScopeRef ownerScope, string name, ResourceNamespace @namespace,
        string? ifMatch, CancellationToken cancellationToken)
    {
        var current = await GetExactAsync(name, @namespace, ownerScope, cancellationToken)
            ?? throw new ResourceNotFoundException(new(ToolResourceKinds.ToolDefinition, name, @namespace));
        await store.DeleteExactAsync(ScopedResourceAddress.Create(ownerScope, @namespace, ToolResourceKinds.ToolDefinition, name),
            ifMatch ?? current.ETag, cancellationToken);
    }

    public static void ValidateContract(ToolDefinitionProperties definition, ResolvedToolDefinitionFlowContract flow)
    {
        if (definition.Bindings.Count > 0)
            throw new ToolDefinitionValidationException("tool_definition_binding_invalid", "Typed argument bindings apply to relay definitions. Flow definitions use their explicit fixed arguments.");
        if (definition.FixedArguments is null && !SameSchema(definition.InputSchema, flow.InputSchema))
            throw new ToolDefinitionValidationException("tool_definition_input_schema_incompatible", "The Tool input schema must match the published Flow input schema.");
        if (definition.FixedArguments is not null && !CompatibleWithFixedArguments(definition, flow.InputSchema))
            throw new ToolDefinitionValidationException("tool_definition_input_schema_incompatible", "The Tool input schema and fixed arguments must together match the published Flow input schema.");
        if (!SameSchema(definition.OutputSchema, flow.OutputSchema))
            throw new ToolDefinitionValidationException("tool_definition_output_schema_incompatible", "The Tool output schema must match the published Flow output schema.");
    }

    private static bool CompatibleWithFixedArguments(ToolDefinitionProperties definition, JsonElement? flowSchema)
    {
        if (definition.FixedArguments is not { ValueKind: JsonValueKind.Object } fixedArguments
            || flowSchema is not { ValueKind: JsonValueKind.Object } full
            || !definition.InputSchema.TryGetProperty("properties", out var publicProperties)
            || publicProperties.ValueKind != JsonValueKind.Object
            || !full.TryGetProperty("properties", out var flowProperties)
            || flowProperties.ValueKind != JsonValueKind.Object)
            return false;
        var publicNames = publicProperties.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        var fixedNames = fixedArguments.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        if (publicNames.Overlaps(fixedNames)) return false;
        var flowByName = flowProperties.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        if (publicNames.Concat(fixedNames).Any(name => !flowByName.ContainsKey(name))) return false;
        if (flowByName.Keys.Any(name => !publicNames.Contains(name) && !fixedNames.Contains(name))) return false;
        if (publicProperties.EnumerateObject().Any(property => !CompatiblePublicPropertySchema(property.Value, flowByName[property.Name]))) return false;
        if (fixedArguments.EnumerateObject().Any(property => !MatchesType(property.Value, flowByName[property.Name]))) return false;
        if (full.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
            && required.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).Any(name => !publicNames.Contains(name) && !fixedNames.Contains(name))) return false;
        return true;
    }

    private static bool CompatiblePublicPropertySchema(JsonElement publicSchema, JsonElement flowSchema)
    {
        if (SameSchema(publicSchema, flowSchema)) return true;
        // A type-only Flow property deliberately leaves its public shape open. A Tool may narrow
        // that shape, but it may not change the accepted JSON type or override any Flow constraint.
        if (publicSchema.ValueKind != JsonValueKind.Object
            || flowSchema.ValueKind != JsonValueKind.Object
            || flowSchema.EnumerateObject().Count() != 1
            || !flowSchema.TryGetProperty("type", out var flowType)
            || flowType.ValueKind != JsonValueKind.String
            || !publicSchema.TryGetProperty("type", out var publicType)
            || publicType.ValueKind != JsonValueKind.String)
            return false;
        return string.Equals(publicType.GetString(), flowType.GetString(), StringComparison.Ordinal);
    }

    private static bool MatchesType(JsonElement value, JsonElement schema)
    {
        if (!schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return true;
        return type.GetString() switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true
        };
    }

    public static bool SameSchema(JsonElement? left, JsonElement? right)
    {
        if (left is null || left.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return right is null || right.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
        if (right is null || right.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return false;
        return JsonNode.DeepEquals(JsonNode.Parse(left.Value.GetRawText()), JsonNode.Parse(right.Value.GetRawText()));
    }

    private void ValidateForWrite(ToolDefinitionResource resource)
    {
        Validate(resource);
        if ((internalTools ?? []).Any(value => string.Equals(value.Definition.Name, resource.Name, StringComparison.Ordinal)))
            throw new ToolDefinitionValidationException("tool_definition_name_reserved", $"ToolDefinition name '{resource.Name}' is reserved by an internal Agentstration MCP Tool.");
    }

    private static void Validate(ToolDefinitionResource resource)
    {
        if (resource.Definition is null)
            throw new ToolDefinitionValidationException("tool_definition_invalid", "A ToolDefinition requires a typed definition.");
        if (resource.Definition.Bindings is null || resource.Definition is RelayToolDefinitionProperties { Target: null })
            throw new ToolDefinitionValidationException("tool_definition_binding_invalid", "A relay requires its target and binding collection.");
        if (resource.Definition.Metadata is null || resource.Definition.Metadata.Count > 32
            || resource.Definition.Metadata.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 128
                || pair.Key.StartsWith("agentstration.toolDefinition", StringComparison.Ordinal)
                || pair.Key is "agentstration.toolPublicationUid" or "agentstration.relayDepth"
                || pair.Value.ValueKind == JsonValueKind.Undefined)
            || JsonSerializer.SerializeToUtf8Bytes(resource.Definition.Metadata).Length > 16 * 1024)
            throw new ToolDefinitionValidationException("tool_definition_metadata_invalid", "Tool declaration metadata must be bounded and cannot override platform identity.");
        if (resource.Kind != ToolResourceKinds.ToolDefinition || resource.ApiVersion != ResourceApiVersions.CoreV1)
            throw new ToolDefinitionValidationException("tool_definition_identity_invalid", "ToolDefinition kind and apiVersion are required.");
        if (resource.ScopeRef is null)
            throw new ToolDefinitionValidationException("tool_definition_scope_invalid", "A ToolDefinition requires an exact owner scope.");
        ResourceScopePolicy.EnsureAllowed(resource, resource.ScopeRef.Value);
        if (string.IsNullOrWhiteSpace(resource.Name) || resource.Name.Length > 128
            || resource.Name.Any(character => !char.IsLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
            throw new ToolDefinitionValidationException("tool_definition_name_invalid", "ToolDefinition names must contain only letters, digits, '.', '-' or '_'.");
        if (string.IsNullOrWhiteSpace(resource.Definition.DisplayName))
            throw new ToolDefinitionValidationException("tool_definition_display_name_required", "ToolDefinition displayName is required.");
        if (resource.Definition is FlowToolDefinitionProperties flow && string.IsNullOrWhiteSpace(flow.Flow.Name))
            throw new ToolDefinitionValidationException("tool_definition_flow_required", "A ToolDefinition requires a Flow implementation.");
        if (resource.Definition is FlowToolDefinitionProperties flowReference
            && ((flowReference.Flow.UseActiveVersion && !string.IsNullOrWhiteSpace(flowReference.Flow.Version))
            || (!flowReference.Flow.UseActiveVersion && string.IsNullOrWhiteSpace(flowReference.Flow.Version))))
            throw new ToolDefinitionValidationException("tool_definition_flow_reference_invalid", "Select either the active Flow version or one exact version.");
        if (resource.Definition.InputSchemaBinding is null
            && resource.Definition is not RelayToolDefinitionProperties
            && resource.Definition.InputSchema.ValueKind != JsonValueKind.Object)
            throw new ToolDefinitionValidationException("tool_definition_input_schema_invalid", "The Tool input schema must be a JSON object.");
        ValidateBinding(resource.Definition.InputSchemaBinding, "input");
        if (resource.Definition.OutputSchema is { ValueKind: not JsonValueKind.Object })
            throw new ToolDefinitionValidationException("tool_definition_output_schema_invalid", "The Tool output schema must be a JSON object.");
        ValidateBinding(resource.Definition.OutputSchemaBinding, "output");
        if (resource.Definition.FixedArguments is { ValueKind: not JsonValueKind.Object })
            throw new ToolDefinitionValidationException("tool_definition_fixed_arguments_invalid", "ToolDefinition fixed arguments must be a JSON object.");
        ToolExecutionPolicy.Validate(resource.Definition.Execution);
        ValidateVersion(resource.Definition.Version);
        if (resource.Definition is RelayToolDefinitionProperties && (resource.Definition.FixedArguments is not null
            || resource.Definition.InputSchemaBinding is not null || resource.Definition.OutputSchemaBinding is not null))
            throw new ToolDefinitionValidationException("tool_definition_binding_invalid", "Relay inputs use typed bindings and contracts derived from the pinned source.");
        if (resource.Definition is AcquisitionToolDefinitionProperties { Acquisition: var acquisition }
            && (string.IsNullOrWhiteSpace(acquisition.TemplateId)
                || acquisition.ArtifactKind is not ("staged" or "durable")
                || resource.Definition.Bindings.Count != 0
                || resource.Definition.FixedArguments is not null
                || resource.Definition.InputSchemaBinding is not null
                || resource.Definition.OutputSchemaBinding is not null
                || !SameSchema(resource.Definition.InputSchema, ToolDefinitionAcquisitionTarget.InputSchema)
                || !SameSchema(resource.Definition.OutputSchema, ToolDefinitionAcquisitionTarget.OutputSchema)))
            throw new ToolDefinitionValidationException("tool_definition_acquisition_contract_invalid",
                "An acquisition ToolDefinition requires a fixed acquisition binding and the artifact output contract.");
    }

    private static void ValidateBinding(SchemaBinding? binding, string direction)
    {
        if (binding is { Inline: null, Reference: null } or { Inline: not null, Reference: not null })
            throw new ToolDefinitionValidationException("schema_binding_invalid", $"The Tool {direction} contract must select exactly one Schema binding form.");
    }

    private async ValueTask<(ToolDefinitionProperties Definition, IReadOnlyDictionary<string, SchemaBindingSnapshot> Snapshots)> ResolveContractsAsync(
        ToolDefinitionProperties definition,
        ResourceScopeRef scopeRef,
        ResourceNamespace ownerNamespace,
        CancellationToken cancellationToken)
    {
        var snapshots = new Dictionary<string, SchemaBindingSnapshot>(StringComparer.Ordinal);
        var input = await ResolveContractAsync("$.inputSchema", definition.InputSchema, definition.InputSchemaBinding,
            scopeRef, ownerNamespace, snapshots, cancellationToken);
        var output = await ResolveContractAsync("$.outputSchema", definition.OutputSchema, definition.OutputSchemaBinding,
            scopeRef, ownerNamespace, snapshots, cancellationToken);
        if (input is null)
            throw new ToolDefinitionValidationException("tool_definition_input_schema_invalid", "The Tool input schema is required.");
        return (definition with { InputSchema = input.Value, OutputSchema = output }, snapshots);
    }

    private async ValueTask<JsonElement?> ResolveContractAsync(
        string path,
        JsonElement? legacy,
        SchemaBinding? binding,
        ResourceScopeRef scopeRef,
        ResourceNamespace ownerNamespace,
        Dictionary<string, SchemaBindingSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        if (binding is null)
            return legacy is null || legacy.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? null
                : legacy.Value.Clone();
        if (schemaBindingResolver is null)
            throw new ToolDefinitionValidationException("schema_binding_resolver_unavailable", "Schema bindings are not available in this composition.");
        try
        {
            var snapshot = await schemaBindingResolver.ResolveAsync(path, binding,
                new SchemaBindingResolutionContext(scopeRef, ownerNamespace, JsonSchemaFormat), cancellationToken);
            snapshots[path] = snapshot;
            return snapshot.Content.Clone();
        }
        catch (SchemaBindingResolutionException exception)
        {
            throw new ToolDefinitionValidationException(exception.Code, exception.Message);
        }
    }

    private async Task EnsureProviderAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, CancellationToken cancellationToken)
    {
        var key = new ResourceKey(ToolResourceKinds.ToolProvider, AgentstrationToolProvider.Name, @namespace);
        if (await store.GetExactAsync<ToolProviderResource>(key.AtScope(scopeRef), cancellationToken) is { } existing)
        {
            if (existing.Value.Definition.Mcp?.Internal != true || existing.Value.ScopeRef != scopeRef)
                throw new ToolDefinitionValidationException("tool_definition_provider_conflict", "The reserved Agentstration ToolProvider identity is already in use.");
            return;
        }
        await store.PutExactAsync(scopeRef, new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolProvider,
            Metadata = new ResourceMetadata { Name = AgentstrationToolProvider.Name, Namespace = @namespace },
            ScopeRef = scopeRef,
            Generation = 1,
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
            Definition = new ToolProviderProperties
            {
                DisplayName = "Agentstration",
                ProviderType = ToolProviderType.Mcp,
                Mcp = new McpToolProviderConfiguration { Internal = true },
                Discovery = new ToolProviderDiscoveryState { Status = "connected", Capabilities = new Dictionary<string, bool> { ["tools"] = true } }
            }
        }, null, true, cancellationToken);
    }

    private async Task MaterializeAsync(ToolDefinitionResource definition, CancellationToken cancellationToken, Guid? definitionUid = null, int relayDepth = 0)
    {
        var now = timeProvider.GetUtcNow();
        var name = AgentstrationToolProvider.ToolResourceName(definition.Name);
        var key = new ResourceKey(ToolResourceKinds.Tool, name, definition.Namespace);
        var scopeRef = definition.ScopeRef!.Value;
        var existing = await store.GetExactAsync<ToolResource>(key.AtScope(scopeRef), cancellationToken);
        var firstSeen = existing?.Value.Definition.Discovery?.FirstSeenAt ?? now;
        var resource = new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            Metadata = new ResourceMetadata
            {
                Name = name,
                Namespace = definition.Namespace,
                Annotations = definition.Metadata.Annotations.Where(pair => pair.Key is ResourceAccessPolicyLink.SourceUid
                    or ResourceAccessPolicyLink.SourceKind).ToDictionary(StringComparer.Ordinal)
            },
            ScopeRef = definition.ScopeRef,
            Uid = existing?.Value.Uid ?? Guid.Empty,
            Generation = existing is null ? 1 : checked(existing.Value.Generation + 1),
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
            Definition = new ToolResourceProperties
            {
                Version = definition.Definition.Version,
                DisplayName = definition.Definition.DisplayName,
                Description = definition.Definition.Description,
                Enabled = definition.Definition.Enabled,
                RequiresApproval = definition.Definition.RequiresApproval,
                Execution = definition.Definition.Execution,
                Provider = new ResourceReference(AgentstrationToolProvider.Name, definition.ScopeRef, definition.Namespace),
                ExternalId = definition.Name,
                Discovery = new ToolDiscoveryState { Available = true, FirstSeenAt = firstSeen, LastSeenAt = now },
                Schema = new ToolSchema { Input = definition.Definition.InputSchema.Clone(), Output = definition.Definition.OutputSchema?.Clone() },
                Metadata = new Dictionary<string, JsonElement>(definition.Definition.Metadata, StringComparer.Ordinal)
                {
                    ["agentstration.toolDefinitionUid"] = JsonSerializer.SerializeToElement(definitionUid ?? definition.Uid),
                    ["agentstration.toolPublicationUid"] = JsonSerializer.SerializeToElement(definition.Uid),
                    ["agentstration.relayDepth"] = JsonSerializer.SerializeToElement(relayDepth),
                    ["agentstration.toolDefinitionGeneration"] = JsonSerializer.SerializeToElement(definition.Generation)
                }
            }
        };
        await store.PutExactAsync(scopeRef, resource, existing?.ETag, existing is null, cancellationToken);
    }
}
