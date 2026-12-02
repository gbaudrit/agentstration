using Agentstration.Api.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Security;

namespace Agentstration.Web.Api.Models;

internal static class ResourceAccessPolicyEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var policies = endpoints.MapGroup("/api/resource-access-policies");
        policies.MapGet("/{resourceUid:guid}/related/defaults", GetDefaultsAsync).Produces<StoredResourceCollectionRule>().WithSummary("Inspect administrative defaults for an exact verified collection").RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        policies.MapPut("/{resourceUid:guid}/related/defaults", PutDefaultsAsync).Produces<StoredResourceCollectionRule>().WithSummary("Explicitly replace reviewed collection defaults while preserving individual overrides").RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        policies.MapGet("/{resourceUid:guid}/related", RelatedAsync).Produces<ResourceRelatedAccessSnapshot>().WithSummary("Inspect verified resources related to an exact parent").RequireAuthorization(AgentstrationPolicies.CanReadResources);
        policies.MapGet("/{resourceUid:guid}/related/evaluate", EvaluateRelatedAsync).Produces<ResourceRelatedAccessEvaluation>().WithSummary("Evaluate related resources in an exact consumer scope").RequireAuthorization(AgentstrationPolicies.CanReadResources);
        policies.MapPost("/{resourceUid:guid}/related/draft", SaveDraftAsync).Produces<ResourceRelatedAccessSnapshot>().WithSummary("Atomically save a reviewed parent and feature access draft").RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        policies.MapPost("/{resourceUid:guid}/related/preview", PreviewRelatedAsync).Produces<ResourceRelatedAccessPreview>().WithSummary("Preview reviewed collection policies without persisting changes").RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        policies.MapGet("/{resourceUid:guid}/activation", GetActivationAsync).Produces<ResourceActivationResponse>()
            .WithSummary("Read effective operational activation for an exact resource").RequireAuthorization(AgentstrationPolicies.CanReadResources);
        policies.MapPut("/{resourceUid:guid}/activation", SetActivationAsync).Produces<ResourceActivationResponse>()
            .WithSummary("Set operational activation without changing a governed definition").RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        policies.MapPost("/{resourceUid:guid}/related/activation", ActivateRelatedAsync).Produces<ResourceRelatedAccessResult[]>().WithSummary("Set operational activation for verified collection members").RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        policies.MapPost("/{resourceUid:guid}/related", ApplyRelatedAsync).Produces<ResourceRelatedAccessResult[]>().WithSummary("Administer access for reviewed related resources").RequireAuthorization(AgentstrationPolicies.CanWriteResources);

        policies.MapGet("/", ListAsync)
            .Produces<ValueResponse<ResourceAccessPolicyResponse>>()
            .WithSummary("List access policies owned by an exact resource scope")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        policies.MapGet("/{resourceUid:guid}", GetAsync)
            .Produces<ResourceAccessPolicy>()
            .WithSummary("Get the access policy for an exact resource")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        policies.MapPut("/{resourceUid:guid}", PutAsync)
            .Produces<ResourceAccessPolicy>()
            .WithSummary("Create or replace the access policy for an exact resource")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        policies.MapDelete("/{resourceUid:guid}", DeleteAsync)
            .Produces(StatusCodes.Status204NoContent)
            .WithSummary("Delete the access policy for an exact resource")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        policies.MapPost("/{resourceUid:guid}/evaluate", EvaluateAsync)
            .Produces<ResourceAccessDecision>()
            .WithSummary("Evaluate an exact resource access decision")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
    }

    private static Task<IResult> GetActivationAsync(Guid resourceUid, ResourceRelatedAccessService service, CancellationToken token) =>
        ExecuteAsync(async () => Results.Ok(await service.GetActivationAsync(resourceUid, token)));
    private static Task<IResult> SetActivationAsync(Guid resourceUid, ResourceActivationRequest body, HttpRequest request,
        ResourceRelatedAccessService service, CancellationToken token) =>
        ExecuteAsync(async () => Results.Ok(await service.SetActivationAsync(resourceUid, body, request.Headers.IfMatch.FirstOrDefault(), token)));

    private static Task<IResult> GetDefaultsAsync(Guid resourceUid, ResourceCollectionAdministrationService service,
        HttpResponse response, CancellationToken token) => ExecuteAsync(async () =>
    {
        var value = await service.GetDefaultsAsync(resourceUid, token);
        if (value is null) return Results.NotFound();
        response.Headers.ETag = value.ETag;
        return Results.Ok(value);
    });
    private static Task<IResult> PutDefaultsAsync(Guid resourceUid, ResourceCollectionRuleRequest body,
        ResourceCollectionAdministrationService service, HttpRequest request, HttpResponse response, CancellationToken token) => ExecuteAsync(async () =>
    {
        var value = await service.PutDefaultsAsync(resourceUid, body, request.Headers.IfMatch.FirstOrDefault(), token);
        response.Headers.ETag = value.ETag;
        return Results.Ok(value);
    });

    private static Task<IResult> SaveDraftAsync(Guid resourceUid, ResourceRelatedAccessPreviewRequest body, ResourceRelatedAccessService service, CancellationToken token) =>
        ExecuteAsync(async () => Results.Ok(await service.SaveDraftAsync(resourceUid, body, token)));
    private static Task<IResult> PreviewRelatedAsync(Guid resourceUid, ResourceRelatedAccessPreviewRequest body, ResourceRelatedAccessService service, CancellationToken token) =>
        ExecuteAsync(async () => Results.Ok(await service.PreviewAsync(resourceUid, body, token)));
    private static Task<IResult> ActivateRelatedAsync(Guid resourceUid, ResourceRelatedActivationRequest body, ResourceRelatedAccessService service, CancellationToken token) =>
        ExecuteAsync(async () => Results.Ok(await service.SetActivationAsync(resourceUid, body, token)));
    private static Task<IResult> RelatedAsync(Guid resourceUid, ResourceRelatedAccessService service, CancellationToken token) =>
        ExecuteAsync(async () => Results.Ok(await service.GetAsync(resourceUid, token)));
    private static Task<IResult> EvaluateRelatedAsync(Guid resourceUid, string consumerScopeRef, ResourceRelatedAccessService service, CancellationToken token) =>
        ExecuteAsync(async () => Results.Ok(await service.EvaluateAsync(resourceUid, ResourceScopeRef.Parse(consumerScopeRef), token)));
    private static Task<IResult> ApplyRelatedAsync(Guid resourceUid, ResourceRelatedAccessRequest body, ResourceRelatedAccessService service, CancellationToken token) =>
        ExecuteAsync(async () => Results.Ok(await service.ApplyAsync(resourceUid, body, token)));

    private static Task<IResult> ListAsync(string ownerScopeRef, IResourceAccessPolicyService service,
        CancellationToken token) => ExecuteAsync(async () => Results.Ok(
            new ValueResponse<ResourceAccessPolicyResponse>(await service.ListAsync(
                ResourceScopeRef.Parse(ownerScopeRef), token))));

    private static Task<IResult> GetAsync(Guid resourceUid, HttpResponse response,
        IResourceAccessPolicyService service, CancellationToken token) => ExecuteAsync(async () =>
    {
        var policy = await service.GetAsync(resourceUid, token)
            ?? throw new ResourceAccessPolicyException("policy_not_found",
                $"Access policy for resource '{resourceUid:D}' was not found.");
        response.Headers.ETag = policy.ETag;
        return Results.Ok(policy.Policy);
    });

    private static Task<IResult> PutAsync(Guid resourceUid, ResourceAccessPolicy body, HttpRequest request,
        HttpResponse response, IResourceAccessPolicyService service, CancellationToken token) => ExecuteAsync(async () =>
    {
        if (body.Resource.Uid != resourceUid)
            throw new ResourceAccessPolicyException("resource_uid_mismatch",
                "The route resource UID and policy resource UID must match.");
        var stored = await service.PutAsync(body, request.Headers.IfMatch.FirstOrDefault(), token);
        response.Headers.ETag = stored.ETag;
        return Results.Ok(stored.Policy);
    });

    private static Task<IResult> DeleteAsync(Guid resourceUid, HttpRequest request,
        IResourceAccessPolicyService service, CancellationToken token) => ExecuteAsync(async () =>
    {
        await service.DeleteAsync(resourceUid, request.Headers.IfMatch.FirstOrDefault(), token);
        return Results.NoContent();
    });

    private static Task<IResult> EvaluateAsync(Guid resourceUid, EvaluateResourceAccessRequest body,
        IResourceAccessPolicyService service, CancellationToken token) => ExecuteAsync(async () =>
    {
        if (body.Resource.Uid != resourceUid)
            throw new ResourceAccessPolicyException("resource_uid_mismatch",
                "The route resource UID and evaluation resource UID must match.");
        return Results.Ok(await service.EvaluateAsync(body.Resource, body.ConsumerScopeRef, body.Action, token));
    });

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (ResourceAccessPolicyException exception)
        {
            var status = exception.Code is "resource_not_found" or "policy_not_found"
                ? StatusCodes.Status404NotFound : exception.Code == "parent_access_denied"
                    ? StatusCodes.Status403Forbidden : StatusCodes.Status422UnprocessableEntity;
            return Results.Problem(statusCode: status, title: "Resource access policy error",
                detail: exception.Message, extensions: new Dictionary<string, object?> { ["code"] = exception.Code });
        }
        catch (ResourceConcurrencyException exception)
        { return Results.Problem(statusCode: 409, title: "Resource access policy conflict", detail: exception.Message); }
        catch (ResourceScopeAccessDeniedException exception)
        { return Results.Problem(statusCode: 403, title: "Resource scope access denied", detail: exception.Message); }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException)
        { return Results.Problem(statusCode: 422, title: "Invalid resource access policy operation", detail: exception.Message); }
    }
}
