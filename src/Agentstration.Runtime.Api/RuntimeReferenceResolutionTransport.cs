using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Agentstration.Runtime.Api;

internal sealed class RuntimeReferenceResolutionProof(IDataProtectionProvider dataProtection)
{
    internal const string HeaderName = "X-Agentstration-Reference-Resolution";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ITimeLimitedDataProtector protector = dataProtection
        .CreateProtector("Agentstration.Runtime.ReferenceResolution.v1").ToTimeLimitedDataProtector();

    public string Issue(RuntimeReferenceResolutionRequest request) =>
        protector.Protect(Digest(request), lifetime: TimeSpan.FromSeconds(30));

    public bool IsValid(RuntimeReferenceResolutionRequest request, string? proof)
    {
        if (string.IsNullOrEmpty(proof) || proof.Length > 512) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(protector.Unprotect(proof)),
                Convert.FromHexString(Digest(request)));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            return false;
        }
    }

    private static string Digest(RuntimeReferenceResolutionRequest request) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Json)));
}

internal sealed class RuntimeReferenceResolutionTransport(RuntimeReferenceHttpClient client,
    RuntimeReferenceResolutionProof proofs, IOptionsMonitor<RuntimeReferenceTransportOptions> options)
    : IRuntimeReferenceReadTransport
{
    public bool IsConfigured => options.CurrentValue.ParseOrigin() is not null;

    public async Task<string?> ResolveValueAsync(ResourceScopeRef scope, RuntimeAssignmentTargetKind targetKind, string rootRunId,
        Guid recipient, string alias, CancellationToken cancellationToken)
    {
        var request = new RuntimeReferenceResolutionRequest(scope, rootRunId, recipient, [new($"[[v:{alias}]]", "")])
        { TargetKind = targetKind };
        try
        {
            var response = await client.ResolveAsync(request, (http, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                http.Headers.Add(RuntimeReferenceResolutionProof.HeaderName, proofs.Issue(request));
                return ValueTask.CompletedTask;
            }, cancellationToken);
            return response.Results is [{ ErrorCode: null } result] ? result.Value : null;
        }
        catch (RuntimeReferenceHttpException exception) when (exception.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
