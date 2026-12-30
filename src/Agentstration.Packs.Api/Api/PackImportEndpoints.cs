using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Security;

namespace Agentstration.Web.Api.Management;

internal static class PackImportEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var imports = endpoints.MapGroup("/api/pack-imports").RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        imports.MapPost("/preview", PreviewArchiveAsync).Produces<PackImportPreview>();
        imports.MapPost("/", ImportArchiveAsync).Produces<PackImportResult>().Produces<PackImportResult>(201);
        imports.MapPost("/source/preview", PreviewSourceAsync).Produces<PackImportPreview>();
        imports.MapPost("/source", ImportSourceAsync).Produces<PackImportResult>().Produces<PackImportResult>(201);
    }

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
