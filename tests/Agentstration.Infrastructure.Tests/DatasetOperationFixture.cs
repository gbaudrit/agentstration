using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Infrastructure.Tests;

internal sealed class DatasetOperationFixture
{
    private readonly ResourceScopeRef scope;

    public DatasetOperationFixture(MemoryResourceStore resources, CurrentRequestContext context, ResourceScopeRef scope,
        TimeProvider clock, ConnectedServiceDiscoveryFlowReference? acquisitionFlow = null)
    {
        this.scope = scope;
        var hierarchy = new DescendantResourceUseAuthorizer(null!);
        var serviceType = new ConnectedServiceTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceType,
            Metadata = new() { Name = "sample-service-type" },
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new() { DisplayName = "Sample service", PreferredVersion = "1.0.0", Versions = [new("1.0.0", "service-schema", Json("{}"), [], [])] }
        };
        var provider = new ConnectedServiceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedService,
            Metadata = new() { Name = "sample-service" },
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Sample service",
                Options = Json("{}"),
                Type = new() { Type = new(serviceType.Name, scope, serviceType.Namespace), TypeUid = serviceType.Uid, Version = "1.0.0", SchemaDigest = "service-schema" }
            },
            ObservedState = new() { Availability = ConnectedServiceAvailability.Ready, ObservedAt = clock.GetUtcNow() }
        };
        OperationType = new ConnectedServiceOperationTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceOperationType,
            Metadata = new() { Name = "sample-operation-type" },
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Sample read-only operation",
                PreferredVersion = "1.0.0",
                Versions = [new("1.0.0", "operation-schema", Json("{}"), ConnectedServiceOperationInteraction.RequestResponse, new("read", "1"))
                {
                    Acquisition = new(acquisitionFlow ?? new() { Flow = new("sample-acquisition", scope), FlowUid = Guid.NewGuid(), Version = "1.0.0",
                        DefinitionHash = "acquisition-definition", Contract = DataSourceDatasetCompositionService.FlowContract })
                }]
            }
        };
        var operation = new ConnectedServiceOperationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceOperation,
            Metadata = new() { Name = "read-dataset" },
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Enabled = true,
            ObservedState = new() { Availability = ConnectedServiceOperationAvailability.Available, ObservedAt = clock.GetUtcNow() },
            Definition = new()
            {
                DisplayName = "Read dataset",
                ExternalId = "read",
                DefinitionDigest = "read-definition",
                Service = new() { Service = new(provider.Address, scope), ServiceUid = provider.Uid, Generation = provider.Generation },
                Type = new() { Type = new(OperationType.Name, scope, OperationType.Namespace), TypeUid = OperationType.Uid, Version = "1.0.0", SchemaDigest = "operation-schema" },
                Definition = Json("""
                    {
                      "readOnly": true,
                      "inputSchema": { "type": "object" },
                      "outputSchema": {
                        "type": "object",
                        "properties": { "dataset": { "type": "string" } },
                        "required": ["dataset"]
                      }
                    }
                    """),
                Provenance = new()
                {
                    Discovery = new(scope, ResourceNamespace.Default, ConnectedServiceResourceKinds.ConnectedServiceOperationDiscovery,
                    "sample-discovery"),
                    DiscoveryUid = Guid.NewGuid(),
                    ManifestDigest = "sample-manifest",
                    DiscoveredAt = clock.GetUtcNow()
                }
            }
        };
        foreach (var resource in new Resource[] { serviceType, provider, OperationType, operation })
        {
            resources.Add(resource);
            GrantUse(resource);
        }
        Acquisition = new(new(new(scope, operation.Namespace, operation.Kind, operation.Name), operation.Uid, operation.Generation,
            operation.Definition.DefinitionDigest), Json("{}"));

        var connections = new ConnectedServiceManagementService(resources, null!, hierarchy, [], null!, null!, Access.Object, clock, context);
        var operationTypes = new ConnectedServiceOperationTypeManagementService(resources, null!, hierarchy, null!);
        Operations = new(resources, null!, Access.Object, hierarchy, connections, operationTypes, context);
    }

    public Mock<IResourceAccessPolicyService> Access { get; } = new(MockBehavior.Loose);
    public ConnectedServiceOperationService Operations { get; }
    public ConnectedServiceOperationTypeResource OperationType { get; }
    public DataSourceOperationAcquisitionBinding Acquisition { get; }

    public void GrantUse(Resource resource) =>
        Access.Setup(port => port.EvaluateAsync(new(resource.Uid, scope, resource.Namespace, resource.Kind, resource.Generation),
            scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
