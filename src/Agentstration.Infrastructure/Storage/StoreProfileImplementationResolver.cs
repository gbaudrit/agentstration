using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StoreProfileImplementationResolver(IResourceStore resources, IRequestContextScopeFactory scopes,
    ISecretResolver secrets, AepMcpTransport transport) : IStoreProfileImplementationResolver
{
    private readonly RegistrationCredentialResolver registrationCredentials = new(secrets, scopes);
    private static readonly JsonElement EmptyOptions = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
    private static readonly StoreOperationRequirement[] LocalOperations =
    [
        new(AscStoreLifecycle.Ensure, AscStoreLifecycle.Profile, "1.0.0"),
        new(AscStoreLifecycle.Inspect, AscStoreLifecycle.Profile, "1.0.0"),
        new("describe", AscContract.Profile, "1.0.0"), new("list", AscContract.Profile, "1.0.0"),
        new("stat", AscContract.Profile, "1.0.0"), new("read_text", AscContract.Profile, "1.0.0"),
        new("read_blob", AscContract.Profile, "1.0.0"), new("write_text", AscContract.Profile, "1.0.0"),
        new("write_blob", AscContract.Profile, "1.0.0")
    ];

    internal static StoreTypeVersionReference Local { get; } =
        new("local-content", "1.0.0", StorageDigests.Schema(JsonSerializer.SerializeToElement(new { EmptyOptions, LocalOperations })));
    private static readonly StoreOperationRequirement[] RetirableOperations =
        [.. LocalOperations, new(AscStoreLifecycle.Delete, AscStoreLifecycle.Profile, "1.0.0")];
    internal static StoreTypeVersionReference RetirableLocal { get; } = new("local-content", "1.1.0",
        StorageDigests.Schema(JsonSerializer.SerializeToElement(new { EmptyOptions, RetirableOperations })));

    public async Task<IReadOnlyList<StoreProfileTypeOption>> ListAsync(ProtectedStorageContext storage, CancellationToken cancellationToken)
    {
        var (storageType, backend, manifest) = await DiscoverBackendAsync(storage, cancellationToken);
        if (backend.Contribution is not { } evidence)
        {
            if (!IsLocal(storageType)) return [];
            var policy = LocalPolicy(storage.Envelope, storage.Capabilities);
            return [new(RetirableLocal, "Local content Store 1.1", EmptyOptions, AvailableLocal(RetirableOperations, policy)),
                new(Local, "Local content Store 1.0", EmptyOptions, AvailableLocal(LocalOperations, policy))];
        }
        var compatible = new AepStorageTypePin(evidence.ContributionId, evidence.Version, evidence.Digest);
        return (manifest!.Contributions.StoreTypes ?? []).SelectMany(type => type.Versions
            .Where(version => !version.Deprecated && version.Supports(compatible))
            .Select(version => new StoreProfileTypeOption(new(type.Id, version.Version, AepStoreTypeProtocol.Digest(version)),
                type.DisplayName, version.OptionSchema, [.. version.NativeOperations.Select(operation => new StoreOperationRequirement(operation.Operation)),
                    .. version.Profiles.SelectMany(profile => profile.Operations.Select(operation =>
                        new StoreOperationRequirement(operation.Operation, profile.Profile, profile.Version)))]))).ToArray();
    }

    public async Task<StoreProfileImplementation> ValidateAsync(ProtectedStorageContext storage, StoreTypeVersionReference storeType,
        JsonElement options, IReadOnlyList<StoreOperationRequirement> operations, CancellationToken cancellationToken)
    {
        var (storageType, backend, manifest) = await DiscoverBackendAsync(storage, cancellationToken);
        if (backend.Contribution is not { } evidence)
        {
            var supported = storeType == RetirableLocal ? RetirableOperations : LocalOperations;
            if (!IsLocal(storageType) || storeType != Local && storeType != RetirableLocal
                || !SupportsLocal(operations, supported, LocalPolicy(storage.Envelope, storage.Capabilities)))
                throw new StoreException("store_profile_type_incompatible", "The requested Store type or operation is unavailable on this Storage.");
            ValidateOptions(EmptyOptions, options);
            return new(storage.Type, null, StorageDigests.Schema(EmptyOptions), operations.ToArray(),
                LocalDeletionGuarantee(operations));
        }

        var selected = manifest!.Contributions.StoreTypes?.SingleOrDefault(type => type.Id == storeType.ContributionId)?
            .Versions.SingleOrDefault(version => version.Version == storeType.Version);
        if (selected is null || selected.Deprecated || AepStoreTypeProtocol.Digest(selected) != storeType.Digest
            || !selected.Supports(new(evidence.ContributionId, evidence.Version, evidence.Digest)))
            throw new StoreException("store_profile_type_incompatible", "The selected Store type does not support the exact Storage type.");
        var deletionGuarantee = StoreDeletionGuarantee.None;
        foreach (var requirement in operations)
        {
            var mapping = requirement.Profile is { } profile
                ? selected.FindOperation(profile, requirement.ProfileVersion!, requirement.Operation)
                : selected.NativeOperations.SingleOrDefault(operation => operation.Operation == requirement.Operation);
            if (mapping is null || requirement.Profile is { } asc
                && !AscSchemas.MatchesOperation(asc, mapping.Operation, mapping.Input.Schema, mapping.Output.Schema))
                throw new StoreException("store_profile_operation_unavailable", "The exact Store operation is unavailable.");
            deletionGuarantee = mapping.DeletionGuarantee switch
            {
                AepStoreDeletionGuarantee.ActiveData => StoreDeletionGuarantee.ActiveData,
                AepStoreDeletionGuarantee.Logical when deletionGuarantee == StoreDeletionGuarantee.None => StoreDeletionGuarantee.Logical,
                _ => deletionGuarantee
            };
        }
        ValidateOptions(selected.OptionSchema, options);
        return new(storage.Type, evidence, selected.OptionSchemaDigest, operations.ToArray(), deletionGuarantee);
    }

    private static StorageContentPolicy LocalPolicy(JsonElement envelope, StorageCapabilities? capabilities = null)
    {
        var policy = envelope.ValueKind == JsonValueKind.Undefined ? new StorageContentPolicy()
            : envelope.Deserialize<StorageContentPolicy>(JsonSerializerOptions.Web)
                ?? throw new StoreException("store_profile_type_incompatible", "A valid local Storage envelope is required.");
        return capabilities is null ? policy : policy with
        {
            List = capabilities.List && policy.List,
            Stat = capabilities.Stat && policy.Stat,
            Read = capabilities.Read && policy.Read,
            Write = capabilities.Write && policy.Write
        };
    }

    private static StoreOperationRequirement[] AvailableLocal(StoreOperationRequirement[] supported, StorageContentPolicy policy) =>
        supported.Where(item => item.Operation switch
        {
            "list" => policy.List,
            "stat" => policy.Stat,
            "read_text" => policy.List && policy.Read,
            "read_blob" => policy.Read,
            "write_blob" or "write_text" => policy.Write,
            _ => true
        }).ToArray();

    private static bool SupportsLocal(IReadOnlyList<StoreOperationRequirement> operations, StoreOperationRequirement[] supported,
        StorageContentPolicy policy) =>
        operations.Any(item => item is { Profile: AscStoreLifecycle.Profile, Operation: AscStoreLifecycle.Ensure })
        && operations.All(AvailableLocal(supported, policy).Contains);

    internal static StoreDeletionGuarantee LocalDeletionGuarantee(IReadOnlyList<StoreOperationRequirement> operations) =>
        operations.Any(operation => operation.Profile == AscStoreLifecycle.Profile && operation.Operation == AscStoreLifecycle.Delete)
            ? StoreDeletionGuarantee.ActiveData : StoreDeletionGuarantee.None;

    internal static IReadOnlyList<StoreOperationRequirement> PlannedLocalOperations(string type, string version, JsonElement envelope)
    {
        var supported = (type, version) switch
        {
            var value when value == (Local.ContributionId, Local.Version) => LocalOperations,
            var value when value == (RetirableLocal.ContributionId, RetirableLocal.Version) => RetirableOperations,
            _ => throw new StoreException("store_profile_type_incompatible", "The planned local Store type is unavailable.")
        };
        return AvailableLocal(supported, LocalPolicy(envelope));
    }

    internal static void ValidatePlannedLocal(string storeType, string version, JsonElement options,
        IReadOnlyList<StoreOperationRequirement> operations, StoreDeletionGuarantee minimum, JsonElement envelope)
    {
        var supported = version == RetirableLocal.Version ? RetirableOperations : LocalOperations;
        if (storeType != Local.ContributionId || version != Local.Version && version != RetirableLocal.Version
            || operations.Count > 64 || operations.Distinct().Count() != operations.Count
            || !SupportsLocal(operations, supported, LocalPolicy(envelope))
            || !Enum.IsDefined(minimum) || minimum > LocalDeletionGuarantee(operations))
            throw new StoreException("store_profile_type_incompatible", "The planned local Store profile does not satisfy its declared capabilities.");
        ValidateOptions(EmptyOptions, options);
    }

    private static bool IsLocal(StorageTypeResource type) =>
        type.Governance.ManagedBy is { Kind: ResourceManagementAuthorityKind.Core, Reference: "storage.local" };

    internal async Task<(StorageTypeResource StorageType, StorageTypeVersionDescriptor Version, AepManifest? Manifest)> DiscoverBackendAsync(
        ProtectedStorageContext storage, CancellationToken ct)
    {
        var typeRef = storage.Type.Type;
        var storageType = (await resources.GetExactAsync<StorageTypeResource>(
            new(typeRef.ScopeRef!.Value, typeRef.Namespace ?? ResourceNamespace.Default, StorageResourceKinds.StorageType, typeRef.Name), ct))?.Value;
        var backend = storageType?.Definition.Versions.SingleOrDefault(version => version.Version == storage.Type.Version);
        if (storageType is null || storageType.Uid != storage.Type.TypeUid || backend is null || backend.Deprecated
            || backend.ContractDigest != storage.Type.ContractDigest)
            throw new StoreException("store_profile_storage_stale", "The exact Storage type is unavailable.", 409);
        if (backend.Contribution is not { } evidence) return (storageType, backend, null);
        ExtensionRegistrationResource? registration;
        using (scopes.PushSystem())
            registration = (await resources.GetExactAsync<ExtensionRegistrationResource>(evidence.Provider, ct))?.Value;
        if (registration is null || registration.Uid != evidence.ProviderUid || registration.Generation != evidence.ProviderGeneration
            || !registration.Definition.Enabled || registration.Definition.ExpectedExtensionId != storageType.Governance.Origin.Reference)
            throw new StoreException("store_profile_provider_stale", "The exact Store extension registration is unavailable.", 409);
        var extension = new ResolvedAepExtension(registration, AepExtensionCredentials.Create(registration, registrationCredentials));
        var manifest = await transport.DiscoverAsync(extension, registration.Definition.ExpectedExtensionId, ct);
        var declared = manifest.Contributions.StorageTypes?.SingleOrDefault(type => type.Id == evidence.ContributionId)?
            .Versions.SingleOrDefault(version => version.Version == evidence.Version);
        if (declared is null || AepStorageProtocol.Digest(declared) != evidence.Digest)
            throw new StoreException("store_profile_storage_stale", "The authenticated Storage type does not match the selected version.", 409);
        return (storageType, backend, manifest);
    }

    private sealed class RegistrationCredentialResolver(ISecretResolver secrets, IRequestContextScopeFactory scopes) : ISecretResolver
    {
        public async Task<ResolvedSecret?> ResolveAsync(SecretReference reference, SecretResolutionContext registration,
            CancellationToken cancellationToken = default)
        {
            // The registration is verified before this lookup. Its private credential still
            // uses the native resolver's authorization for the exact registration consumer.
            using var system = scopes.PushSystem();
            return await secrets.ResolveAsync(reference, registration, cancellationToken);
        }
    }

    private static void ValidateOptions(JsonElement schema, JsonElement options)
    {
        try { DocumentModel.Validate(schema, options); }
        catch (AscException)
        {
            throw new StoreException("store_profile_options_invalid", "The provider options do not satisfy the selected Store type schema.");
        }
    }
}
