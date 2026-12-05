using System.Security.Cryptography;
using System.Text;

namespace Agentstration.Secrets.Abstractions;

public static class OriginBoundSecret
{
    public const string BootstrapOwnerAnnotation = "agentstration.io/bootstrap-pat-owner";
    public const string OriginAnnotation = "agentstration.io/secret-destination-origin";
    private static ReadOnlySpan<byte> Marker => "agentstration:origin-bound:v1\n"u8;

    public static string? Origin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            && uri.Host.Length > 0 && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;

    public static SecretValue Wrap(string origin, SecretValue value)
    {
        if (Origin(origin) != origin) throw new ArgumentException("An HTTPS or loopback HTTP origin is required.", nameof(origin));
        var originBytes = Encoding.UTF8.GetBytes(origin);
        var bytes = new byte[Marker.Length + originBytes.Length + 1 + value.AccessValue().Length];
        Marker.CopyTo(bytes);
        originBytes.CopyTo(bytes, Marker.Length);
        bytes[Marker.Length + originBytes.Length] = (byte)'\n';
        value.AccessValue().Span.CopyTo(bytes.AsSpan(Marker.Length + originBytes.Length + 1));
        try { return new SecretValue(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static bool IsWrapped(SecretValue value) => value.AccessValue().Span.StartsWith(Marker);

    public static SecretValue? Unwrap(SecretValue value, string? destinationOrigin)
    {
        if (!IsWrapped(value) || destinationOrigin is null || Origin(destinationOrigin) != destinationOrigin) return null;
        var body = value.AccessValue().Span[Marker.Length..];
        var separator = body.IndexOf((byte)'\n');
        if (separator <= 0 || !body[..separator].SequenceEqual(Encoding.UTF8.GetBytes(destinationOrigin)))
            return null;
        return new SecretValue(body[(separator + 1)..]);
    }
}
