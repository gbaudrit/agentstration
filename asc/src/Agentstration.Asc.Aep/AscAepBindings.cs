using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Aep;

/// <summary>Provider-owned interpretation of opaque configuration and envelope. Must authorize physical execution independently.</summary>
public interface IAscAepBindingFactory
{
    IReadOnlyList<AepStorageTypeContribution> Contributions { get; }
    ValueTask<AscStoreBinding> CreateAsync(AepStorageBindingRequest request, ClaimsPrincipal authenticatedCaller,
        CancellationToken cancellationToken);
}

/// <summary>Short-lived bounded configuration leases. Content Tool arguments cannot configure or replace bindings.</summary>
public sealed class AscAepBindings(IAscAepBindingFactory factory, IHttpContextAccessor http,
    Func<ClaimsPrincipal, bool> canConfigure, TimeProvider clock)
{
    private sealed record Lease(string Subject, DateTimeOffset ExpiresAt, AscStoreBinding Binding, string ContextRevision);
    private readonly Dictionary<string, Lease> leases = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public async Task<AepStorageBindingLease> ConfigureAsync(AepStorageBindingRequest request, ClaimsPrincipal caller,
        CancellationToken cancellationToken)
    {
        var subject = Subject(caller);
        AscValidation.Require(request.OperationSelection is null, "forbidden", "An operation selection requires an operation binding.");
        AscValidation.Require(canConfigure(caller), "forbidden", "The authenticated caller cannot configure logical bindings.");
        var version = factory.Contributions.SingleOrDefault(c => c.Id == request.ContributionId)?.Versions
            .SingleOrDefault(v => v.Version == request.Version);
        var mapping = version?.Asc;
        AscValidation.Require(mapping is { Profile: AscContract.Profile } && version is not null
            && AepStorageProtocol.Digest(version) == request.Digest,
            "incompatible_provider", "The requested implementation is not available.");
        AscValidation.Require(request.ExpiresAt > clock.GetUtcNow() && request.ExpiresAt <= clock.GetUtcNow().AddSeconds(30)
            && request.AuthorizationRevision is { Length: 64 } && request.AuthorizationRevision.All(char.IsAsciiHexDigit)
            && request.Store.ValueKind == JsonValueKind.Object && request.Store.GetRawText().Length <= 4096
            && request.Configuration.ValueKind == JsonValueKind.Object && request.Configuration.GetRawText().Length <= 16384
            && request.Envelope.ValueKind == JsonValueKind.Object && request.Envelope.GetRawText().Length <= 16384
            && request.DatasetRule.ValueKind == JsonValueKind.Object && request.DatasetRule.GetRawText().Length <= 16384
            && request.Connection is { Count: <= 64 }, "invalid_request", "The protected binding is invalid or exceeds its limits.");
        ValidateDocument(request.Configuration);
        ValidateDocument(request.Envelope);
        ValidateDocument(request.DatasetRule);
        ValidateDocument(request.Store);
        var requirements = version.Requirements.Select(r => new AepValueRequirement(AepStorageProtocol.ContributionKind, request.ContributionId,
            r.Id, r.Required, r.Type, r.Protection, r.Format)).ToArray();
        AscValidation.Require(AepBoundValueValidator.Validate(request.Connection, requirements, AepStorageProtocol.ContributionKind,
            request.ContributionId, requireAll: true).Count == 0, "invalid_request", "The protected connection requirements are invalid.");
        var store = AscValidation.Parse<AscStoreRef>(request.Store);
        AscValidation.Store(store);
        var rule = AscValidation.Parse<AscAccessPolicy>(request.DatasetRule);
        AscValidation.Policy(rule);
        var binding = await factory.CreateAsync(request, caller, cancellationToken);
        AscValidation.Require(binding.Store == store, "invalid_policy", "The provider changed the logical target.");
        AscValidation.Policy(binding.Policy);
        AscValidation.Require(binding.Provider.ProviderId == mapping.ProviderId
            && binding.Provider.ProviderVersion == mapping.ProviderVersion
            && AepSchemaDigest.Compute(binding.Provider.ConfigurationSchema) == version.SchemaDigest,
            "incompatible_provider", "The provider identity or schema differs from its immutable contribution.");
        AscValidation.Require((!binding.Policy.CanList || version.Capabilities.List)
            && (!binding.Policy.CanStat || version.Capabilities.Stat)
            && (!binding.Policy.CanRead || version.Capabilities.Read)
            && (!binding.Policy.CanWrite || version.Capabilities.Write)
            && binding.Policy.MaxPageSize <= version.Limits.MaximumPageSize
            && binding.Policy.MaxReadBytes <= version.Limits.MaximumReadBytes
            && binding.Policy.MaxWriteBytes <= version.Limits.MaximumWriteBytes,
            "invalid_policy", "The binding exceeds the implementation's declared capabilities or limits.");
        // The factory validates/intersects its opaque envelope with the dataset rule.
        AscValidation.Require(AscValidation.IsNarrower(binding.Policy, rule), "invalid_policy", "The provider widened the requested restrictions.");
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (gate)
        {
            foreach (var expired in leases.Where(pair => pair.Value.ExpiresAt <= clock.GetUtcNow()).Select(pair => pair.Key).ToArray())
                leases.Remove(expired);
            AscValidation.Require(leases.Count < 128, "capacity_exceeded", "The configured binding capacity has been reached.");
            leases.Add(token, new(subject, request.ExpiresAt, binding, request.AuthorizationRevision));
        }
        return new(token, request.ExpiresAt);
    }

    public ValueTask<AscStoreBinding> ResolveAsync(RequestContext<CallToolRequestParams> request, AscStoreRef store,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var caller = request.User ?? throw new AscException("forbidden", "An authenticated caller is required.");
        var subject = Subject(caller);
        var token = http.HttpContext?.Request.Headers[AepStorageProtocol.BindingHeader].ToString();
        Lease? lease = null;
        lock (gate)
        {
            AscValidation.Require(token is { Length: 64 } && leases.TryGetValue(token, out lease!)
                && lease.ExpiresAt > clock.GetUtcNow() && lease.Subject == subject && lease.Binding.Store == store,
                "forbidden", "The configured logical binding is missing, expired or inaccessible.");
        }
        var original = lease!.Binding;
        return ValueTask.FromResult(original with
        {
            Authorize = async (call, ct) =>
            {
                AscValidation.Require(Subject(call.User!) == subject && clock.GetUtcNow() < lease.ExpiresAt && canConfigure(call.User!),
                    "forbidden", "The authenticated caller's binding is no longer authorized.");
                // The provider independently authorizes the actual transport identity on EVERY operation.
                var grant = await original.Authorize(call, ct);
                AscValidation.Require(grant.Subject == subject, "forbidden", "The provider must authorize its actual authenticated caller.");
                return grant with
                {
                    AuthorizationRevision = AscValidation.Digest(System.Text.Encoding.UTF8.GetBytes(
                    grant.AuthorizationRevision + ":" + lease.ContextRevision))
                };
            }
        });
    }

    private static string Subject(ClaimsPrincipal caller)
    {
        var value = caller?.Identity?.IsAuthenticated == true ? caller.FindFirst(ClaimTypes.NameIdentifier)?.Value : null;
        AscValidation.Require(value is { Length: > 0 and <= 128 }, "forbidden", "An authenticated transport subject is required.");
        return value;
    }

    private static void ValidateDocument(JsonElement value, int depth = 0)
    {
        AscValidation.Require(depth <= 16, "invalid_request", "The protected binding exceeds the nesting limit.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                AscValidation.Require(names.Add(property.Name), "invalid_request", "Duplicate configuration keys are not supported.");
                ValidateDocument(property.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) ValidateDocument(item, depth + 1);
    }


}

public static class AscAepBindingEndpoints
{
    public static IEndpointConventionBuilder MapAscAepBindings(this IEndpointRouteBuilder endpoints) => endpoints.MapMethods(
        AepStorageProtocol.BindingPath, [HttpMethods.Post, HttpMethods.Delete], async (HttpContext http,
            CancellationToken cancellationToken) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                var operations = http.RequestServices.GetService<AscAepOperationBindings>();
                if (HttpMethods.IsDelete(http.Request.Method))
                {
                    if (operations is null) return Results.NotFound();
                    operations.Revoke(http.User, http.Request.Headers[AepStorageProtocol.BindingHeader].ToString());
                    return Results.NoContent();
                }
                var request = await ReadAsync(http.Request, cancellationToken);
                var lease = request.OperationSelection is null
                    ? await http.RequestServices.GetRequiredService<AscAepBindings>().ConfigureAsync(request, http.User, cancellationToken)
                    : await (operations ?? throw new AscException("forbidden", "Protected operation binding is unavailable."))
                        .ConfigureAsync(request, http.User, cancellationToken);
                return Results.Json(lease, AepProtocol.JsonOptions);
            }
            catch (AscException exception)
            {
                return Results.Problem(statusCode: exception.Code switch
                { "forbidden" => 403, "limit_exceeded" => 413, "invalid_request" => 400, _ => 422 },
                    title: "The protected Storage binding was refused.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return Results.Problem(statusCode: 408, title: "The protected Storage binding timed out."); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException)
            { return Results.Problem(statusCode: 503, title: "The protected Storage binding is unavailable."); }
        }).RequireAuthorization(AepAuthenticationDefaults.Policy);

    internal static async Task<AepStorageBindingRequest> ReadAsync(HttpRequest request, CancellationToken cancellationToken, int maximumBytes = 100_000)
    {
        AscValidation.Require(request.ContentLength is not { } length || length <= maximumBytes, "limit_exceeded", "The binding payload exceeds its bound.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var buffer = new byte[maximumBytes + 1];
        try
        {
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await request.Body.ReadAsync(buffer.AsMemory(count), deadline.Token);
                if (read == 0) break;
                count += read;
            }
            AscValidation.Require(count <= maximumBytes, "limit_exceeded", "The binding payload exceeds its bound.");
            try
            {
                return JsonSerializer.Deserialize<AepStorageBindingRequest>(buffer.AsSpan(0, count), AepProtocol.JsonOptions)
                    ?? throw new AscException("invalid_request", "A binding request is required.");
            }
            catch (JsonException) { throw new AscException("invalid_request", "The binding payload is malformed."); }
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
