using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;

namespace Agentstration.Extensions.PostgreSql;

public static class PostgreSqlStorageTypes
{
    public const string ExtensionId = "agentstration.extensions.postgresql";
    public const string TypeId = "postgresql.jsonb";
    public const string LegacyVersion = "1.0.0";
    public const string Version = "1.1.0";
    public const string StoreTypeId = "postgresql-jsonb-store";
    public const string StoreTypeVersion = "1.0.0";
    public static JsonElement ConfigurationSchema { get; } = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
    private static JsonElement LegacyEnvelopeSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        additionalProperties = false,
        properties = new
        {
            get = new { type = "boolean" },
            put = new { type = "boolean" },
            delete = new { type = "boolean" },
            query = new { type = "boolean" },
            publish = new { type = "boolean" },
            maximumPageSize = new { type = "integer", minimum = 1, maximum = 100 },
            maximumDocumentBytes = new { type = "integer", minimum = 1, maximum = 65536 },
            maximumResultBytes = new { type = "integer", minimum = 65536, maximum = 196608 },
            writeModes = new
            {
                type = "array",
                maxItems = 6,
                items = new { type = "string", @enum = AscStoreWriteModes.All }
            },
            queryProfiles = new { type = "array", minItems = 1, maxItems = 8, items = new { type = "string", maxLength = 128 } }
        }
    });
    public static JsonElement EnvelopeSchema { get; } = ConfigurableEnvelopeSchema();

    private static JsonElement ConfigurableEnvelopeSchema()
    {
        var schema = JsonNode.Parse(LegacyEnvelopeSchema.GetRawText())!.AsObject();
        var properties = schema["properties"]!;
        foreach (var name in new[] { "maximumPageSize", "maximumDocumentBytes", "maximumResultBytes" })
        {
            var property = properties[name]!.AsObject();
            property.Remove("maximum");
            property["minimum"] = 1;
        }
        return JsonSerializer.SerializeToElement(schema);
    }

    public static IReadOnlyList<AepStorageRequirement> Requirements { get; } =
    [new("host", true, AepValueType.Text, AepValueProtection.Standard),
     new("port", true, AepValueType.WholeNumber, AepValueProtection.Standard),
     new("database", true, AepValueType.Text, AepValueProtection.Standard),
     new("username", true, AepValueType.Text, AepValueProtection.Standard),
     new("password", true, AepValueType.Text, AepValueProtection.Secured)];
    public static IReadOnlyList<AscStructuredCapability> ModelCapabilities { get; } =
    [
        new(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, CsdlDocumentModel.Ingestion,
            new(ODataDocumentProfile.Id, ODataDocumentProfile.Version, ODataDocumentProfile.Encoding),
            ["entity-set", "entity-type", "complex-type", "simple-key", "primitive-scalar", "embedded-collection", "required-reference",
                .. AscStoreWriteModes.All.Select(mode => "write-" + mode)])
    ];
    public static IReadOnlyList<AepStorageTypeContribution> Contributions { get; } =
    [new(TypeId, "PostgreSQL JSONB documents", Version,
        [Describe(LegacyVersion, LegacyEnvelopeSchema), Describe(Version, EnvelopeSchema)])];

    public static AepStoreTypeContribution StoreType { get; } = new(StoreTypeId, "PostgreSQL JSONB Store", StoreTypeVersion,
    [
        new(StoreTypeVersion, AepSchemaDigest.Compute(ConfigurationSchema), ConfigurationSchema,
            Contributions.Single().Versions.Select(version => new AepStorageTypePin(TypeId, version.Version,
                AepStorageProtocol.Digest(version))).ToArray(),
            [
                new(AscDocuments.Profile, "1.0.0", AscContract.Identity, AscContract.Version,
                    AscDocumentSchemas.Operations.Select(operation => new AepStorageOperationBinding(operation,
                        new("documents", "ascdoc_" + operation), AepStorageProtocol.McpProtocolVersion,
                        AepStorageOperationSchema.From(AscDocumentSchemas.Input(operation)),
                        AepStorageOperationSchema.From(AscDocumentSchemas.Output(operation)), [])).ToArray())
            ], [])
    ]);

    private static AepStorageTypeVersion Describe(string version, JsonElement schema) =>
        new(version, AepSchemaDigest.Compute(ConfigurationSchema), ConfigurationSchema,
            AepSchemaDigest.Compute(schema), schema, true, Requirements,
            new(false, false, false, false), new(100, 65536, 65536),
            new(AscDocuments.Profile, "documents", "ascdoc", "postgresql-jsonb", LegacyVersion)
            { Contract = AscContract.Identity, Revision = AscContract.Version, McpProtocolVersion = AepStorageProtocol.McpProtocolVersion })
        {
            Documents = new(true, true, true, true, true, [new(ODataDocumentProfile.Id, ODataDocumentProfile.Version, ODataDocumentProfile.Encoding)])
            {
                DocumentSelection = true,
                Structured = ModelCapabilities.Select(capability => new AepStorageStructuredCapability(
                    capability.ModelFormat, capability.ModelDialect,
                    new(capability.Ingestion.Id, capability.Ingestion.Version, capability.Ingestion.Encoding),
                    new(capability.Query.Id, capability.Query.Version, capability.Query.Encoding),
                    capability.SupportedConstructs)).ToArray()
            }
        };
}

/// <summary>Independent service contribution; Storage binds compatible exports, never this contributor's identity.</summary>
public static class PostgreSqlConnectedServiceType
{
    public static AepConnectedServiceTypeContribution Contribution { get; } = new("postgresql", "PostgreSQL", "1.0.0",
        [AepConnectedServiceTypeVersionDescriptor.Create("1.0.0", PostgreSqlStorageTypes.ConfigurationSchema,
            PostgreSqlStorageTypes.Requirements.Select(r => new AepConnectedServiceInputDescriptor(r.Id, r.Required, r.Type, r.Protection)).ToArray(),
            PostgreSqlStorageTypes.Requirements.Select(r => new AepConnectedServiceExportDescriptor(r.Id, r.Type, r.Protection) { SourceInputId = r.Id }).ToArray())]);
}

public sealed record PostgreSqlDocumentEnvelope(bool Get = true, bool Put = false, bool Delete = false,
    bool Query = true, bool Publish = false, int? MaximumPageSize = null, int? MaximumDocumentBytes = null,
    int? MaximumResultBytes = null, IReadOnlyList<string>? QueryProfiles = null)
{
    public IReadOnlyList<string>? WriteModes { get; init; }

    public AscDocumentPolicy For(string collection, AscStructuredIngestionLimits limits)
    {
        var resultBytes = MaximumResultBytes ?? limits.MaximumResultBytes;
        return new(collection, Get, Put, Delete, Query, Publish,
            MaximumPageSize ?? Math.Min(limits.DefaultPageSize, limits.MaximumPageSize),
            MaximumDocumentBytes ?? Math.Min(limits.MaximumDocumentBytes, resultBytes),
            resultBytes, QueryProfiles ?? [ODataDocumentProfile.Id])
        { WriteModes = WriteModes };
    }
}
