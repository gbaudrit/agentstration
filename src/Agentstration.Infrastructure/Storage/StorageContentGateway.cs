using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Client;
using Agentstration.Asc.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools.Mcp;
using Microsoft.AspNetCore.DataProtection;

namespace Agentstration.Infrastructure.Storage;

public sealed class StorageContentGateway(
    IStorageResolver resolver, IResourceStore resources, ICurrentRequestContext current,
    IAuthorizationService authorization,
    LocalStorageObjectProvider local, StorageAscRemoteAdapter remote, IDataProtectionProvider protection,
    TimeProvider clock, StorageContentOptions? options = null, StoreBindingService? storeBindings = null,
    StoreRetirementService? retirement = null) : IStorageContentGateway
{
    private readonly StorageContentOptions limits = options ?? new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IDataProtector protector = protection.CreateProtector("Agentstration.Storage.Content.v1");
    private sealed record Reference(string Kind, string Authority, string Key, string? Version, DateTimeOffset Expires, string? Query);

    public Task<bool> RetireAsync(StorageContentRequest target, StorageObject exact, CancellationToken cancellationToken = default) =>
        ExecuteAsync(target, async (context, policy, type, objects, token) =>
        {
            if (!IsLocal(type)) return await remote.RetireAsync(context, target, type, policy, exact, token);
            AscValidation.Require(policy.Policy.CanRead && policy.Policy.CanWrite, "forbidden", "Retirement requires read and write authorization.");
            await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.RunsExecute, token);
            return await objects.RetireAsync(context.Reference, policy, exact, token);
        }, cancellationToken);

    public async Task ValidateAsync(StorageContentRequest target, CancellationToken cancellationToken = default) =>
        _ = await ExecuteAsync(target, (_, policy, _, _, _) =>
        {
            AscValidation.Require((!target.Policy.List || policy.Policy.CanList)
                && (!target.Policy.Stat || policy.Policy.CanStat) && (!target.Policy.Read || policy.Policy.CanRead)
                && (!target.Policy.Write || policy.Policy.CanWrite), "forbidden", "The dataset rule requests unavailable Storage operations.");
            return Task.FromResult(true);
        }, cancellationToken, false);

    public async Task<StorageObjectPage> ListAsync(StorageContentRequest target, string prefix, int limit,
        string? cursor = null, CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(target, async (context, policy, type, objects, token) =>
        {
            if (target.ManagedStore is not null && prefix is "") prefix = policy.Policy.Prefix;
            AscValidation.Prefix(prefix);
            AscValidation.Require(policy.Policy.CanList && prefix.StartsWith(policy.Policy.Prefix, StringComparison.Ordinal),
                "forbidden", "List is not authorized.");
            AscValidation.Require(limit > 0 && limit <= policy.Policy.MaxPageSize, "limit_exceeded", "Invalid page size.");
            if (!IsLocal(type)) return await remote.ListAsync(context, target, type, policy, prefix, limit, cursor, token);
            var query = AscValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(new { prefix, limit }, Json));
            var after = cursor is null ? null : Open(cursor, "cursor", policy, query).Key;
            var page = await objects.ListAsync(context.Reference, policy, prefix, after, limit, token);
            return new StorageObjectPage(page.Objects.Select(item => Public(item, policy)).ToArray(),
                page.NextKey is null ? null : Seal("cursor", policy, page.NextKey, null, query));
        }, cancellationToken);
    }

    public async Task<StorageObject> StatAsync(StorageContentRequest target, string reference,
        CancellationToken cancellationToken = default) => await ExecuteAsync(target, async (context, policy, type, objects, token) =>
    {
        AscValidation.Require(policy.Policy.CanStat, "forbidden", "Stat is not authorized.");
        if (!IsLocal(type)) return await remote.StatAsync(context, target, type, policy, reference, token);
        var item = Open(reference, "object", policy);
        return Public(await objects.StatAsync(context.Reference, policy, item.Key, item.Version!, token), policy);
    }, cancellationToken);

    public async Task<StorageObjectContent> ReadAsync(StorageContentRequest target, string reference, long offset,
        int maximumBytes, CancellationToken cancellationToken = default) => await ExecuteAsync(target, async (context, policy, type, objects, token) =>
    {
        AscValidation.Require(policy.Policy.CanRead, "forbidden", "Read is not authorized.");
        AscValidation.Require(offset >= 0 && maximumBytes > 0 && maximumBytes <= policy.Policy.MaxReadBytes,
            "limit_exceeded", "Invalid read range.");
        if (!IsLocal(type)) return await remote.ReadAsync(context, target, type, policy, reference, offset, maximumBytes, token);
        var referenceValue = Open(reference, "object", policy);
        var content = await objects.ReadAsync(context.Reference, policy, referenceValue.Key, referenceValue.Version!, offset, maximumBytes, token);
        return new StorageObjectContent(Public(content.Item, policy), offset, Convert.ToBase64String(content.Content), content.EndOfObject);
    }, cancellationToken);

    public async Task<StorageObject> WriteAsync(StorageContentRequest target, StorageWrite request,
        CancellationToken cancellationToken = default) => await ExecuteAsync(target, async (context, policy, type, objects, token) =>
    {
        AscValidation.Require(policy.Policy.CanWrite, "forbidden", "Write is not authorized.");
        AscValidation.RequestId(request.RequestId);
        AscValidation.DemandKey(policy, request.Key);
        AscValidation.Deadline(request.NotAfter, clock);
        if (request.ExpectedVersion is not null) AscValidation.RequestId(request.ExpectedVersion);
        var bytes = AscValidation.Content(request.ContentBase64, policy.Policy.MaxWriteBytes);
        if (!IsLocal(type)) return await remote.WriteAsync(context, target, type, policy, request, token);
        return Public(await objects.WriteAsync(context.Reference, policy,
            new(request.RequestId, request.NotAfter, request.Key, bytes, request.ExpectedVersion), token), policy);
    }, cancellationToken);

    private async Task<T> ExecuteAsync<T>(StorageContentRequest target,
        Func<ProtectedStorageContext, AscAccessContext, StorageTypeResource, LocalStorageObjectProvider, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        bool requireExecution = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var context = await resolver.ResolveAsync(target.Storage, target.Consumer, deadline.Token);
            if (requireExecution && current.AccessMode != ControlPlaneAccessMode.System)
            {
                RequestContext execution;
                try { execution = current.Current; }
                catch (InvalidOperationException)
                { throw new StorageException("storage_execution_context_required", "Content operations require a trusted execution Workspace.", 403); }
                await authorization.EnsurePermissionAsync(execution, AuthorizationPermissions.RunsExecute, deadline.Token);
            }
            var reference = context.Type.Type;
            var type = (await resources.GetExactAsync<StorageTypeResource>(new(reference.ScopeRef!.Value,
                reference.Namespace ?? ResourceNamespace.Default, StorageResourceKinds.StorageType, reference.Name), deadline.Token))?.Value
                ?? throw new AscException("provider_unavailable", "The exact implementation is unavailable.");
            var provider = local;
            var policy = Effective(context, target.Policy, IsLocal(type), target.ManagedStore is not null);
            if (target.ManagedStore is { } managed)
            {
                if (!IsLocal(type) || storeBindings is null)
                    throw new AscException("unsupported_capability", "This Store has no managed content binding.");
                var (installation, storeResource, profile) = await storeBindings.ResolveContentAsync(managed, target.Consumer, deadline.Token);
                AscValidation.Require(storeResource.Definition.Storage == target.Storage, "forbidden", "The Store uses a different exact Storage.");
                var operations = profile.Implementation.Operations.Where(item => item.Profile == AscContract.Profile)
                    .Select(item => item.Operation).ToHashSet(StringComparer.Ordinal);
                policy = policy with
                {
                    CanList = policy.CanList && operations.Contains("list"),
                    CanStat = policy.CanStat && operations.Contains("stat"),
                    CanRead = policy.CanRead && operations.Contains("read_blob"),
                    CanWrite = policy.CanWrite && operations.Contains("write_blob")
                };
                var partition = StoreAllocationAdapter.LocalPartition(installation, storeResource.Uid, context.Reference);
                var digest = AscStoreLifecycle.ConfigurationDigest(profile.Options);
                AscValidation.Require(storeResource.Provisioning?.ExpectedConfigurationDigest == digest,
                    "forbidden", "The Store allocation configuration differs from its profile.");
                provider = local.BindAllocation(partition, digest);
                context = new(partition,
                    context.Type, context.ConnectedService, context.ConnectedServiceType, context.Configuration, context.Envelope,
                    context.Bindings, context.Capabilities, context.Limits, context.Documents);
            }
            var subject = current.ActorPrincipalId?.ToString("N")
                ?? (current.AccessMode == ControlPlaneAccessMode.System ? "system" : throw new AscException("forbidden", "An authenticated caller is required."));
            var store = new AscStoreRef(context.Reference.StorageUid.ToString("N"),
                context.Type.TypeUid.ToString("N"), context.Reference.BindingDigest);
            var authorizationRevision = AscValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(new
            { target.Consumer.ConsumerScopeRef, context.Reference.Generation, policy }, Json));
            var access = new AscAccessContext(store, subject, authorizationRevision, policy);
            // The bound read Tool already holds a short-lived operation lease verified by ResolveContentAsync.
            if (target.ManagedStore is not { OperationLeaseUid: null } selected || retirement is null)
                return await operation(context, access, type, provider, deadline.Token);
            var borrowed = new BorrowedStoreReference(selected.Address, selected.Uid);
            var lease = new StoreUseLease(Guid.NewGuid(), clock.GetUtcNow().AddMinutes(1));
            await retirement.AcquireUseAsync(borrowed, target.Consumer.ConsumerScopeRef, lease, deadline.Token);
            try
            {
                return await operation(context, access, type, provider, deadline.Token);
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2), clock);
                try { await retirement.ReleaseUseAsync(borrowed, lease.GrantUid, release.Token); }
                catch (Exception exception) when (exception is ResourceConcurrencyException or OperationCanceledException)
                { /* The persisted short-lived grant expires if release loses a race or times out. */ }
            }
        }
        catch (AscException exception)
        {
            // Do not forward provider exception messages, paths, payloads or credentials.
            throw new StorageException("storage_content_" + SafeCode(exception.Code), "The Storage content operation was refused or could not complete.",
                exception.Code == "forbidden" ? 403 : exception.Code is "conflict" or "idempotency_conflict" ? 409 : 422);
        }
        catch (StoreException exception)
        {
            throw new StorageException(exception.Code, exception.Message, exception.Status);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or HttpRequestException)
        { throw new StorageException("storage_content_unavailable", "The Storage content operation could not complete.", 503); }
        catch (Exception exception) when (exception is AepProtocolException or SecretResolutionException or SecretCapabilityException
            or ParameterAccessDeniedException or ToolResolutionException or ModelContextProtocol.McpException)
        { throw new StorageException("storage_content_binding_unavailable", "The exact provider or connection binding is unavailable.", 409); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new StorageException("storage_content_timeout", "The operation timed out. Retry a write only with its unchanged original request identity and arguments.", 504); }
    }

    private static bool IsLocal(StorageTypeResource type) => type.Governance.ManagedBy?.Reference == "storage.local"
        && type.Governance.ManagedBy.Kind == ResourceManagementAuthorityKind.Core;

    private AscAccessPolicy Effective(ProtectedStorageContext context, StorageContentPolicy requested, bool local, bool managed)
    {
        ArgumentNullException.ThrowIfNull(requested);
        // Local envelopes have this schema. Remote envelopes remain provider-defined and opaque.
        var declared = local
            ? context.Envelope.Deserialize<StorageContentPolicy>(Json) ?? throw new AscException("invalid_policy", "A Storage envelope is required.")
            : limits.DefaultPolicy(write: true);
        // An omitted managed filter starts at the authorized Storage root. Explicit filters still have to narrow it.
        if (managed && requested.Prefix is "") requested = requested with { Prefix = declared.Prefix };
        var requestedPolicy = Map(requested);
        var envelope = Map(declared);
        StorageContentValidation.Policy(requestedPolicy);
        StorageContentValidation.Policy(envelope);
        AscValidation.Require(requested.Prefix.StartsWith(declared.Prefix, StringComparison.Ordinal), "forbidden", "The dataset rule widens the Storage envelope.");
        var policy = new AscAccessPolicy(context.Capabilities.List && envelope.CanList && requested.List,
            context.Capabilities.Stat && envelope.CanStat && requested.Stat,
            context.Capabilities.Read && envelope.CanRead && requested.Read,
            context.Capabilities.Write && envelope.CanWrite && requested.Write,
            requested.Prefix, Math.Min(limits.MaximumReadBytes, Math.Min(context.Limits.MaximumReadBytes, Math.Min(envelope.MaxReadBytes, requested.MaximumReadBytes))),
            Math.Min(Math.Min(limits.MaximumWriteBytes, limits.MaximumObjectBytes), Math.Min(context.Limits.MaximumWriteBytes, Math.Min(envelope.MaxWriteBytes, requested.MaximumWriteBytes))),
            Math.Min(limits.MaximumPageSize, Math.Min(context.Limits.MaximumPageSize, Math.Min(envelope.MaxPageSize, requested.MaximumPageSize))),
            Maximum(envelope.KeyFrom, requested.KeyFrom), Minimum(envelope.KeyBefore, requested.KeyBefore));
        StorageContentValidation.Policy(policy);
        return policy;
    }

    private static AscAccessPolicy Map(StorageContentPolicy policy) => new(policy.List, policy.Stat, policy.Read, policy.Write,
        policy.Prefix, policy.MaximumReadBytes, policy.MaximumWriteBytes, policy.MaximumPageSize, policy.KeyFrom, policy.KeyBefore);
    private static string? Maximum(string? a, string? b) => a is null ? b : b is null ? a : string.CompareOrdinal(a, b) >= 0 ? a : b;
    private static string? Minimum(string? a, string? b) => a is null ? b : b is null ? a : string.CompareOrdinal(a, b) <= 0 ? a : b;
    private static string SafeCode(string code) => code.Length <= 64 && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? code : "provider_failure";
    private StorageObject Public(AscProviderObject item, AscAccessContext context) =>
        new(item.Key, item.Version, item.Length, item.Sha256, Seal("object", context, item.Key, item.Version, null));
    private string Seal(string kind, AscAccessContext context, string key, string? version, string? query) => protector.Protect(
        JsonSerializer.Serialize(new Reference(kind, Authority(context), key, version, clock.GetUtcNow().AddMinutes(15), query), Json));
    private Reference Open(string token, string kind, AscAccessContext context, string? query = null)
    {
        AscValidation.Require(token is { Length: > 0 and <= 8192 }, "invalid_reference", "Invalid content reference.");
        try
        {
            var value = JsonSerializer.Deserialize<Reference>(protector.Unprotect(token), Json)!;
            AscValidation.Require(value.Kind == kind && value.Authority == Authority(context) && value.Expires > clock.GetUtcNow()
                && value.Query == query && (kind != "object" || value.Version is not null), "invalid_reference", "Content reference scope or lifetime differs.");
            AscValidation.DemandKey(context, value.Key);
            return value;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or NullReferenceException)
        { throw new AscException("invalid_reference", "Invalid content reference."); }
    }
    private static string Authority(AscAccessContext context) => AscValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(context, Json));
}
