using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Security;

namespace Agentstration.Web.Api.Management;

internal static class PackImportEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var imports = endpoints.MapGroup("/api/pack-imports").RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        imports.MapGet("/catalogue", ListRetainedVersionsAsync).Produces<PackAvailableVersionPage>()
            .WithSummary("List retained Pack versions and their exact profiles");
        imports.MapPost("/preview", PreviewArchiveAsync).Produces<PackImportPreview>()
            .WithSummary("Verify a Pack archive before import");
        imports.MapPost("/", ImportArchiveAsync).Produces<PackImportResult>().Produces<PackImportResult>(StatusCodes.Status201Created)
            .WithSummary("Import the reviewed Pack archive into the catalogue");
        imports.MapPost("/source/preview", PreviewSourceAsync).Produces<PackImportPreview>()
            .WithSummary("Verify the Pack archive from an exact Source release");
        imports.MapPost("/source", ImportSourceAsync).Produces<PackImportResult>().Produces<PackImportResult>(StatusCodes.Status201Created)
            .WithSummary("Import the reviewed Pack archive from an exact Source release");
    }

    private static Task<IResult> ListRetainedVersionsAsync(string? publisher, string? name, string? version, string? archiveDigest, string? scopeRef, int? limit,
        int? packOffset, int? versionOffset, PackImportService service, PackDeploymentService deployments, CancellationToken token) =>
        PacksApiHttp.ExecuteAsync(async () =>
        {
            if ((publisher is null) != (name is null) || version is not null && publisher is null)
                throw new PackValidationException("pack_import_identity_invalid", "Choose an exact publisher and Pack name together.");
            PackIdentity? identity = publisher is null ? null : new(publisher, name!);
            PackAvailableVersionPage result;
            if (archiveDigest is not null)
            {
                if (identity is not { } pack || version is null || packOffset is not (null or 0) || versionOffset is not (null or 0))
                    throw new PackValidationException("pack_import_identity_invalid", "Choose an exact publisher, Pack name, version and archive digest.");
                var match = await service.ReadRetainedVersionAsync(new(pack, version, archiveDigest), token);
                result = new(match is null ? [] : [match], null);
            }
            else
            {
                result = await service.ListRetainedVersionsAsync(identity, limit ?? 20, new(packOffset ?? 0, versionOffset ?? 0), token, version);
            }
            if (scopeRef is null) return Results.Ok(result);
            if (!ResourceScopeRef.TryParse(scopeRef, out var owner) || owner.Kind != ResourceScopeKind.Workspace || owner.Value != scopeRef)
                throw new PackValidationException("pack_catalogue_scope_invalid", "Choose a canonical Workspace deployment context.");

            var releases = new Dictionary<PackIdentity, PackDeploymentRelease?>();
            foreach (var pack in result.Items.Select(item => item.Archive.Identity).Distinct())
                releases.Add(pack, (await deployments.GetAsync(owner, pack, token))?.Value.Definition.Active?.Release);
            return Results.Ok(result with
            {
                Items = result.Items.Select(item => item with { ActiveRelease = releases[item.Archive.Identity] }).ToArray()
            });
        });

    private static Task<IResult> PreviewArchiveAsync(HttpRequest request, PackImportService service, CancellationToken token) =>
        PacksApiHttp.ExecuteAsync(async () => Results.Ok(await service.PreviewArchiveAsync(request.Body, FileName(request), token)));

    private static Task<IResult> ImportArchiveAsync(HttpRequest request, PackImportService service, CancellationToken token) =>
        PacksApiHttp.ExecuteAsync(async () => Imported(await service.ImportArchiveAsync(request.Body, FileName(request),
            request.Headers["X-Pack-Archive-Digest"].FirstOrDefault(), token)));

    private static Task<IResult> PreviewSourceAsync(SourcePackSelection selection, PackImportService service, CancellationToken token) =>
        ExecuteSourceAsync(async () => Results.Ok(await service.PreviewSourceAsync(selection, token)));

    private static Task<IResult> ImportSourceAsync(PackImportProof proof, PackImportService service, CancellationToken token) =>
        ExecuteSourceAsync(async () => Imported(await service.ImportSourceAsync(proof, token)));

    private static IResult Imported(PackImportResult result) => Results.Json(result, statusCode:
        result.AlreadyImported ? StatusCodes.Status200OK : StatusCodes.Status201Created);

    private static Task<IResult> ExecuteSourceAsync(Func<Task<IResult>> operation) => PacksApiHttp.ExecuteAsync(async () =>
    {
        try { return await operation(); }
        catch (SourceValidationException exception) { return Results.Problem(statusCode: 400, title: exception.Code); }
    });

    private static string FileName(HttpRequest request)
    {
        PacksApiHttp.RequireApiVersion(request);
        if (request.ContentLength is > PackImportLimits.MaximumUploadBytes)
            throw new PackValidationException("pack_archive_size_limit", "The uploaded Pack ZIP exceeds the compressed size limit.");
        if (request.ContentType is not ("application/zip" or "application/octet-stream"))
            throw new PackValidationException("pack_content_type_invalid", "Pack import requires a ZIP archive.");
        return Path.GetFileName((request.Headers["X-Pack-File-Name"].FirstOrDefault() ?? "local-upload.pack.zip").Replace('\\', '/'));
    }
}
