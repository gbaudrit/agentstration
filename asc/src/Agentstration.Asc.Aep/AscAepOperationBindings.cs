using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Aep;

/// <summary>Checks current caller, scope, exact target and operation without applying a provider effect.</summary>
public delegate ValueTask<bool> AscAepAuthorizeOperation(AepStorageBindingRequest request, ClaimsPrincipal caller,
    CancellationToken cancellationToken);

public sealed record AscAepAuthorizedOperation(AepStorageBindingRequest Request, AepStorageOperationBinding Mapping)
{
    public override string ToString() => "[REDACTED]";
}

/// <summary>Expiring operation-bound grants for the existing authenticated Storage configuration exchange.</summary>
public sealed class AscAepOperationBindings
{
    private readonly AepManifest manifest;
    private readonly AscAepAuthorizeOperation authorize;
    private readonly IHttpContextAccessor http;
    private readonly TimeProvider clock;
    private readonly Dictionary<string, Lease> leases = new(StringComparer.Ordinal);
    private readonly object gate = new();

    private sealed record Lease(string Subject, AscAepAuthorizedOperation Operation);

    public AscAepOperationBindings(AepManifest manifest, AscAepAuthorizeOperation authorize, IHttpContextAccessor http, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(authorize);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(clock);
        AscValidation.Require(AepStorageDescriptorValidator.Validate(manifest).Count == 0
            && AepStoreTypeDescriptorValidator.Validate(manifest).Count == 0,
            "invalid_policy", "Invalid Storage and Store type contributions.");
        foreach (var profile in (manifest.Contributions.StoreTypes ?? []).SelectMany(type => type.Versions)
                     .SelectMany(version => version.Profiles))
            AscValidation.Require(profile.Operations.All(operation =>
                AscSchemas.MatchesOperation(profile.Profile, operation.Operation, operation.Input.Schema, operation.Output.Schema)),
                "incompatible_schema", "An operation does not use its declared ASC executable schemas.");
        this.manifest = manifest;
        this.authorize = authorize;
        this.http = http;
        this.clock = clock;
    }

    public async Task<AepStorageBindingLease> ConfigureAsync(AepStorageBindingRequest request, ClaimsPrincipal caller,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var subject = Subject(caller);
        var selection = request.OperationSelection;
        AscValidation.Require(selection is not null && selection.Storage is { StorageUid: var uid, Generation: > 0 }
            && uid != Guid.Empty && Digest(selection.Storage.BindingDigest)
            && request.AuthorizationRevision is { Length: 64 } && request.AuthorizationRevision.All(char.IsAsciiHexDigit)
            && request.Connection is { Count: <= 64 }
            && request.Configuration.ValueKind == JsonValueKind.Object && request.Envelope.ValueKind == JsonValueKind.Object,
            "invalid_request", "Incomplete protected Storage operation selection.");
        AscValidation.RequestId(selection.Storage.OwningScope);
        AscValidation.Deadline(request.ExpiresAt, clock, TimeSpan.FromSeconds(30));
        var serialized = JsonSerializer.SerializeToElement(request, AepProtocol.JsonOptions);
        AscValidation.Require(serialized.GetRawText().Length <= 100_000, "limit_exceeded", "Protected operation selection exceeds its bounds.");
        AscDocumentValidation.ValidateJson(serialized);
        var storage = (manifest.Contributions.StorageTypes ?? []).SingleOrDefault(type => type.Id == request.ContributionId)?
            .Versions.SingleOrDefault(version => version.Version == request.Version);
        AscValidation.Require(storage is not null && !storage.Deprecated && AepStorageProtocol.Digest(storage) == request.Digest,
            "incompatible_provider", "The exact Storage contribution is unavailable.");
        AscValidation.Require(AepOptionSchemaValidator.Validate(request.Configuration, storage.ConfigurationSchema).Count == 0
            && AepOptionSchemaValidator.Validate(request.Envelope, storage.EnvelopeSchema).Count == 0,
            "invalid_configuration", "Protected Storage configuration is incompatible.");
        var requirements = storage.Requirements.Select(requirement => new AepValueRequirement(AepStorageProtocol.ContributionKind,
            request.ContributionId, requirement.Id, requirement.Required, requirement.Type, requirement.Protection, requirement.Format)).ToArray();
        AscValidation.Require(AepBoundValueValidator.Validate(request.Connection, requirements, AepStorageProtocol.ContributionKind,
            request.ContributionId, requireAll: true).Count == 0, "invalid_configuration", "Invalid protected Storage connection.");
        var mapping = ResolveMapping(request, selection);
        if (selection.Profile is null)
        {
            DocumentModel.ValidateSchema(mapping.Input.Schema);
            DocumentModel.ValidateSchema(mapping.Output.Schema);
        }
        AscValidation.Require(await authorize(request, caller, cancellationToken), "forbidden",
            "The authenticated caller cannot use this Storage operation and target.");

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (gate)
        {
            var now = clock.GetUtcNow();
            AscValidation.Require(request.ExpiresAt > now, "request_expired", "The binding expired before it could be issued.");
            foreach (var expired in leases.Where(entry => entry.Value.Operation.Request.ExpiresAt <= now).Select(entry => entry.Key).ToArray())
                leases.Remove(expired);
            AscValidation.Require(leases.Count < 128, "capacity_exceeded", "Protected Storage binding capacity has been reached.");
            leases.Add(TokenDigest(token), new(subject, new(request, mapping)));
        }
        return new(token, request.ExpiresAt);
    }

