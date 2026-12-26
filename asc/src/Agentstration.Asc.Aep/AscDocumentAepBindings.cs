using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Aep;

public interface IAscDocumentAepBindingFactory
{
    IReadOnlyList<AepStorageTypeContribution> Contributions { get; }
    ValueTask<AscDocumentBinding> CreateAsync(AepStorageBindingRequest request, ClaimsPrincipal caller, CancellationToken ct);
}

/// <summary>The existing protected configuration exchange, specialized for the independent document profile.</summary>
public sealed class AscDocumentAepBindings(IAscDocumentAepBindingFactory factory, IHttpContextAccessor http,
    Func<ClaimsPrincipal, bool> canConfigure, TimeProvider clock, AscStructuredIngestionLimits? ingestionLimits = null)
{
    private readonly AscStructuredIngestionLimits limits = ingestionLimits ?? new();
    private sealed record Lease(string Subject, DateTimeOffset Expires, string Revision, AscDocumentSelection Selection, AscDocumentBinding Binding);
    private readonly Dictionary<string, Lease> leases = new(StringComparer.Ordinal);
    private readonly object gate = new();
    internal int MaximumRequestBytes => limits.MaximumRequestBytes;
    public async Task<AepStorageBindingLease> ConfigureAsync(AepStorageBindingRequest request, ClaimsPrincipal caller, CancellationToken ct)
    {
        var subject = Subject(caller);
        AscValidation.Require(request.OperationSelection is null, "forbidden", "An operation selection requires an operation binding.");
        AscValidation.Require(canConfigure(caller), "forbidden", "The caller cannot configure document bindings.");
        var version = factory.Contributions.SingleOrDefault(c => c.Id == request.ContributionId)?.Versions.SingleOrDefault(v => v.Version == request.Version);
        AscValidation.Require(version?.Documents is not null && version.Asc?.Profile == AscDocuments.Profile
            && AepStorageProtocol.Digest(version) == request.Digest, "incompatible_provider", "The exact document contribution is unavailable.");
        var now = clock.GetUtcNow();
        var deadline = now.Add(limits.DocumentBindingLifetime);
        var expiresAt = request.ExpiresAt < deadline ? request.ExpiresAt : deadline;
        AscValidation.Require(expiresAt > now
            && request.AuthorizationRevision is { Length: 64 } && request.AuthorizationRevision.All(char.IsAsciiHexDigit)
            && (request.ModelBinding is null
                ? request.DocumentCollections is { ValueKind: JsonValueKind.Array } collections && collections.GetArrayLength() is > 0 and <= 32
                : request.DocumentCollections is null && request.DocumentSelection is not null)
            && request.Connection.Count <= 64 && JsonSerializer.SerializeToUtf8Bytes(request, AepProtocol.JsonOptions).Length <= limits.MaximumRequestBytes,
            "invalid_request", "The document binding exceeds its limits.");
        AscDocumentValidation.ValidateJson(JsonSerializer.SerializeToElement(request, AepProtocol.JsonOptions), limits);
        var requirements = version.Requirements.Select(r => new AepValueRequirement(AepStorageProtocol.ContributionKind,
            request.ContributionId, r.Id, r.Required, r.Type, r.Protection, r.Format)).ToArray();
        AscValidation.Require(AepBoundValueValidator.Validate(request.Connection, requirements, AepStorageProtocol.ContributionKind,
            request.ContributionId, requireAll: true).Count == 0, "invalid_request", "Invalid document connection requirements.");
        var store = AscValidation.Parse<AscStoreRef>(request.Store); AscValidation.Store(store);
        var rule = AscValidation.Parse<AscDocumentPolicy>(request.DatasetRule); AscDocumentValidation.Policy(rule, limits);
        var selection = request.DocumentSelection is { } fixedSelection ? AscValidation.Parse<AscDocumentSelection>(fixedSelection) : new(rule.Collection);
        AscStructuredEvidence.ValidateSelection(selection);
        AscModelBinding? model = null;
        if (request.ModelBinding is { } effective)
        {
            model = AscValidation.Parse<AscModelBinding>(effective);
            AscStructuredEvidence.ValidateBinding(model, selection, limits);
            var ingress = model.IngestionProfile;
            AscValidation.Require(version.Documents.Structured is { } capabilities && capabilities.Any(c =>
                    c.ModelFormat == model.Model.Format && c.ModelDialect == model.Model.Dialect
                    && (ingress is null || c.Ingestion == new AepStorageQueryProfile(ingress.Id, ingress.Version, ingress.Encoding))),
                "unsupported_capability", "The provider does not advertise the adopted model or exact ingestion profile.");
        }
        else AscValidation.Require(selection.Target is null, "invalid_model", "An adopted target needs protected model evidence.");
        var binding = await factory.CreateAsync(request, caller, ct);
        if (model is not null)
        {
            AscValidation.Require(binding.Provider is IAscStructuredMaterializer structured
                && structured.StructuredCapabilities is { Count: > 0 and <= 32 }
                && structured.StructuredCapabilities.All(capability => version.Documents.Structured!.Any(declared =>
                    declared.ModelFormat == capability.ModelFormat && declared.ModelDialect == capability.ModelDialect
                    && declared.Ingestion == new AepStorageQueryProfile(capability.Ingestion.Id, capability.Ingestion.Version, capability.Ingestion.Encoding)
                    && declared.Query == new AepStorageQueryProfile(capability.Query.Id, capability.Query.Version, capability.Query.Encoding)
                    && capability.SupportedConstructs.All(construct => declared.SupportedConstructs.Contains(construct, StringComparer.Ordinal)))),
                "incompatible_provider", "The running model capabilities differ from discovery.");
            binding = binding with { ModelBinding = model };
        }
        AscValidation.Require(binding.Store == store && AscDocumentValidation.IsNarrower(binding.Policy, rule),
            "invalid_policy", "The provider widened the requested target/policy.");
        AscValidation.Require(binding.Provider.ProviderId == version.Asc.ProviderId && binding.Provider.ProviderVersion == version.Asc.ProviderVersion
            && AepSchemaDigest.Compute(binding.Provider.ConfigurationSchema) == version.SchemaDigest,
            "incompatible_provider", "The provider changed immutable contribution evidence.");
        var declared = version.Documents;
        AscValidation.Require((!binding.Policy.Get || declared.Get) && (!binding.Policy.Put || declared.Put)
            && (!binding.Policy.Delete || declared.Delete) && (!binding.Policy.Query || declared.Query)
            && (!binding.Policy.Publish || declared.ImmutablePublications)
            && binding.Policy.QueryProfiles!.All(id => declared.QueryProfiles.Any(p => p.Id == id)),
            "invalid_policy", "The document binding exceeds its advertised operations.");
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (gate)
        {
            foreach (var key in leases.Where(v => v.Value.Expires <= clock.GetUtcNow()).Select(v => v.Key).ToArray()) leases.Remove(key);
            AscValidation.Require(leases.Count < limits.MaximumDocumentBindings, "capacity_exceeded", "Document binding capacity reached.");
            AscValidation.Require(selection.Collection == binding.Policy.Collection, "invalid_policy", "The selected publication target changed.");
            leases.Add(token, new(subject, expiresAt, request.AuthorizationRevision, selection, binding));
        }
        return new(token, expiresAt);
    }
    public ValueTask<AscDocumentBinding> ResolveAsync(RequestContext<CallToolRequestParams> request, AscStoreRef store,
        AscDocumentSelection selection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); var caller = request.User ?? throw new AscException("forbidden", "Authentication is required.");
        var subject = Subject(caller); var token = http.HttpContext?.Request.Headers[AepStorageProtocol.BindingHeader].ToString(); Lease? lease;
        lock (gate) leases.TryGetValue(token ?? "", out lease);
        AscValidation.Require(lease is not null && lease.Subject == subject && lease.Expires > clock.GetUtcNow()
            && lease.Binding.Store == store && lease.Selection == selection && lease.Binding.Policy.Collection == selection.Collection && canConfigure(caller),
            "forbidden", "The document configuration lease is unavailable or unauthorized.");
        var value = lease;
        return ValueTask.FromResult(value.Binding with
        {
            Authorize = async (call, cancellation) =>
            {
                AscValidation.Require(value.Expires > clock.GetUtcNow() && canConfigure(call.User!) && Subject(call.User!) == subject,
                    "forbidden", "The document caller is no longer authorized.");
                var grant = await value.Binding.Authorize(call, cancellation);
                AscValidation.Require(grant.Subject == subject && grant.Store == store, "forbidden", "The provider changed authenticated identity.");
                return grant with { Selection = selection, AuthorizationRevision = AscValidation.Digest(Encoding.UTF8.GetBytes(grant.AuthorizationRevision + ":" + value.Revision)) };
            }
        });
    }
    private static string Subject(ClaimsPrincipal caller)
    {
        var subject = caller.Identity?.IsAuthenticated == true ? caller.FindFirstValue(ClaimTypes.NameIdentifier) : null;
        AscValidation.Require(subject is { Length: > 0 and <= 128 }, "forbidden", "An authenticated transport subject is required.");
        return subject;
    }
}

