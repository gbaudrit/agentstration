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
    public const string Retain = "retain";
    public const string MemoryStoreTypeId = "hindsight-bank-memory";
    public const string BankCreationHeader = "X-Agentstration-Bank-Create";
    public const string Reflect = "reflect";
    public const string StoreTypeId = "hindsight-bank";
    public const string RecallStoreTypeId = "hindsight-bank-recall";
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

    public static AepStoreTypeContribution Store { get; } =
        CreateStore(StoreTypeId, "Hindsight memory bank", BankOptions, [Business(Recall), Business(Reflect)]);

    private static AepStoreTypeContribution MemoryStore { get; } =
        CreateStore(MemoryStoreTypeId, "Hindsight read and write bank", BankOptions, [Business(Recall), Retention()]);

    private static AepStoreTypeContribution RecallStore { get; } = CreateStore(RecallStoreTypeId, "Hindsight recall bank",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new { recallBudget = new { type = "string", @enum = new[] { "low", "mid", "high" } } }
        }), [Business(Recall)]);

    private static AepStoreTypeContribution CreateStore(string id, string label, JsonElement options,
        IReadOnlyList<AepStorageOperationBinding> operations) => new(id, label, ContributionVersion,
    [
        new(ContributionVersion, AepSchemaDigest.Compute(options), options,
            [new(Storage.Id, ContributionVersion, AepStorageProtocol.Digest(Storage.Versions.Single()))],
            [new(AscStoreLifecycle.Profile, "1.0.0", AscContract.Identity, AscContract.Version,
                [Lifecycle(AscStoreLifecycle.Ensure, "bank_ensure"), Lifecycle(AscStoreLifecycle.Inspect, "bank_inspect")])],
            operations)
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
        .Concat(MemoryStore.Versions.Single().NativeOperations).DistinctBy(mapping => mapping.Operation)
        .Select(mapping => new AepToolContribution(mapping.Operation, mapping.Operation switch
        {
            Recall => "Recall relevant memories",
            Retain => "Remember a fact or preference for future runs",
            _ => "Reflect on memory"
        }, mapping.Mcp)).ToArray();

    internal static IReadOnlyList<AepStorageOperationBinding> NativeOperations(AepManifest manifest) =>
        manifest.Contributions.StoreTypes!.SelectMany(type => type.Versions)
            .SelectMany(version => version.NativeOperations).DistinctBy(mapping => mapping.Mcp).ToArray();

    public static AepManifest Manifest { get; } = CreateManifest(reflectEnabled: true);

    public static AepManifest CreateManifest(bool reflectEnabled, bool retainEnabled = false)
    {
        var types = new List<AepStoreTypeContribution> { RecallStore };
        if (reflectEnabled) types.Add(Store);
        if (retainEnabled) types.Add(MemoryStore);
        return new(AepProtocol.Version, Identity, Capabilities,
            new(ModelProviders: [], Tools: Tools.Where(tool => tool.Id == Recall
                || reflectEnabled && tool.Id == Reflect || retainEnabled && tool.Id == Retain).ToArray(),
                ConnectedServiceTypes: [Service], StorageTypes: [Storage], StoreTypes: types),
            new([new(Server, ServerPath)]));
    }

    private static AepStorageOperationBinding Lifecycle(string operation, string route) =>
        new(operation, new(Server, route), AepStorageProtocol.McpProtocolVersion,
            AepStorageOperationSchema.From(AscSchemas.StoreLifecycleInput(operation)),
            AepStorageOperationSchema.From(AscSchemas.StoreLifecycleOutput(operation)), []);

    private static AepStorageOperationBinding Retention() =>
        new(Retain, new(Server, Retain), AepStorageProtocol.McpProtocolVersion,
            AepStorageOperationSchema.From(JsonSerializer.SerializeToElement(new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "storeUid", "text" },
                properties = new
                {
                    storeUid = new { type = "string", format = "uuid" },
                    text = new { type = "string", minLength = 1, maxLength = 4096 }
                }
            })),
            AepStorageOperationSchema.From(JsonSerializer.SerializeToElement(new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "status" },
                properties = new { status = new { type = "string", @enum = new[] { "stored", "queued" } } }
            })), [new("/storeUid", "target", "Store")]);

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
