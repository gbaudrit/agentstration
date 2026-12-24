using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Schema;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Xml;

namespace Agentstration.Asc.Server;

/// <summary>Instance ceilings, independent of the standalone XSD authoring limits.</summary>
public sealed record AscXmlLimits(int MaximumDepth = 32, int MaximumNodes = 8192, int MaximumAttributesPerElement = 64,
    int MaximumSelectedNodes = 8192, int MaximumArrayItems = 100, int MaximumMappingOperations = 32768);

/// <summary>An immutable adapter registered on a protected binding, never supplied in MCP arguments.</summary>
public sealed record AscNativeAdapter
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Func<ReadOnlyMemory<byte>, AscStructuredIngestionLimits, CancellationToken, JsonElement> adapt;
    public IReadOnlyList<string> Modes { get; init; } = ["inline"];
    public AscModelDefinition? Definition { get; }
    internal AscAdaptationPin? Pin { get; }
    internal string MediaType { get; }

    private AscNativeAdapter(string mediaType, AscModelDefinition? definition, string? engineRevision,
        Func<ReadOnlyMemory<byte>, AscStructuredIngestionLimits, CancellationToken, JsonElement> adapt)
    {
        MediaType = mediaType;
        Definition = definition;
        Pin = definition is null ? null : new(definition.Format, definition.Version, definition.Digest, engineRevision!);
        this.adapt = adapt;
    }

    public static AscNativeAdapter Json { get; } = new("application/json", null, null, (bytes, limits, _) =>
        JsonElement.Parse(bytes.Span, new JsonDocumentOptions { MaxDepth = limits.MaximumJsonDepth }));

    public static AscNativeAdapter Xml(string mediaType, string id, string version, string xsd, JsonElement rules,
        AscXmlLimits? options = null, CancellationToken ct = default)
    {
        const string engine = "xml.to_json/1.0.0";
        AscValidation.RequestId(mediaType);
        AscValidation.RequestId(id);
        AscValidation.RequestId(version);
        AscValidation.Require(mediaType is "application/xml" or "text/xml" || mediaType.EndsWith("+xml", StringComparison.Ordinal),
            "unsupported_capability", "An exact XML media type is required.");
        var xml = options ?? new();
        AscValidation.Require(xml.MaximumDepth > 0 && xml.MaximumNodes > 0 && xml.MaximumAttributesPerElement > 0
            && xml.MaximumSelectedNodes > 0 && xml.MaximumArrayItems > 0 && xml.MaximumMappingOperations > 0,
            "invalid_policy", "XML instance limits must be positive.");
        try
        {
            var schema = XmlInput.Parse(xsd, 65536, 32, 8192, 64, Check, ct);
            XmlInput.RequireLocalSchema(schema);
            var schemas = new XmlSchemaSet { XmlResolver = null };
            using (var reader = schema.CreateReader()) schemas.Add(XmlSchema.Read(reader, null)!);
            schemas.Compile();
            var mapping = rules.Clone();
            XmlProjection.ValidateRules(mapping);
            var content = JsonSerializer.SerializeToElement(new { id, version, engine, xsd, rules = mapping }, AscContract.JsonOptions);
            var definition = new AscModelDefinition(id, engine, version, AscStructuredEvidence.Digest(content), content);
            return new(mediaType, definition, engine, (bytes, limits, token) =>
            {
                var document = XmlInput.Parse(StrictUtf8.GetString(bytes.Span), limits.MaximumInputBytes,
                    xml.MaximumDepth, xml.MaximumNodes, xml.MaximumAttributesPerElement, Check, token);
                AscValidation.Require(document.Declaration?.Encoding is not { Length: > 0 } declared
                    || declared.Equals("utf-8", StringComparison.OrdinalIgnoreCase),
                    "unsupported_encoding", "The declared XML encoding differs from the accepted encoding.");
                document.Validate(schemas, null);
                token.ThrowIfCancellationRequested();
                return XmlProjection.Project(document, mapping, xml.MaximumSelectedNodes, xml.MaximumArrayItems,
                    xml.MaximumMappingOperations, limits.MaximumLogicalBytes, (actual, maximum, unit, property, _) =>
                        Check(actual, maximum, unit, property), token);
            });
        }
        catch (Exception ex) when (ex is XmlException or XmlSchemaException or XmlProjectionException or ArgumentException)
        {
            throw new AscException("invalid_adaptation", "Invalid local schema or conversion declaration.");
        }
    }

    private static void Check(long actual, int maximum, string unit, string property) =>
        AscValidation.Require(actual <= maximum, "limit_exceeded", "An XML processing limit was exceeded.");

    internal JsonElement Adapt(ReadOnlyMemory<byte> bytes, AscStructuredIngestionLimits limits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return adapt(bytes.Span.StartsWith("\uFEFF"u8) ? bytes[3..] : bytes, limits, ct);
        }
        catch (Exception ex) when (ex is JsonException or XmlException or XmlSchemaException or XmlProjectionException
            or DecoderFallbackException or FormatException or OverflowException)
        {
            throw new AscException("invalid_input", "The native content does not satisfy its accepted profile.");
        }
    }
}