public static class AscDocumentAepEndpoints
{
    public static IEndpointConventionBuilder MapAscDocumentAepBindings(this IEndpointRouteBuilder endpoints) => endpoints.MapPost(
        AepStorageProtocol.BindingPath, async (HttpContext http, AscDocumentAepBindings bindings, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                var request = await AscAepBindingEndpoints.ReadAsync(http.Request, ct, bindings.MaximumRequestBytes);
                return Results.Json(await bindings.ConfigureAsync(request, http.User, ct), AepProtocol.JsonOptions);
            }
            catch (AscException ex)
            {
                if (ex.Code == "forbidden")
                    return Results.Problem(statusCode: 403, title: "The protected document binding could not be established.",
                        extensions: new Dictionary<string, object?> { ["code"] = "forbidden" });
                if (!AscValidation.IsProviderDiagnostic(ex.ProviderFailure, ex.Code, ex.Message))
                    return Results.Problem(statusCode: 422, title: "The protected document binding could not be established.",
                        extensions: new Dictionary<string, object?> { ["code"] = "binding_refused" });
                var status = ex.ProviderFailure switch
                {
                    AscProviderFailureKind.Timeout => 504,
                    AscProviderFailureKind.Unavailable => 503,
                    _ => 422
                };
                return Results.Problem(statusCode: status, title: ex.Message,
                    extensions: new Dictionary<string, object?> { ["code"] = ex.Code, ["providerFailure"] = ex.ProviderFailure });
            }
        }).RequireAuthorization(AepAuthenticationDefaults.Policy);
}
