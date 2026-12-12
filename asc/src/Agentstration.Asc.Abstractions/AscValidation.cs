using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;

namespace Agentstration.Asc.Abstractions;

public static class AscValidation
{
    public static TimeSpan MaximumRequestValidity { get; } = TimeSpan.FromMinutes(5);

    public static bool IsProviderDiagnostic(AscProviderFailureKind? kind, string? code, string? message) =>
        kind is AscProviderFailureKind.Rejected or AscProviderFailureKind.Unavailable or AscProviderFailureKind.Timeout
        && code is { Length: > 0 and <= 128 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
        && message is { Length: > 0 and <= 1024 } && !string.IsNullOrWhiteSpace(message) && !message.Any(char.IsControl);

    public static void Require([DoesNotReturnIf(false)] bool condition, string code, string message)
    {
        if (!condition) throw new AscException(code, message);
    }

    public static void RequestId(string value) => Require(
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl),
        "invalid_request", "A bounded request identity is required.");

    public static void Policy(AscAccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        Prefix(policy.Prefix);
        Require(policy.MaxReadBytes is > 0 and <= AscContract.MaxContentBytes
            && policy.MaxWriteBytes is > 0 and <= AscContract.MaxContentBytes
            && policy.MaxPageSize is > 0 and <= AscContract.MaxPageSize,
            "invalid_policy", "Policy limits exceed the content profile.");
        if (policy.KeyFrom is not null) Key(policy.KeyFrom);
        if (policy.KeyBefore is not null) Key(policy.KeyBefore);
        Require(policy.KeyFrom is null || policy.KeyBefore is null
            || string.CompareOrdinal(policy.KeyFrom, policy.KeyBefore) < 0, "invalid_policy", "Invalid key range.");
    }

    public static void Store(AscStoreRef store)
    {
        Require(store is not null, "invalid_request", "A logical storage target is required.");
        RequestId(store.StoreId);
        RequestId(store.BindingId);
        RequestId(store.Revision);
    }

    public static void Context(AscAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Store(context.Store);
        RequestId(context.Subject);
        RequestId(context.AuthorizationRevision);
        Policy(context.Policy);
    }

    public static void Key(string key)
    {
        Require(!string.IsNullOrEmpty(key) && key.Length <= 256 && !key.StartsWith('/')
            && !key.EndsWith('/') && !key.Contains('\\') && !key.Any(char.IsControl)
            && key.Split('/').All(part => part.Length > 0 && part is not "." and not ".."),
            "invalid_request", "Keys must be bounded relative logical names.");
    }

    public static void Prefix(string prefix)
    {
        Require(prefix is not null && prefix.Length <= 256, "invalid_request", "Invalid prefix.");
        if (prefix.Length > 0) Key(prefix.EndsWith('/') ? prefix[..^1] : prefix);
    }

    /// <summary>Checks that an effective policy cannot widen the caller's authorized restrictions.</summary>
    public static bool IsNarrower(AscAccessPolicy actual, AscAccessPolicy requested) =>
        (!actual.CanList || requested.CanList) && (!actual.CanStat || requested.CanStat)
        && (!actual.CanRead || requested.CanRead) && (!actual.CanWrite || requested.CanWrite)
        && actual.Prefix.StartsWith(requested.Prefix, StringComparison.Ordinal)
        && actual.MaxReadBytes <= requested.MaxReadBytes && actual.MaxWriteBytes <= requested.MaxWriteBytes
        && actual.MaxPageSize <= requested.MaxPageSize
        && (requested.KeyFrom is null || actual.KeyFrom is not null && string.CompareOrdinal(actual.KeyFrom, requested.KeyFrom) >= 0)
        && (requested.KeyBefore is null || actual.KeyBefore is not null && string.CompareOrdinal(actual.KeyBefore, requested.KeyBefore) <= 0);

    public static bool Allows(AscAccessPolicy policy, string key) => key.StartsWith(policy.Prefix, StringComparison.Ordinal)
        && (policy.KeyFrom is null || string.CompareOrdinal(key, policy.KeyFrom) >= 0)
        && (policy.KeyBefore is null || string.CompareOrdinal(key, policy.KeyBefore) < 0);

    public static void DemandKey(AscAccessContext context, string key)
    {
        Key(key);
        Require(Allows(context.Policy, key), "forbidden", "The key is outside the authorized store scope.");
    }

    public static void Item(AscProviderObject value)
    {
        Require(value is not null, "invalid_result", "Missing object metadata.");
        Key(value.Key);
        if (value.Version is not null) RequestId(value.Version);
        Require(value.Length >= 0 && (value.Sha256 is null || value.Sha256 is { Length: 64 } && value.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')),
            "invalid_result", "Invalid object metadata.");
    }

    public static byte[] Content(string content, int limit)
    {
        Require(content is not null && content.Length <= ((limit + 2L) / 3) * 4, "limit_exceeded", "Content exceeds the payload limit.");
        try
        {
            var bytes = Convert.FromBase64String(content);
            Require(bytes.Length <= limit && Convert.ToBase64String(bytes) == content, "limit_exceeded", "Invalid or excessive content.");
            return bytes;
        }
        catch (FormatException) { throw new AscException("invalid_request", "Content must use canonical base64."); }
    }

    public static byte[] Text(string text, int limit)
    {
        var encoding = new System.Text.UTF8Encoding(false, true);
        try
        {
            Require(encoding.GetByteCount(text) <= limit, "limit_exceeded", "Text exceeds the byte limit.");
            return encoding.GetBytes(text);
        }
        catch (System.Text.EncoderFallbackException) { throw new AscException("invalid_text", "Text contains invalid Unicode."); }
    }

    public static void Deadline(DateTimeOffset deadline, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        Require(deadline > now && deadline <= now.Add(MaximumRequestValidity), "request_expired", "Validity must be within the next five minutes.");
    }

    public static void Deadline(DateTimeOffset deadline, TimeProvider clock, TimeSpan maximumValidity)
    {
        var validity = deadline - clock.GetUtcNow();
        if (validity <= TimeSpan.Zero || validity > maximumValidity)
            throw new AscException("request_expired", FormattableString.Invariant(
                $"Validity must be within the next {maximumValidity.TotalSeconds} seconds."));
    }

    public static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static T Parse<T>(JsonElement json)
    {
        try { return json.Deserialize<T>(AscContract.JsonOptions) ?? throw new AscException("invalid_request", "A JSON object is required."); }
        catch (JsonException) { throw new AscException("invalid_request", "The payload does not match the ASC schema."); }
    }
}
