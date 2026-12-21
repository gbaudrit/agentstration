using System.Security.Cryptography;
using System.Text.Json;

namespace Agentstration.Asc.Abstractions;

public static class AscDocumentValidation
{
    private static readonly AscStructuredIngestionLimits DefaultLimits = new();
    public static string Digest(JsonElement value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, AscContract.JsonOptions)));

    public static void Identity(string value)
    {
        AscValidation.Require(value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'),
            "invalid_request", "A bounded logical identity is required.");
    }

    public static void Policy(AscDocumentPolicy policy, AscStructuredIngestionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        Identity(policy.Collection);
        if (policy.DocumentIds is { } ids)
        {
            AscValidation.Require((limits is null || ids.Count <= limits.MaximumSelectedDocumentIds)
                && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count,
                "invalid_policy", "Document selection exceeds its bound or contains duplicates.");
            foreach (var id in ids) Identity(id);
            AscValidation.Require(!policy.Put && !policy.Delete && !policy.Publish && policy.WriteModes is not { Count: > 0 }, "invalid_policy", "A document subset is read-only.");
        }
        AscValidation.Require(policy.WriteModes is null || policy.WriteModes.Count <= AscDataSpaceWriteModes.All.Count
            && policy.WriteModes.Distinct(StringComparer.Ordinal).Count() == policy.WriteModes.Count
            && policy.WriteModes.All(AscDataSpaceWriteModes.All.Contains), "invalid_policy", "Invalid DataSpace write restrictions.");
        AscValidation.Require(policy.MaximumPageSize is > 0 and < int.MaxValue
            && policy.MaximumDocumentBytes > 0 && policy.MaximumResultBytes >= policy.MaximumDocumentBytes
            && policy.MaximumResultBytes < Array.MaxLength
            && policy.QueryProfiles is { Count: <= 8 } && (!policy.Query || policy.QueryProfiles.Count > 0)
            && policy.QueryProfiles.All(p => !string.IsNullOrWhiteSpace(p) && p.Length <= 128)
            && policy.QueryProfiles.Distinct(StringComparer.Ordinal).Count() == policy.QueryProfiles.Count,
            "invalid_policy", "Invalid document restrictions.");
    }

    public static AscDocumentPolicy Intersect(AscDocumentPolicy maximum, AscDocumentPolicy grant)
    {
        Policy(maximum); Policy(grant);
        AscValidation.Require(maximum.Collection == grant.Collection, "forbidden", "The collection is not authorized.");
        var profiles = maximum.QueryProfiles!.Intersect(grant.QueryProfiles!, StringComparer.Ordinal).ToArray();
        return maximum with
        {
            Get = maximum.Get && grant.Get,
            Put = maximum.Put && grant.Put,
            Delete = maximum.Delete && grant.Delete,
            Query = maximum.Query && grant.Query && profiles.Length > 0,
            Publish = maximum.Publish && grant.Publish,
            MaximumPageSize = Math.Min(maximum.MaximumPageSize, grant.MaximumPageSize),
            MaximumDocumentBytes = Math.Min(maximum.MaximumDocumentBytes, grant.MaximumDocumentBytes),
            MaximumResultBytes = Math.Min(maximum.MaximumResultBytes, grant.MaximumResultBytes),
            DocumentIds = maximum.DocumentIds is null ? grant.DocumentIds : grant.DocumentIds is null ? maximum.DocumentIds
                : maximum.DocumentIds.Intersect(grant.DocumentIds, StringComparer.Ordinal).ToArray(),
            QueryProfiles = profiles,
            WriteModes = maximum.WriteModes is null || grant.WriteModes is null ? null
                : maximum.WriteModes.Intersect(grant.WriteModes, StringComparer.Ordinal).ToArray()
        };
    }

    public static bool IsNarrower(AscDocumentPolicy candidate, AscDocumentPolicy maximum)
    {
        var effective = Intersect(maximum, candidate);
        return effective with { QueryProfiles = candidate.QueryProfiles, DocumentIds = candidate.DocumentIds, WriteModes = candidate.WriteModes } == candidate
            && (effective.DocumentIds is null ? candidate.DocumentIds is null : candidate.DocumentIds is not null && effective.DocumentIds.SequenceEqual(candidate.DocumentIds, StringComparer.Ordinal))
            && (effective.WriteModes ?? []).SequenceEqual(candidate.WriteModes ?? [], StringComparer.Ordinal)
            && effective.QueryProfiles!.SequenceEqual(candidate.QueryProfiles!, StringComparer.Ordinal);
    }

    public static void Demand(AscDocumentContext context, string operation)
    {
        AscValidation.Store(context.Store);
        Identity(context.Selection.Collection);
        if (context.Selection.Publication is { } publication) Identity(publication);
        AscValidation.Require(context.Policy.Collection == context.Selection.Collection
            && !string.IsNullOrWhiteSpace(context.Subject) && !string.IsNullOrWhiteSpace(context.AuthorizationRevision),
            "forbidden", "The effective document target is not authorized.");
        var allowed = operation switch
        {
            "get" => context.Policy.Get,
            "put" => context.Policy.Put && context.Selection.Publication is null,
            "delete" => context.Policy.Delete && context.Selection.Publication is null,
            "query" => context.Policy.Query,
            "prepare" => context.Policy.Publish && context.Selection.Publication is null,
            "write" => context.Selection.Target is not null && context.Selection.Publication is null
                && context.Policy.WriteModes is { Count: > 0 },
            "follow_related" => context.Policy.Query && context.Policy.DocumentIds is null && context.Selection.Publication is not null
                && context.ModelBinding?.RelatedSet?.ParentReadProperties is { Count: > 0 },
            "ingest_related" => context.Policy.Publish && context.Selection.Publication is null && context.ModelBinding?.RelatedSet is not null,
            "ingest" => context.Policy.Publish && context.Selection.Publication is null && context.Selection.Target is not null,
            "check_model" => context.Selection.Target is not null && (context.Policy.Publish || context.Policy.Query),
            "seal" or "retire" => context.Policy.Publish,
            "inspect" => context.Policy.Get || context.Policy.Query || context.Policy.Publish,
            "describe" => true,
            _ => false
        };
        AscValidation.Require(allowed, "forbidden", "The document operation is not authorized.");
    }

    public static void Publication(AscDocumentContext context, string publication)
    {
        Identity(publication);
        AscValidation.Require(context.Selection.Publication == publication, "forbidden", "The exact publication is not authorized.");
    }

    public static void Document(JsonElement value, int maximumBytes, AscStructuredIngestionLimits? limits = null)
    {
        AscValidation.Require(value.ValueKind == JsonValueKind.Object, "limit_exceeded", "A bounded JSON object document is required.");
        var received = JsonSerializer.SerializeToUtf8Bytes(value).Length;
        if (received > maximumBytes)
            throw new AscException("limit_exceeded", FormattableString.Invariant(
                $"ASC document validation: received {received} bytes; the effective document limit is {maximumBytes} bytes."))
            { ProviderFailure = AscProviderFailureKind.Rejected };
        ValidateJson(value, 0, limits ?? DefaultLimits);
    }

    public static void ValidateJson(JsonElement value, int depth = 0) =>
        ValidateJson(value, depth, DefaultLimits);

    public static void ValidateJson(JsonElement value, AscStructuredIngestionLimits limits) =>
        ValidateJson(value, 0, limits);

    public static void ValidatePublicationInvocation(JsonElement value, AscStructuredIngestionLimits limits) =>
        ValidateJson(value, 0, limits, publicationInvocation: true);

    internal static void ValidatePublicationEvidence(JsonElement value, AscStructuredIngestionLimits limits) =>
        ValidateJson(value, 0, limits, publicationArguments: true);

    public static void ValidateIngestionInvocation(JsonElement value, AscStructuredIngestionLimits limits) =>
        ValidateJson(value, 0, limits, ingestionInvocation: true);

    public static void ValidateIngestionInput(JsonElement value, string sourcePointer, AscStructuredIngestionLimits limits)
    {
        var records = value;
        foreach (var segment in sourcePointer.Split('/').Skip(1))
        {
            var key = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            AscValidation.Require(records.ValueKind == JsonValueKind.Object && records.TryGetProperty(key, out records),
                "invalid_input", "The mapped source value is unavailable.");
        }
        ValidateJson(value, 0, limits, ingestionRecords: records);
    }

    private static void ValidateJson(JsonElement value, int depth, AscStructuredIngestionLimits limits,
        bool publicationInvocation = false, bool publicationArguments = false, bool publicationDocuments = false,
        bool ingestionInvocation = false, bool ingestionArguments = false, JsonElement ingestionRecords = default)
    {
        AscValidation.Require(depth <= limits.MaximumJsonDepth, "limit_exceeded", "JSON nesting exceeds its limit.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                AscValidation.Require(names.Add(property.Name) && !property.Name.Contains('\0'), "invalid_request", "Invalid or duplicate JSON property.");
                // Ingestion validates logical data against the admitted mapping after authorization.
                if (ingestionArguments && property.NameEquals("logicalData")) continue;
                ValidateJson(property.Value, depth + 1, limits,
                    publicationArguments: publicationInvocation && property.NameEquals("arguments"),
                    publicationDocuments: publicationArguments && property.NameEquals("documents"),
                    ingestionArguments: ingestionInvocation && property.NameEquals("arguments"), ingestionRecords: ingestionRecords);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var count = value.GetArrayLength();
            var selected = ingestionRecords.ValueKind == JsonValueKind.Array && value.Equals(ingestionRecords);
            if ((publicationDocuments || selected) && count > limits.MaximumRecordsPerPublication)
                throw limits.PublicationCountExceeded(count, selected ? "ASC structured ingestion" : "ASC prepare");
            if (!publicationDocuments && !selected)
                AscValidation.Require(count <= limits.MaximumJsonArrayItems, "limit_exceeded", "The array exceeds its limit.");
            foreach (var item in value.EnumerateArray()) ValidateJson(item, depth + 1, limits, ingestionRecords: ingestionRecords);
        }
        else if (value.ValueKind == JsonValueKind.String)
            AscValidation.Require(!value.GetString()!.Contains('\0'), "invalid_request", "NUL is not supported in document strings.");
        else if (value.ValueKind == JsonValueKind.Number)
            AscValidation.Require(value.TryGetDecimal(out var number) && JsonElement.DeepEquals(value, JsonSerializer.SerializeToElement(number)),
                "unsupported_value", "Numbers must be exactly representable in the profile decimal domain.");
    }
}
