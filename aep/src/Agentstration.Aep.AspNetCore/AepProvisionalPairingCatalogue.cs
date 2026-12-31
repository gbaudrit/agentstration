using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Agentstration.Aep.Abstractions;

namespace Agentstration.Aep.AspNetCore;

internal sealed class AepProvisionalPairingCatalogue(AepPairingStateStore pairing, AepPairingOptions options,
    IHttpClientFactory clients, TimeProvider time)
{
    internal const string AuthorityClientName = "aep-catalogue-enrollment-authority";
    private readonly object sync = new();
    private CatalogueLease? pending;

    public void Open(AepProvisionalCatalogueGrant grant)
    {
        var now = time.GetUtcNow();
        if (grant.StageId == Guid.Empty || grant.ExpiresAt <= now || grant.ExpiresAt - now > AepEnrollmentProtocol.MaximumCatalogueLease
            || string.IsNullOrWhiteSpace(grant.ClientId) || !IsToken(grant.ReadToken) || !IsToken(grant.LeaseProof)
            || !IsToken(grant.ActivationProof))
            throw new AepPairingException("invalid_catalogue_grant", "The enrollment authority returned an invalid catalogue grant.", 502);

        lock (sync)
        {
            Clear();
            var expiry = time.CreateTimer(_ => Cancel(grant.StageId), null, grant.ExpiresAt - now, Timeout.InfiniteTimeSpan);
            pending = new(grant.ClientId, new(grant.StageId, pairing.InstanceId, grant.LeaseProof),
                grant.ExpiresAt, Digest(grant.ReadToken), Digest(grant.ActivationProof), expiry);
        }
    }

    public void Cancel(Guid stageId)
    {
        lock (sync)
        {
            if (pending?.Proof.StageId == stageId) Clear();
        }
    }

    public async Task<Guid?> AuthenticateReadAsync(byte[] suppliedDigest, CancellationToken cancellationToken)
    {
        CatalogueLease? lease;
        lock (sync)
        {
            lease = Current();
            if (lease is null || !CryptographicOperations.FixedTimeEquals(lease.ReadDigest, suppliedDigest))
                return null;
        }

        var status = await CheckAuthorityAsync(lease, cancellationToken);
        lock (sync)
            return status is { Active: true, Approved: false } && ReferenceEquals(Current(), lease) ? lease.Proof.StageId : null;
    }

    public async Task<bool> ActivateAsync(AepProvisionalCatalogueActivation activation, CancellationToken cancellationToken)
    {
        if (!IsToken(activation.ActivationProof) || !IsToken(activation.AccessToken)) return false;
        var proofDigest = Digest(activation.ActivationProof);
        CatalogueLease? lease;
        try
        {
            lock (sync)
            {
                lease = Current();
                if (lease is null || activation.StageId != lease.Proof.StageId || activation.InstanceId != pairing.InstanceId
                    || activation.ClientId != lease.ClientId || !CryptographicOperations.FixedTimeEquals(lease.ActivationDigest, proofDigest))
                    return false;
            }
        }
        finally { CryptographicOperations.ZeroMemory(proofDigest); }

        var status = await CheckAuthorityAsync(lease, cancellationToken);
        lock (sync)
        {
            if (status is not { Active: true, Approved: true } || !ReferenceEquals(Current(), lease)) return false;
            pairing.SetPaired(activation.ClientId, activation.AccessToken);
            Clear();
            return true;
        }
    }

    private CatalogueLease? Current()
    {
        if (pending is not null && (pending.ExpiresAt <= time.GetUtcNow() || pairing.IsPaired || pairing.IsRevoked))
            Clear();
        return pending;
    }

    private async Task<AepProvisionalCatalogueLeaseStatus?> CheckAuthorityAsync(CatalogueLease lease, CancellationToken cancellationToken)
    {
        try
        {
            using var client = clients.CreateClient(AuthorityClientName);
            client.BaseAddress = options.AuthorityUrl;
            using var response = await client.PostAsJsonAsync(AepEnrollmentProtocol.CatalogueLeasePath,
                lease.Proof, AepProtocol.JsonOptions, cancellationToken);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<AepProvisionalCatalogueLeaseStatus>(AepProtocol.JsonOptions, cancellationToken)
                : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or System.Text.Json.JsonException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private void Clear()
    {
        if (pending is not { } lease) return;
        CryptographicOperations.ZeroMemory(lease.ReadDigest);
        CryptographicOperations.ZeroMemory(lease.ActivationDigest);
        lease.Expiry.Dispose();
        pending = null;
    }

    private static bool IsToken(string? value) => value is { Length: >= 32 and <= 256 } && !string.IsNullOrWhiteSpace(value);

    private static byte[] Digest(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed record CatalogueLease(string ClientId, AepProvisionalCatalogueLease Proof, DateTimeOffset ExpiresAt,
        byte[] ReadDigest, byte[] ActivationDigest, ITimer Expiry);
}
