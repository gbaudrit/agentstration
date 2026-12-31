using Agentstration.Api.Contracts;
using Agentstration.Models;
using Agentstration.Models.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Security;

namespace Agentstration.Web.Api.Models;

internal sealed class ListModelProfilesEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapGet("/", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
    private static Task<IResult> HandleAsync(
        string? provider,
        string? model,
        string? status,
        string? search,
        ModelProfileManagementService service,
        CancellationToken cancellationToken) => ModelsApiHttp.ExecuteAsync(async () =>
        {
            var profiles = await service.ListAsync(cancellationToken);
            var usagesByProfile = await service.GetUsagesAsync(
                profiles.Select(value => value.Value).ToArray(), cancellationToken);
            var responses = new List<ModelProfileSummaryResponse>(profiles.Count);
            foreach (var profile in profiles)
            {
                var resolution = await service.ResolveAsync(profile.Value, cancellationToken);
                responses.Add(new ModelProfileSummaryResponse(
                    profile.Value.Metadata.Name,
                    profile.Value.Metadata.Name,
                    new ModelProfileSummaryPropertiesResponse(
                        profile.Value.Definition.DisplayName,
                        profile.Value.Definition.Description,
                        new ModelProviderReferenceResponse(
                            profile.Value.Definition.Provider.Name,
                            profile.Value.Definition.Provider.Name,
                            resolution.Provider?.DisplayName),
                        new ModelReferenceResponse(profile.Value.Definition.Model.Name),
                        profile.Value.Definition.Generation,
                        profile.Value.Definition.Reasoning,
                        resolution.Status,
                        usagesByProfile[profile.Value.Uid].Count),
                    profile.Value.Namespace.Value,
                    profile.Value.ScopeRef)
                { IsManaged = profile.Value.Governance.IsManaged });
            }
            return Results.Ok(new ValueResponse<ModelProfileSummaryResponse>(responses));
        });
}

internal sealed class GetModelProfileEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapGet("/{profileName}", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
    private static Task<IResult> HandleAsync(string profileName, string? resourceNamespace, string? scopeRef, HttpResponse response, ModelProfileManagementService service, CancellationToken cancellationToken) =>
        ModelsApiHttp.ExecuteAsync(async () =>
        {
            var @namespace = ModelsApiHttp.Namespace(resourceNamespace);
            var stored = await service.GetAsync(@namespace, profileName, ModelProfileScope.Parse(scopeRef), cancellationToken)
                ?? throw new ResourceNotFoundException(new(ModelResourceKinds.ModelProfile, profileName, @namespace));
            return ModelsApiHttp.ResourceResult(stored, response, StatusCodes.Status200OK);
        });
}

internal sealed class CreateModelProfileEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapPost("/", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
    private static Task<IResult> HandleAsync(CreateModelProfileRequest body, HttpResponse response, ModelProfileManagementService service, CancellationToken cancellationToken) =>
        ModelsApiHttp.ExecuteAsync(async () =>
        {
            var stored = await service.CreateAsync(new ModelProfileResource
            {
                Metadata = new ResourceMetadata { Name = body.Name, Namespace = ModelsApiHttp.Namespace(body.Namespace) },
                Kind = ModelResourceKinds.ModelProfile,
                ApiVersion = ResourceApiVersions.CoreV1,
                Definition = body.Properties,
                ScopeRef = body.ScopeRef
            }, cancellationToken);
            response.Headers.Location = $"/api/modelprofiles/{Uri.EscapeDataString(stored.Value.Metadata.Name)}?resourceNamespace={Uri.EscapeDataString(stored.Value.Namespace.Value)}&scopeRef={Uri.EscapeDataString(stored.Value.ScopeRef!.Value.Value)}";
            return ModelsApiHttp.ResourceResult(stored, response, StatusCodes.Status201Created);
        });
}

internal sealed class PutModelProfileEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapPut("/{profileName}", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
    private static Task<IResult> HandleAsync(string profileName, string? resourceNamespace, string? scopeRef, PutModelProfileRequest body, HttpRequest request, HttpResponse response, ModelProfileManagementService service, CancellationToken cancellationToken) =>
        ModelsApiHttp.ExecuteAsync(async () => ModelsApiHttp.ResourceResult(
            await service.PutAsync(ModelsApiHttp.Namespace(resourceNamespace), profileName, ModelProfileScope.Parse(scopeRef), body.Properties, ModelsApiHttp.IfMatch(request), cancellationToken),
            response,
            StatusCodes.Status200OK));
}

internal sealed class DeleteModelProfileEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapDelete("/{profileName}", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanDeleteResources);
    private static Task<IResult> HandleAsync(string profileName, string? resourceNamespace, string? scopeRef, HttpRequest request, ModelProfileManagementService service, CancellationToken cancellationToken) =>
        ModelsApiHttp.ExecuteAsync(async () =>
        {
            await service.DeleteAsync(ModelsApiHttp.Namespace(resourceNamespace), profileName, ModelProfileScope.Parse(scopeRef), ModelsApiHttp.IfMatch(request), cancellationToken);
            return Results.NoContent();
        });
}