    public async ValueTask<AscAepAuthorizedOperation> ResolveAsync(ClaimsPrincipal caller, string token,
        string server, string tool, AepStorageOperationUse use, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var subject = Subject(caller);
        var key = TokenDigest(token);
        Lease? lease;
        lock (gate)
        {
            leases.TryGetValue(key, out lease);
            AscValidation.Require(lease is not null && lease.Subject == subject
                && lease.Operation.Request.ExpiresAt > clock.GetUtcNow()
                && lease.Operation.Request.OperationSelection!.Use == use
                && lease.Operation.Mapping.Mcp.Server == server && lease.Operation.Mapping.Mcp.Tool == tool,
                "forbidden", "The Storage grant is missing, expired or for a different operation.");
        }
        AscValidation.Require(await authorize(lease.Operation.Request, caller, cancellationToken),
            "forbidden", "The Storage operation is no longer authorized.");
        lock (gate)
            AscValidation.Require(leases.TryGetValue(key, out var current) && ReferenceEquals(current, lease)
                && lease.Operation.Request.ExpiresAt > clock.GetUtcNow(), "forbidden", "The Storage operation grant is no longer valid.");
        return lease.Operation;
    }

    public async ValueTask<AscStoreLifecycleBinding> ResolveLifecycleAsync(RequestContext<CallToolRequestParams> request,
        string server, CancellationToken cancellationToken)
    {
        var bound = await ResolveCallAsync(request, server, AepStorageOperationUse.StoreLifecycle, cancellationToken);
        var selection = bound.Request.OperationSelection!;
        var target = selection.Target!;
        return new(new(target.InstallationUid, target.OwningScope, target.StoreUid), selection.Operation,
            target.ConfigurationDigest, target.Options, bound.Request.AuthorizationRevision, bound.Request.ExpiresAt, target.Locator);
    }

    public ValueTask<AscAepAuthorizedOperation> ResolveCallAsync(RequestContext<CallToolRequestParams> request,
        string server, AepStorageOperationUse use, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = request.User ?? throw new AscException("forbidden", "An authenticated caller is required.");
        var token = http.HttpContext?.Request.Headers[AepStorageProtocol.BindingHeader].ToString();
        var tool = request.Params?.Name;
        AscValidation.Require(token is not null && tool is not null, "forbidden", "A protected Storage operation grant is required.");
        return ResolveAsync(caller, token, server, tool, use, cancellationToken);
    }

    public async ValueTask<AscAepAuthorizedOperation?> FindGrantedOperationAsync(ClaimsPrincipal caller, string server,
        CancellationToken ct)
    {
        var token = http.HttpContext?.Request.Headers[AepStorageProtocol.BindingHeader].ToString();
        if (string.IsNullOrEmpty(token)) return null;
        Lease? lease;
        lock (gate) leases.TryGetValue(TokenDigest(token), out lease);
        if (lease is null || lease.Operation.Mapping.Mcp.Server != server) return null;
        try
        {
            return await ResolveAsync(caller, token, server, lease.Operation.Mapping.Mcp.Tool,
                lease.Operation.Request.OperationSelection!.Use, ct);
        }
        catch (AscException ex) when (ex.Code == "forbidden") { return null; }
    }

