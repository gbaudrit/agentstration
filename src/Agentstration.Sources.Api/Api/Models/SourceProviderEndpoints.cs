using Agentstration.Api.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Api.Management;
using Agentstration.Web.Security;

namespace Agentstration.Web.Api.Models;

public static class SourceProviderEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/sourceproviders");
        group.MapGet("/", ListAsync).RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapGet("/{providerName}", GetAsync).RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapGet("/{providerName}/status", GetStatusAsync).RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapGet("/{providerName}/usages", GetUsagesAsync).RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapPost("/", CreateAsync).RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapPut("/{providerName}", PutAsync).RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapDelete("/{providerName}", DeleteAsync).RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
    }

    private static Task<IResult> ListAsync(SourceProviderManagementService service, IResourceLifecycleStore lifecycle, CancellationToken cancellationToken) =>
        SourcesApiHttp.ExecuteAsync(async () =>
        {
            var providers = await lifecycle.FilterListedAsync(await service.ListAsync(cancellationToken), cancellationToken);
            var values = await Task.WhenAll(providers.Select(async provider =>
            {
                var scopeRef = provider.Value.ScopeRef
                    ?? throw new SourceProviderValidationException("The Source Provider has no ownership scope.");
                var status = await service.GetStatusExactAsync(scopeRef, provider.Value.Namespace, provider.Value.Name, cancellationToken);
                return Map(provider.Value, status);
            }));
            return Results.Ok(new ValueResponse<SourceProviderSummaryResponse>(values));
        });

    private static Task<IResult> GetAsync(
        string providerName,
        string? resourceNamespace,
        string? scopeRef,
        HttpResponse response,
        SourceProviderManagementService service,
        CancellationToken cancellationToken) =>
        SourcesApiHttp.ExecuteAsync(async () =>
        {
            var targetScopeRef = Scope(scopeRef);
            var stored = await service.GetExactAsync(targetScopeRef, SourcesApiHttp.Namespace(resourceNamespace), providerName, cancellationToken)
                ?? throw new SourceProviderNotFoundException(new(SourcesApiHttp.Namespace(resourceNamespace), SourceResourceKinds.SourceProvider, providerName));
            return SourcesApiHttp.ResourceResult(stored, response, StatusCodes.Status200OK);
        });

    private static Task<IResult> GetStatusAsync(
        string providerName,
        string? resourceNamespace,
        string? scopeRef,
        SourceProviderManagementService service,
        CancellationToken cancellationToken) =>
        SourcesApiHttp.ExecuteAsync(async () =>
        {
            var status = await service.GetStatusExactAsync(Scope(scopeRef), SourcesApiHttp.Namespace(resourceNamespace), providerName, cancellationToken);
            return Results.Ok(new SourceProviderStatusResponse(status.Provider, status.Status, status.CheckedAt, status.Details));
        });

    private static Task<IResult> GetUsagesAsync(
        string providerName,
        string? resourceNamespace,
        string? scopeRef,
        SourceProviderManagementService service,
        CancellationToken cancellationToken) =>
        SourcesApiHttp.ExecuteAsync(async () =>
        {
            var @namespace = SourcesApiHttp.Namespace(resourceNamespace);
            var targetScopeRef = Scope(scopeRef);
            _ = await service.GetExactAsync(targetScopeRef, @namespace, providerName, cancellationToken)
                ?? throw new SourceProviderNotFoundException(new(@namespace, SourceResourceKinds.SourceProvider, providerName));
            var usages = (await service.GetUsagesExactAsync(targetScopeRef, @namespace, providerName, cancellationToken))
                .Select(value => new SourceProviderUsageResponse(value.SourceScopeRef, value.Publisher, value.SourceName, value.BindingName))
                .ToArray();
            return Results.Ok(new SourceProviderUsagesResponse(usages, usages.Length));
        });

    private static Task<IResult> CreateAsync(
        CreateSourceProviderRequest body,
        HttpResponse response,
        SourceProviderManagementService service,
        CancellationToken cancellationToken) =>
        SourcesApiHttp.ExecuteAsync(async () =>
        {
            var stored = await service.CreateAsync(new SourceProviderResource
            {
                Metadata = new ResourceMetadata { Name = body.Name, Namespace = SourcesApiHttp.Namespace(body.Namespace) },
                Kind = SourceResourceKinds.SourceProvider,
                ApiVersion = ResourceApiVersions.CoreV1,
                Definition = body.Properties,
                ScopeRef = body.ScopeRef
            }, cancellationToken);
            response.Headers.Location = $"/api/sourceproviders/{Uri.EscapeDataString(stored.Value.Name)}?resourceNamespace={Uri.EscapeDataString(stored.Value.Namespace.Value)}&scopeRef={Uri.EscapeDataString(stored.Value.ScopeRef!.Value.Value)}";
            return SourcesApiHttp.ResourceResult(stored, response, StatusCodes.Status201Created);
        });

    private static Task<IResult> PutAsync(
        string providerName,
        string? resourceNamespace,
        string? scopeRef,
        PutSourceProviderRequest body,
        HttpRequest request,
        HttpResponse response,
        SourceProviderManagementService service,
        CancellationToken cancellationToken) =>
        SourcesApiHttp.ExecuteAsync(async () => SourcesApiHttp.ResourceResult(
            await service.PutExactAsync(Scope(scopeRef), SourcesApiHttp.Namespace(resourceNamespace), providerName, body.Properties, SourcesApiHttp.IfMatch(request), cancellationToken),
            response,
            StatusCodes.Status200OK));

    private static Task<IResult> DeleteAsync(
        string providerName,
        string? resourceNamespace,
        string? scopeRef,
        HttpRequest request,
        SourceProviderManagementService service,
        CancellationToken cancellationToken) =>
        SourcesApiHttp.ExecuteAsync(async () =>
        {
            await service.DeleteExactAsync(Scope(scopeRef), SourcesApiHttp.Namespace(resourceNamespace), providerName, SourcesApiHttp.IfMatch(request), cancellationToken);
            return Results.NoContent();
        });

    private static SourceProviderSummaryResponse Map(SourceProviderResource provider, SourceProviderStatus status)
    {
        var extension = provider.Definition.Extension.Resolve(provider.Namespace, ExtensionKinds.ExtensionRegistration);
        return new(
            provider.Uid.ToString("D"),
            provider.Name,
            provider.Definition.DisplayName,
            extension.Name,
            extension.Namespace.Value,
            provider.Definition.ContributionId,
            status.Status,
            status.Details,
            provider.Namespace.Value,
            provider.ScopeRef,
            provider.Definition.Extension.ScopeRef);
    }

    private static ResourceScopeRef Scope(string? value) =>
        string.IsNullOrWhiteSpace(value) ? ResourceScopeRef.Instance : ResourceScopeRef.Parse(value);
}
