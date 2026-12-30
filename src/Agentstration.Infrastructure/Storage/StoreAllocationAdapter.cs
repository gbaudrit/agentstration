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

    public Task<StoreAllocationObservation> DeleteAsync(InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, CancellationToken cancellationToken) =>
        ExecuteAsync(AscStoreLifecycle.Delete, installation, store, profile, cancellationToken);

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
            if (profile.Implementation.Extension is null && (profile.StoreType == StoreProfileImplementationResolver.Local
                || profile.StoreType == StoreProfileImplementationResolver.RetirableLocal))
                return await LocalAsync(operation, installation, store, profile, digest, ct);

            var (address, protector) = Locator(installation, store, profile, digest);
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
                AscStoreLifecycleStatus.Deleted => StoreAllocationObservation.Deleted,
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

    internal async Task<AepStoreOperationTarget> ReadReadyTargetAsync(InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, CancellationToken ct)
    {
        var digest = AscStoreLifecycle.ConfigurationDigest(profile.Options);
        if (store.Status.ProvisioningState != ProvisioningState.Succeeded || !store.Definition.Enabled
            || store.Provisioning?.ExpectedConfigurationDigest != digest || store.Definition.Storage != profile.Storage
            || store.Uid == Guid.Empty || installation.Value == Guid.Empty)
            throw new StoreException("store_allocation_unavailable", "The exact Store allocation is unavailable.", 409);

        var (address, protector) = Locator(installation, store, profile, digest);
        using var system = scopes.PushSystem();
        var saved = await resources.GetExactAsync<LocatorMetadata>(address, ct);
        string? reference;
        try { reference = saved is null ? null : protector.Unprotect(saved.Value.Ciphertext); }
        catch (CryptographicException)
        { throw new StoreException("store_allocation_unavailable", "The previously adopted Store allocation is unavailable.", 409); }
        return new(installation.Value, address.ScopeRef.Value, store.Uid, digest, profile.Options, reference);
    }

    private (ScopedResourceAddress Address, IDataProtector Protector) Locator(InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, string digest)
    {
        var owner = store.ScopeRef!.Value;
        var address = new ScopedResourceAddress(owner, store.Namespace, LocatorKind, store.Uid.ToString("N"));
        var protector = protection.CreateProtector("Agentstration.Stores.Allocation.v1", installation.Value.ToString("N"),
            owner.Value, store.Uid.ToString("N"), profile.Storage.StorageUid.ToString("N"), profile.Storage.BindingDigest, digest);
        return (address, protector);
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
        var receipt = LocalStorageObjectProvider.MarkerPath(directory);
        var marker = LocalStorageObjectProvider.Marker(partition, digest);
        if (operation == AscStoreLifecycle.Inspect && !Directory.Exists(directory)) return StoreAllocationObservation.Missing;
        if (operation != AscStoreLifecycle.Inspect) _ = local.EnsureDirectoryFor(partition);
        await using var fence = await LocalStorageObjectProvider.LockAsync(directory, ct);
        var retired = LocalStorageObjectProvider.RetiredPath(directory);
        var tombstone = File.Exists(retired);
        if (tombstone && operation != AscStoreLifecycle.Delete) return StoreAllocationObservation.Missing;
        var hasReceipt = File.Exists(receipt);
        var inventory = LocalStorageObjectProvider.ContentPath(directory);
        var hasInventory = File.Exists(inventory);
        if (hasReceipt && !await LocalStorageObjectProvider.MatchesAsync(receipt, marker, ct)
            || tombstone && !await LocalStorageObjectProvider.MatchesAsync(retired, marker, ct)
            || hasInventory && !await LocalStorageObjectProvider.InventoryMatchesAsync(directory, marker, ct))
            return StoreAllocationObservation.Conflict;

        if (operation != AscStoreLifecycle.Delete)
        {
            if (hasReceipt) return hasInventory ? StoreAllocationObservation.Ready : StoreAllocationObservation.Missing;
            if (operation == AscStoreLifecycle.Inspect) return StoreAllocationObservation.Missing;
            if (!await LocalStorageObjectProvider.InitializeAsync(directory, marker, ct)) return StoreAllocationObservation.Conflict;
            await WriteMarkerAsync(receipt, marker, ct);
            return StoreAllocationObservation.Ready;
        }

        // A prior fenced delete may have removed the receipt. An orphaned inventory never authorizes its own removal.
        if (!hasReceipt && !tombstone && (hasInventory || Directory.EnumerateFiles(directory, "*.tmp").Any()))
            return StoreAllocationObservation.Conflict;
        if (!tombstone) await WriteMarkerAsync(retired, marker, ct);
        File.Delete(inventory);
        foreach (var abandoned in Directory.EnumerateFiles(directory, "*.tmp")
                     .Where(path => Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)))
            File.Delete(LocalStoragePaths.Checked(abandoned));
        File.Delete(receipt);
        return StoreAllocationObservation.Deleted;
    }

    private static async Task WriteMarkerAsync(string path, string digest, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(digest), ct);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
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