    public void Revoke(ClaimsPrincipal caller, string token)
    {
        var subject = Subject(caller);
        var key = TokenDigest(token);
        lock (gate)
        {
            if (leases.TryGetValue(key, out var lease) && lease.Subject == subject)
                leases.Remove(key);
        }
    }

    private AepStorageOperationBinding ResolveMapping(AepStorageBindingRequest request, AepStorageOperationSelection selection)
    {
        AepStorageOperationBinding? mapping;
        if (selection.Use == AepStorageOperationUse.DirectStorage)
        {
            AscValidation.Require(selection.Target is null && selection.StoreType is null
                && selection.Profile is null && selection.ProfileVersion is null,
                "forbidden", "A direct Storage grant cannot address a managed Store.");
            mapping = manifest.Contributions.StorageTypes!.Single(type => type.Id == request.ContributionId).Versions
                .Single(version => version.Version == request.Version).NativeOperations?
                .SingleOrDefault(operation => operation.Operation == selection.Operation);
        }
        else
        {
            var target = selection.Target;
            var storeType = selection.StoreType;
            AscValidation.Require(selection.Use is AepStorageOperationUse.StoreUse or AepStorageOperationUse.StoreLifecycle
                && target is { InstallationUid: var installation, StoreUid: var store } && installation != Guid.Empty
                && store != Guid.Empty && store != selection.Storage.StorageUid && storeType is not null
                && (selection.Profile is null) == (selection.ProfileVersion is null),
                "forbidden", "A managed operation must select an exact Store and Store type.");
            AscValidation.RequestId(target.OwningScope);
            AscValidation.Require(target.ConfigurationDigest == AscStoreLifecycle.ConfigurationDigest(target.Options)
                && (target.Locator is null || target.Locator is { Length: > 0 and <= 4096 } && !target.Locator.Any(char.IsControl)),
                "invalid_configuration", "The protected Store configuration differs from the requested evidence.");
            var version = (manifest.Contributions.StoreTypes ?? []).SingleOrDefault(type => type.Id == storeType.Id)?
                .Versions.SingleOrDefault(version => version.Version == storeType.Version);
            AscValidation.Require(version is not null && !version.Deprecated && AepStoreTypeProtocol.Digest(version) == storeType.Digest
                && version.Supports(new(request.ContributionId, request.Version, request.Digest))
                && AepOptionSchemaValidator.Validate(target.Options, version.OptionSchema).Count == 0,
                "incompatible_provider", "The Store type or its Storage selection differs from the exact declared version.");
            AscValidation.Require((selection.Use == AepStorageOperationUse.StoreLifecycle) == (selection.Profile == AscStoreLifecycle.Profile),
                "forbidden", "Lifecycle and business operations require different authority.");
            mapping = selection.Profile is { } profile
                ? version.FindOperation(profile, selection.ProfileVersion!, selection.Operation)
                : version.NativeOperations.SingleOrDefault(operation => operation.Operation == selection.Operation);
        }
        AscValidation.Require(mapping is not null && mapping.Mcp.Server == selection.Server && mapping.Mcp.Tool == selection.Tool,
            "forbidden", "The protected operation does not match the declared MCP route.");
        return mapping;
    }

    private static bool Digest(string? value) => value is { Length: 71 }
        && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value[7..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string Subject(ClaimsPrincipal caller)
    {
        var value = caller.Identity?.IsAuthenticated == true ? caller.FindFirst(ClaimTypes.NameIdentifier)?.Value : null;
        AscValidation.Require(value is { Length: > 0 and <= 128 }, "forbidden", "An authenticated transport subject is required.");
        return value;
    }

    private static string TokenDigest(string token)
    {
        AscValidation.Require(token is { Length: 64 } && token.All(char.IsAsciiHexDigit), "forbidden", "Invalid Storage lease.");
        return AscValidation.Digest(Encoding.ASCII.GetBytes(token));
    }
}