internal sealed class ModelProfileOutputMigrationEndpoints : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group)
    {
        var migration = group.MapGroup("/{profileName}/output-migration").RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        migration.MapGet("", PreviewAsync).Produces<ModelProfileOutputMigrationPreview>();
        migration.MapPost("", ApplyAsync).Produces<ModelProfileResource>();
    }

    private static Task<IResult> PreviewAsync(string profileName, string? resourceNamespace, string scopeRef,
        HttpResponse response, ModelProfileManagementService service, CancellationToken cancellationToken) => ModelsApiHttp.ExecuteAsync(async () =>
    {
        var preview = await service.PreviewOutputMigrationAsync(ModelsApiHttp.Namespace(resourceNamespace), profileName,
            ResourceScopeRef.Parse(scopeRef), cancellationToken);
        response.Headers.ETag = preview.ETag;
        response.Headers.CacheControl = "no-store";
        return Results.Ok(preview);
    });

    private static Task<IResult> ApplyAsync(string profileName, string? resourceNamespace, string scopeRef, HttpRequest request,
        HttpResponse response, ModelProfileManagementService service, CancellationToken cancellationToken) => ModelsApiHttp.ExecuteAsync(async () =>
        ModelsApiHttp.ResourceResult(await service.ApplyOutputMigrationAsync(ModelsApiHttp.Namespace(resourceNamespace), profileName,
            ResourceScopeRef.Parse(scopeRef), ModelsApiHttp.IfMatch(request), cancellationToken), response, StatusCodes.Status200OK));
}

internal static class ModelProfileScope
{
    public static ResourceScopeRef? Parse(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : ResourceScopeRef.Parse(value);
}

internal sealed class GetModelProfileUsagesEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapGet("/{profileName}/usages", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
    private static Task<IResult> HandleAsync(string profileName, string? resourceNamespace, string? scopeRef, ModelProfileManagementService service, CancellationToken cancellationToken) =>
        ModelsApiHttp.ExecuteAsync(async () =>
        {
            var @namespace = ModelsApiHttp.Namespace(resourceNamespace);
            var profile = await service.GetAsync(@namespace, profileName, ModelProfileScope.Parse(scopeRef), cancellationToken)
                ?? throw new ResourceNotFoundException(new(ModelResourceKinds.ModelProfile, profileName, @namespace));
            var usages = await service.GetUsagesAsync(profile.Value, cancellationToken);
            var values = usages.Select(value => new ModelProfileUsageResponse(
                value.Kind,
                value.Name,
                value.Name,
                value.DisplayName,
                value.Namespace.Value,
                value.ScopeRef,
                value.ScopeDisplayName)
            { IsManaged = value.IsManaged }).ToArray();
            return Results.Ok(new ModelProfileUsagesResponse(values, values.Length));
        });
}

internal sealed class ResolveModelProfileEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapGet("/{profileName}/resolution", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
    private static Task<IResult> HandleAsync(string profileName, string? resourceNamespace, string? scopeRef, ModelProfileManagementService service, CancellationToken cancellationToken) =>
        ModelsApiHttp.ExecuteAsync(async () =>
        {
            var @namespace = ModelsApiHttp.Namespace(resourceNamespace);
            var profile = await service.GetAsync(@namespace, profileName, ModelProfileScope.Parse(scopeRef), cancellationToken)
                ?? throw new ResourceNotFoundException(new(ModelResourceKinds.ModelProfile, profileName, @namespace));
            return Results.Ok(ModelsApiHttp.Resolution(await service.ResolveAsync(profile.Value, cancellationToken, includeCapabilityDiagnostics: true)));
        });
}

internal sealed class PreviewModelProfileOptionMigrationEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapPost("/{profileName}/option-migrations/preview", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
    private static Task<IResult> HandleAsync(
        string profileName,
        string? resourceNamespace,
        string? scopeRef,
        PreviewModelProfileOptionMigrationRequest body,
        HttpResponse response,
        ModelProfileOptionMigrationService service,
        CancellationToken cancellationToken) =>
        ModelsApiHttp.ExecuteAsync(async () =>
        {
            var preview = await service.PreviewAsync(
                ModelsApiHttp.Namespace(resourceNamespace),
                profileName,
                ModelProfileScope.Parse(scopeRef),
                body.TargetVersion,
                cancellationToken);
            response.Headers.ETag = preview.ProfileETag;
            return Results.Ok(new ModelProfileOptionMigrationPreviewResponse(
                preview.ProfileName,
                preview.ProfileNamespace,
                preview.ProviderType,
                preview.Source,
                preview.Target));
        });
}

internal sealed class ApplyModelProfileOptionMigrationEndpoint : IModelManagementEndpoint
{
    public static void Map(RouteGroupBuilder group) => group.MapPost("/{profileName}/option-migrations/apply", HandleAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
    private static Task<IResult> HandleAsync(
        string profileName,
        string? resourceNamespace,
        string? scopeRef,
        PreviewModelProfileOptionMigrationRequest body,
        HttpRequest request,
        HttpResponse response,
        ModelProfileOptionMigrationService service,
        CancellationToken cancellationToken) =>
        ModelsApiHttp.ExecuteAsync(async () => ModelsApiHttp.ResourceResult(
            await service.ApplyAsync(
                ModelsApiHttp.Namespace(resourceNamespace),
                profileName,
                ModelProfileScope.Parse(scopeRef),
                body.TargetVersion,
                ModelsApiHttp.IfMatch(request),
                cancellationToken),
            response,
            StatusCodes.Status200OK));
}
