using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Asc.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.DataProtection;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StoreAllocationAdapter(StorageAscRemoteAdapter remote, LocalStoragePaths local,
    IResourceStore resources, IRequestContextScopeFactory scopes, IResourceGovernanceContext governance, IDataProtectionProvider protection)
    : IStoreAllocation
{
    private const string LocatorKind = "StoreAllocationMetadata";

    public Task<StoreAllocationObservation> EnsureAsync(InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, CancellationToken cancellationToken) =>
        ExecuteAsync(AscStoreLifecycle.Ensure, installation, store, profile, cancellationToken);

    public Task<StoreAllocationObservation> InspectAsync(InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, CancellationToken cancellationToken) =>
        ExecuteAsync(AscStoreLifecycle.Inspect, installation, store, profile, cancellationToken);

    private async Task<StoreAllocationObservation> ExecuteAsync(string operation, InstallationUid installation,
        StoreResource store, StoreProfileSnapshot profile, CancellationToken ct)
    {
        var digest = AscStoreLifecycle.ConfigurationDigest(profile.Options);
        var owner = store.ScopeRef!.Value;
        if (store.Provisioning?.ExpectedConfigurationDigest != digest || store.Definition.Storage != profile.Storage
            || store.Uid == Guid.Empty || installation.Value == Guid.Empty)
            return StoreAllocationObservation.Conflict;
        var required = profile.Implementation.Operations.SingleOrDefault(item =>
            item.Profile == AscStoreLifecycle.Profile && item.Operation == operation);
        if (required?.ProfileVersion is not { } version)
            return StoreAllocationObservation.Unavailable;

        try
        {
            if (profile.Implementation.Extension is null && profile.StoreType == StoreProfileImplementationResolver.Local)
                return await LocalAsync(operation, installation, store, profile, digest, ct);

            var address = new ScopedResourceAddress(owner, store.Namespace, LocatorKind, store.Uid.ToString("N"));
            var protector = protection.CreateProtector("Agentstration.Stores.Allocation.v1", installation.Value.ToString("N"),
                owner.Value, store.Uid.ToString("N"), profile.Storage.StorageUid.ToString("N"), profile.Storage.BindingDigest, digest);
            using var system = scopes.PushSystem();
            var saved = await resources.GetExactAsync<LocatorMetadata>(address, ct);
            var locator = saved is null ? null : protector.Unprotect(saved.Value.Ciphertext);
            var result = await remote.InvokeLifecycleAsync(profile.Storage, new(owner, store.Address),
                new(profile.StoreType.ContributionId, profile.StoreType.Version, profile.StoreType.Digest),
                new(installation.Value, owner.Value, store.Uid, digest, profile.Options, locator), version, operation, ct);
            if (result.Status == AscStoreLifecycleStatus.Ready && result.Locator is { } received
                && !await MatchLocatorAsync(address, locator, received, protector, ct))
                return StoreAllocationObservation.Conflict;
            return result.Status switch
            {
                AscStoreLifecycleStatus.Ready => StoreAllocationObservation.Ready,
                AscStoreLifecycleStatus.Missing => StoreAllocationObservation.Missing,
                AscStoreLifecycleStatus.Conflict => StoreAllocationObservation.Conflict,
                AscStoreLifecycleStatus.Unavailable => StoreAllocationObservation.Unavailable,
                _ => StoreAllocationObservation.Uncertain
            };
        }
        catch (CryptographicException)
        {
            return StoreAllocationObservation.Conflict;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return StoreAllocationObservation.Uncertain;
        }
        catch (Exception exception) when (exception is AscException or AepProtocolException or StorageException
            or IOException or UnauthorizedAccessException or HttpRequestException or SecretResolutionException
            or SecretCapabilityException or ModelContextProtocol.McpException)
        {
            return StoreAllocationObservation.Uncertain;
        }
    }

    private async Task<bool> MatchLocatorAsync(ScopedResourceAddress address, string? saved, string received,
        IDataProtector protector, CancellationToken ct)
    {
        if (saved is not null) return string.Equals(saved, received, StringComparison.Ordinal);
        using var authority = governance.Push(ResourceGovernance.Core("store-allocation.locator", "1.0.0"));
        try
        {
            await resources.CreateImmutableAsync(new LocatorMetadata
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = LocatorKind,
                ScopeRef = address.ScopeRef,
                Metadata = new() { Name = address.Name, Namespace = address.Namespace },
                Generation = 1,
                Ciphertext = protector.Protect(received)
            }, ct);
            return true;
        }
        catch (ResourceConcurrencyException)
        {
            var current = await resources.GetExactAsync<LocatorMetadata>(address, ct);
            return current is not null && string.Equals(protector.Unprotect(current.Value.Ciphertext), received, StringComparison.Ordinal);
        }
    }

    private async Task<StoreAllocationObservation> LocalAsync(string operation, InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, string digest, CancellationToken ct)
    {
        var partition = LocalPartition(installation, store.Uid, profile.Storage);
        var directory = local.DirectoryFor(partition);
        var receipt = LocalStoragePaths.Checked(Path.Combine(directory, "store-configuration.json"));
        if (!File.Exists(receipt))
        {
            if (operation == AscStoreLifecycle.Inspect) return StoreAllocationObservation.Missing;
            _ = local.EnsureDirectoryFor(partition);
            var temporary = Path.Combine(directory, ".store-" + Guid.NewGuid().ToString("N"));
            try
            {
                await File.WriteAllTextAsync(temporary, digest, ct);
                try { File.Move(temporary, receipt); }
                catch (IOException) when (File.Exists(receipt)) { }
            }
            finally { File.Delete(temporary); }
        }
        var info = new FileInfo(LocalStoragePaths.Checked(receipt));
        if (!info.Exists) return StoreAllocationObservation.Missing;
        return info.Length == digest.Length && await File.ReadAllTextAsync(receipt, ct) == digest
            ? StoreAllocationObservation.Ready : StoreAllocationObservation.Conflict;
    }

    internal static StorageRevisionReference LocalPartition(InstallationUid installation, Guid storeUid, StorageRevisionReference storage)
    {
        var evidence = SHA256.HashData(Encoding.UTF8.GetBytes($"store:{installation.Value:D}/{storage.Storage.ScopeRef.Value}/{storage.StorageUid:D}/{storeUid:D}"));
        return storage with { StorageUid = new Guid(evidence.AsSpan(0, 16)) };
    }

    private sealed record LocatorMetadata : Resource, IImmutableResource
    {
        public required string Ciphertext { get; init; }
    }
}
