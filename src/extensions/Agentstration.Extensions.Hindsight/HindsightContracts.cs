using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;

namespace Agentstration.Extensions.Hindsight;

public static class HindsightContracts
{
    public const string Id = "agentstration.extensions.hindsight";
    public const string Server = "memory";
    public const string ServerPath = "/mcp";
    public const string Recall = "recall";
    public const string Reflect = "reflect";
    public const string StoreTypeId = "hindsight-bank";
    public const string StorageTypeId = "hindsight";
    public const string ContributionVersion = "1.0.0";
    public const string SupportedApiVersion = "1.3.2";

    private static readonly JsonElement EmptyOptions = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
    private static readonly JsonElement BankOptions = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        additionalProperties = false,
        properties = new
        {
            recallBudget = new { type = "string", @enum = new[] { "low", "mid", "high" } },
            reflectBudget = new { type = "string", @enum = new[] { "low", "mid", "high" } }
        }
    });

    private static readonly AepStorageRequirement[] Requirements =
    [
        new("endpoint", true, AepValueType.Text, AepValueProtection.Standard),
        new("token", true, AepValueType.Text, AepValueProtection.Secured)
    ];

    public static AepStorageTypeContribution Storage { get; } = new(StorageTypeId, "Hindsight service", ContributionVersion,
    [
        new(ContributionVersion, AepSchemaDigest.Compute(EmptyOptions), EmptyOptions,
            AepSchemaDigest.Compute(EmptyOptions), EmptyOptions, true, Requirements, new(false, false, false, false),
            new(100, 25_000, 16_384), null)
    ]);

    public static AepConnectedServiceTypeContribution Service { get; } = new("hindsight", "Hindsight", ContributionVersion,
    [
        AepConnectedServiceTypeVersionDescriptor.Create(ContributionVersion, EmptyOptions,
            Requirements.Select(r => new AepConnectedServiceInputDescriptor(r.Id, r.Required, r.Type, r.Protection)).ToArray(),
            Requirements.Select(r => new AepConnectedServiceExportDescriptor(r.Id, r.Type, r.Protection) { SourceInputId = r.Id }).ToArray())
    ]);

    public static AepStoreTypeContribution Store { get; } = new(StoreTypeId, "Hindsight memory bank", ContributionVersion,
    [
        new(ContributionVersion, AepSchemaDigest.Compute(BankOptions), BankOptions,
            [new(Storage.Id, ContributionVersion, AepStorageProtocol.Digest(Storage.Versions.Single()))],
            [new(AscStoreLifecycle.Profile, "1.0.0", AscContract.Identity, AscContract.Version,
                [Lifecycle(AscStoreLifecycle.Ensure, "bank_ensure"), Lifecycle(AscStoreLifecycle.Inspect, "bank_inspect")])],
            [Business(Recall), Business(Reflect)])
    ]);

    internal static IReadOnlyDictionary<string, AepCapabilityDescriptor> Capabilities { get; } =
        new Dictionary<string, AepCapabilityDescriptor>(StringComparer.Ordinal)
        {
            [AepCapabilityNames.BoundValues] = new(AepProtocol.BoundValuesCapabilityVersion),
            [AepCapabilityNames.SecretAccess] = new(AepProtocol.SecretAccessVersion),
            [AepStorageProtocol.Capability] = new(AepStorageProtocol.Version, AepStorageProtocol.BindingPath),
            [AepStoreTypeProtocol.Capability] = new(AepStoreTypeProtocol.Version),
            [AepCapabilityNames.ConnectedServiceTypes] = new(AepProtocol.ConnectedServiceTypesCapabilityVersion),
            [AepCapabilityNames.Tools] = new("1.0")
        };

    internal static AepExtensionIdentity Identity { get; } = new(Id, "Hindsight memory", "0.1.0");
    internal static IReadOnlyList<AepToolContribution> Tools { get; } = Store.Versions.Single().NativeOperations
        .Select(mapping => new AepToolContribution(mapping.Operation, mapping.Operation == Recall ? "Recall memory" : "Reflect on memory", mapping.Mcp)).ToArray();

    public static AepManifest Manifest { get; } = new(AepProtocol.Version, Identity, Capabilities,
        new(ModelProviders: [], Tools: Tools, ConnectedServiceTypes: [Service], StorageTypes: [Storage], StoreTypes: [Store]),
        new([new(Server, ServerPath)]));

    private static AepStorageOperationBinding Lifecycle(string operation, string route) =>
        new(operation, new(Server, route), AepStorageProtocol.McpProtocolVersion,
            AepStorageOperationSchema.From(AscSchemas.StoreLifecycleInput(operation)),
            AepStorageOperationSchema.From(AscSchemas.StoreLifecycleOutput(operation)), []);

    private static AepStorageOperationBinding Business(string operation) =>
        new(operation, new(Server, operation), AepStorageProtocol.McpProtocolVersion,
            AepStorageOperationSchema.From(JsonSerializer.SerializeToElement(new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "storeUid", "query" },
                properties = new
                {
                    storeUid = new { type = "string", format = "uuid" },
                    query = new { type = "string", minLength = 1, maxLength = 2048 }
                }
            })),
            AepStorageOperationSchema.From(JsonSerializer.SerializeToElement(new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "text" },
                properties = new { text = new { type = "string", maxLength = 8192 } }
            })), [new("/storeUid", "target", "Store")]);
}
