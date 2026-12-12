using Agentstration.Api.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Security;
using static Agentstration.DataSpaces.Api.DataSpacesApi;

namespace Agentstration.DataSpaces.Api;

internal static class DataMaterializationEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/data-materializations").WithTags("DataMaterializations");
        group.MapGet("/", ListAsync)
            .Produces<PagedResponse<DataMaterializationResource>>().WithSummary("List visible data materializations")
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        group.MapGet("/{name}", GetAsync)
            .Produces<DataMaterializationResource>().WithSummary("Get an exact data materialization")
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        group.MapPost("/preview", (DataMaterializationPreviewRequest body, DataMaterializationService service, CancellationToken ct) =>
            ExecuteAsync(async () => Results.Ok(await service.PreviewForAuthoringAsync(body, ct))))
            .Produces<DataMaterializationPreview>().WithSummary("Preview a materialization mapping")
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        group.MapPost("/preview-sample", (PreviewDataMaterializationSampleRequest body, IDataMaterializationSamples samples, CancellationToken ct) =>
            ExecuteAsync(async () => Results.Ok(await samples.PreviewAsync(body, ct))))
            .Produces<DataMaterializationSamplePreview>().WithSummary("Preview materialized records from a captured sample")
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        group.MapPost("/publish", (PublishDataMaterializationRequest body, DataMaterializationService service, CancellationToken ct) =>
            ExecuteAsync(async () => Results.Ok(await service.PublishAsync(body, ct))))
            .Produces<DataMaterializationReference>().WithSummary("Publish a reviewed materialization version")
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        group.MapPost("/bind", (BindDataMaterializationRequest body, DataMaterializationBindingService service, CancellationToken ct) =>
            ExecuteAsync(async () => Results.Ok(await service.BindAsync(body, ct))))
            .Produces<StructuredIngestionDesign>().WithSummary("Bind a materialization version to a DataSpace")
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        group.MapPost("/confirm", (ConfirmDataMaterializationRequest body, DataMaterializationBindingService service, CancellationToken ct) =>
            ExecuteAsync(async () => Results.Ok(await service.ConfirmAsync(body, ct))))
            .Produces<StructuredIngestionDesign>().WithSummary("Confirm a materialization preview and its destination")
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation);
    }

    private static Task<IResult> ListAsync(int? skip, int? take, HttpRequest http, DataMaterializationService service,
        CancellationToken ct) => ExecuteAsync(async () =>
    {
        var offset = skip ?? 0;
        var count = take ?? 50;
        if (count is < 1 or > 100)
            throw new DataSpaceException("data_materialization_page_invalid", "The page size must be between 1 and 100.");
        var values = await service.ListAsync(offset, count + 1, ct);
        var next = values.Count > count ? $"{http.Path}?skip={checked(offset + count)}&take={count}" : null;
        return Results.Ok(new PagedResponse<DataMaterializationResource>(values.Take(count).Select(stored => stored.Value).ToArray(), next));
    });

    private static Task<IResult> GetAsync(string name, string scopeRef, string? resourceNamespace, HttpResponse response,
        DataMaterializationService service, CancellationToken ct) => ExecuteAsync(async () =>
    {
        var resource = await service.FindAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name, ct)
            ?? throw new DataSpaceException("data_materialization_not_found", "The materialization is unavailable.", 404);
        response.Headers.ETag = resource.ETag;
        return Results.Ok(resource.Value);
    });
}
