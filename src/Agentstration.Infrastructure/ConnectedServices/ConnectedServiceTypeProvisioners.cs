using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.ConnectedServices;

public sealed partial class ConnectedServicePlatformResourceProvisioner(
    ConnectedServiceTypeManagementService types,
    ConnectedServiceOperationTypeManagementService operationTypes,
    FlowService flows,
    IResourceStore store,
    IResourceGovernanceContext governance)
{
    public const string HttpTypeName = "http-endpoint";
    public const string HttpTypeVersion = "1.0.0";
    private static readonly JsonElement HttpSchema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        additionalProperties = false
    });

    public async Task EnsureAsync(CancellationToken cancellationToken)
    {
        using var governanceScope = governance.Push(
            ResourceGovernance.Core("connected-services.http", HttpTypeVersion));
        var discoveryFlow = await EnsureHttpFlowAsync(true, cancellationToken);
        var acquisitionFlow = await EnsureHttpFlowAsync(false, cancellationToken);
        var existingOperation = await operationTypes.GetExactAsync(ResourceScopeRef.Instance,
            ResourceNamespace.Default, BuiltinHttpOperation.TypeName, cancellationToken);
        var existingService = await types.GetExactAsync(ResourceScopeRef.Instance,
            ResourceNamespace.Default, HttpTypeName, cancellationToken);
        var operationType = (await operationTypes.SynchronizeManagedAsync(new ConnectedServiceOperationTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceOperationType,
            Metadata = new() { Name = BuiltinHttpOperation.TypeName },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new()
            {
                DisplayName = "HTTP GET operation",
                PreferredVersion = BuiltinHttpOperation.Version,
                UsePolicy = existingOperation?.Value.Definition.UsePolicy ?? new(),
                Versions = [new(BuiltinHttpOperation.Version, AepSchemaDigest.Compute(BuiltinHttpOperation.DefinitionSchema),
                    BuiltinHttpOperation.DefinitionSchema, ConnectedServiceOperationInteraction.RequestResponse,
                    new(BuiltinHttpOperation.ProviderOperationId, "1.0")) { Acquisition = new(acquisitionFlow) }]
            }
        }, cancellationToken)).Value;
        var operationVersion = operationType.Definition.Versions.Single();
        var discovery = new ConnectedServiceOperationDiscoveryDescriptor
        {
            Flow = discoveryFlow,
            ProducedTypes = [new()
            {
                Type = new(operationType.Name, ResourceScopeRef.Instance, operationType.Namespace),
                TypeUid = operationType.Uid, Version = operationVersion.Version, SchemaDigest = operationVersion.SchemaDigest
            }]
        };
        var httpVersion = new ConnectedServiceTypeVersionDescriptor(
            HttpTypeVersion,
            AepSchemaDigest.Compute(HttpSchema),
            HttpSchema,
            [new("baseUrl", true, ConnectedServiceValueType.Text,
                ConnectedServiceValueProtection.Standard, "uri",
                "The absolute base URL of the remote HTTP system.")],
            [new("baseUrl", ConnectedServiceValueType.Text,
                ConnectedServiceValueProtection.Standard, "uri",
                "The absolute base URL of the remote HTTP system.", "baseUrl")])
        { OperationDiscovery = discovery };
        // Maintainer-approved correction of the unreleased 1.0.0 baseline only.
        // Keep identity, policies, references and other observed preview versions intact.
        if (existingService is not null && BuiltinHttpOperation.IsCore(existingService.Value, HttpTypeName)
            && existingService.Value.Definition.Versions.SingleOrDefault(item => item.Version == HttpTypeVersion) is { } previous
            && previous.OperationDiscovery is null
            && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(previous),
                JsonSerializer.SerializeToElement(httpVersion with { OperationDiscovery = null })))
        {
            existingService = await store.PutExactAsync(ResourceScopeRef.Instance, existingService.Value with
            {
                Generation = checked(existingService.Value.Generation + 1),
                Definition = existingService.Value.Definition with
                { Versions = existingService.Value.Definition.Versions.Select(item => item.Version == HttpTypeVersion ? httpVersion : item).ToArray() }
            }, existingService.ETag, false, cancellationToken);
        }
        _ = await types.SynchronizeManagedAsync(new ConnectedServiceTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceType,
            Metadata = new()
            {
                Name = HttpTypeName,
                Annotations = new Dictionary<string, string>
                {
                    [ResourceProvenanceAnnotations.BuiltIn] = "true"
                }
            },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new()
            {
                DisplayName = "HTTP endpoint",
                Description = "A remote HTTP system identified by an exact base URL.",
                PreferredVersion = HttpTypeVersion,
                UsePolicy = existingService?.Value.Definition.UsePolicy ?? new(),
                Versions = [httpVersion]
            }
        }, cancellationToken);
    }
}
