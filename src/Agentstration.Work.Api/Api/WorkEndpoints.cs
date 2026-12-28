using System.Globalization;
using Agentstration.Application.Work;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Security;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Web;

public static class WorkEndpoints
{
    public static IEndpointRouteBuilder MapAgentstrationWorkApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/work/workitems").RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.Authenticated);
        group.MapPost("/", CreateAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanExecuteRuns);
        group.MapGet("/", ListAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanReadRuns);
        group.MapGet("/{workItemId:guid}", GetAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanReadRuns);
        group.MapPost("/{workItemId:guid}/cancel", CancelAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanExecuteRuns);
        group.MapPost("/{workItemId:guid}/messages", AddMessageAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanExecuteRuns);
        group.MapPost("/{workItemId:guid}/input", ProvideInputAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanExecuteRuns);
        group.MapPost("/{workItemId:guid}/approval", SubmitApprovalAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanExecuteRuns);
        group.MapGet("/{workItemId:guid}/events", GetEventsAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanReadRuns);
        group.MapGet("/{workItemId:guid}/result", GetResultAsync).RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.CanReadRuns);
        var notifications = endpoints.MapGroup("/api/work/notifications");
        notifications.MapGet("", GetNotificationInboxAsync)
            .WithSummary("Get the latest notifications and unread count for the current context")
            .RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        notifications.MapPost("/{notificationId:guid}/read", MarkNotificationReadAsync)
            .WithSummary("Mark one notification in the current context as read")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        notifications.MapPost("/read-all", MarkNotificationsReadAsync)
            .WithSummary("Mark notifications in the current context as read")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        return endpoints;
    }

    private static async Task<WorkNotificationInboxResponse> GetNotificationInboxAsync(
        string? category, WorkplaceService service, FlowRunService flowRuns, IFlowRunExecutionScope executionScopes,
        ICurrentRequestContext requestContext, CancellationToken token)
    {
        var current = requestContext.Current;
        var workspaceId = new WorkspaceId(current.WorkspaceId);
        var notifications = await service.ListNotificationsAsync(workspaceId, null, token);
        var latest = notifications.Where(item => category is null || string.Equals(item.Category, category, StringComparison.OrdinalIgnoreCase)).Take(50).ToArray();
        var logicalScope = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.TenantId),
            _ => ResourceScopeRef.Workspace(current.WorkspaceId)
        };
        var scope = new FlowRunScope(current.TenantId, workspaceId, current.PrincipalId)
        {
            LogicalScopeRef = logicalScope.Kind == ResourceScopeKind.Workspace || workspaceId == default ? null : logicalScope
        };
        var readableRuns = new Dictionary<string, FlowRun>(StringComparer.Ordinal);
        var runIds = latest.Select(item => item.SourceRunId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (runIds.Length > 0 && await CanOpenNotificationRunsAsync(executionScopes, scope, token))
        {
            foreach (var runId in runIds)
            {
                var stored = await flowRuns.GetAsync(runId, scope, token);
                if (stored?.Value.Scope.AccessScopeRef == logicalScope)
                    readableRuns.Add(runId, stored.Value);
            }
        }

        return new(latest.Select(item =>
        {
            var run = item.SourceRunId is { } sourceId ? readableRuns.GetValueOrDefault(sourceId) : null;
            return new WorkNotificationInboxItem(item.Id.Value, item.Kind, item.Title, item.Message, item.CreatedAt, item.ReadAt is not null)
            {
                Category = item.Category?.ToLowerInvariant(),
                ActionUrl = item.ActionUrl is { } url && WorkplaceService.IsLocalNotificationActionUrl(url) ? url : null,
                Severity = item.Severity,
                Details = item.Details,
                Sender = item.Sender,
                InitiatedBy = item.InitiatedBy,
                FlowRunId = run?.Id,
                FlowStepName = run?.Steps.FirstOrDefault(step => step.StepName == item.SourceStepId)?.StepName
            };
        }).ToArray(), notifications.Count(item => item.ReadAt is null))
        {
            Categories = notifications.Select(item => item.Category).OfType<string>().Select(value => value.ToLowerInvariant()).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray()
        };
    }

    private static async Task<bool> CanOpenNotificationRunsAsync(
        IFlowRunExecutionScope executionScopes, FlowRunScope scope, CancellationToken token)
    {
        try
        {
            await executionScopes.ValidateAsync(scope, token);
            return true;
        }
        catch (FlowValidationException exception) when (exception.Code == "flow_run_authorization_denied")
        {
            return false;
        }
    }

    private static async Task<IResult> MarkNotificationReadAsync(
        Guid notificationId, WorkplaceService service, ICurrentRequestContext requestContext, CancellationToken token)
    {
        try
        {
            await service.MarkNotificationReadAsync(CurrentWorkspace(requestContext), new(notificationId), token);
            return Results.NoContent();
        }
        catch (KeyNotFoundException)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "work_notification_not_found");
        }
        catch (WorkplaceConcurrencyException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "work_notification_conflict",
                detail: "The notification changed while it was being marked as read.");
        }
    }

    private static async Task<IResult> MarkNotificationsReadAsync(
        WorkplaceService service, ICurrentRequestContext requestContext, CancellationToken token)
    {
        try
        {
            await service.MarkAllNotificationsReadAsync(CurrentWorkspace(requestContext), token);
            return Results.NoContent();
        }
        catch (WorkplaceConcurrencyException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "work_notification_conflict",
                detail: "The notifications changed while they were being marked as read.");
        }
    }

    private static Task<IResult> CreateAsync(CreateWorkItemRequest request, HttpResponse response, WorkItemService service, IFlowRunExecutionScope executionScopes, ICurrentRequestContext requestContext, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var inputs = request.Inputs?.Select(value => new WorkInput(value.Text, value.Structured, value.Metadata)).ToArray();
            var attachments = request.Attachments?.Select(ToWorkAttachment).ToArray();
            WorkCorrelationId? correlation = string.IsNullOrWhiteSpace(request.CorrelationId) ? null : new WorkCorrelationId(request.CorrelationId.Trim());
            var scope = CurrentScope(requestContext, request.ExecutionScopeRef) with
            {
                Delegation = requestContext.Current.Restriction?.ToExecutionEvidence()
            };
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            var stored = await service.SubmitAsync(new SubmitWorkItemCommand(
                scope.WorkspaceId, request.Type, request.Instruction, request.Title, request.Description, request.RequesterIdentity,
                correlation, request.RequestedAgentId, request.Metadata, inputs, attachments, request.Flow)
            {
                ExecutionScopeRef = scope.ScopeRef
            }, token);
            SetEntityHeaders(response, stored);
            response.Headers.Location = $"/api/work/workitems/{stored.Value.Id}";
            return Results.Json(ToResponse(stored.Value), statusCode: StatusCodes.Status201Created);
        });

    private static Task<IResult> ListAsync(
        int? skip,
        string? scopeRef,
        int? top,
        WorkItemStatus? status,
        string? type,
        string? requester,
        string? agent,
        DateTimeOffset? createdFrom,
        DateTimeOffset? createdTo,
        WorkItemSortField? sortBy,
        WorkItemSortDirection? sortDirection,
        WorkItemService service,
        IFlowRunExecutionScope executionScopes,
        ICurrentRequestContext requestContext,
        CancellationToken token) => ExecuteAsync(async () =>
        {
            var actualSkip = Math.Max(0, skip ?? 0);
            var actualTop = Math.Clamp(top ?? 50, 1, 200);
            var scope = CurrentScope(requestContext, ParseScope(scopeRef));
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            var query = new WorkItemQuery(
                scope.WorkspaceId, requestContext.Current.PrincipalId, actualSkip, actualTop, status, type, requester, agent, createdFrom, createdTo,
                sortBy ?? WorkItemSortField.CreatedAt, sortDirection ?? WorkItemSortDirection.Descending)
            {
                ScopeRef = scope.ScopeRef
            };
            var page = await service.QueryAsync(query, token);
            var next = page.HasMore ? NextLink(query with { Skip = actualSkip + actualTop }) : null;
            return Results.Ok(new WorkItemPageResponse(page.Items.Select(value => ToSummary(value.Value)).ToArray(), next));
        });

    private static Task<IResult> GetAsync(Guid workItemId, string? scopeRef, HttpResponse response, WorkItemService service, IFlowRunExecutionScope executionScopes, ICurrentRequestContext requestContext, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var scope = CurrentScope(requestContext, ParseScope(scopeRef));
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            var stored = await RequiredExactAsync(scope.ScopeRef, workItemId, service, token);
            SetEntityHeaders(response, stored);
            return Results.Ok(ToResponse(stored.Value));
        });

    private static Task<IResult> GetResultAsync(Guid workItemId, string? scopeRef, HttpResponse response, WorkItemService service, IFlowRunExecutionScope executionScopes, ICurrentRequestContext requestContext, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var scope = CurrentScope(requestContext, ParseScope(scopeRef));
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            var stored = await RequiredExactAsync(scope.ScopeRef, workItemId, service, token);
            SetEntityHeaders(response, stored);
            return stored.Value.Result is null
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "result_not_available", detail: "The work item does not have a final result yet.")
                : Results.Ok(ToResult(stored.Value.Result));
        });

    private static Task<IResult> GetEventsAsync(Guid workItemId, string? scopeRef, WorkItemService service, IFlowRunExecutionScope executionScopes, ICurrentRequestContext requestContext, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var scope = CurrentScope(requestContext, ParseScope(scopeRef));
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            var stored = await RequiredExactAsync(scope.ScopeRef, workItemId, service, token);
            return Results.Ok(stored.Value.History.Select(value => new WorkEventResponse(value.EventId, value.Sequence, value.Type, value.Origin, value.OccurredAt, value.Metadata)));
        });

    private static Task<IResult> CancelAsync(Guid workItemId, string? scopeRef, HttpRequest request, HttpResponse response, WorkItemService service, IFlowRunExecutionScope executionScopes, ICurrentRequestContext requestContext, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var scope = CurrentScope(requestContext, ParseScope(scopeRef));
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            await RequireIfMatchExactAsync(scope.ScopeRef, workItemId, request, service, token);
            var stored = await service.CancelExactAsync(scope.ScopeRef, new WorkItemId(workItemId), null, token);
            SetEntityHeaders(response, stored);
            return Results.Ok(ToResponse(stored.Value));
        });

    private static Task<IResult> AddMessageAsync(Guid workItemId, string? scopeRef, AddWorkMessageRequest body, HttpRequest request, HttpResponse response, WorkItemService service, IFlowRunExecutionScope executionScopes, ICurrentRequestContext requestContext, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var scope = CurrentScope(requestContext, ParseScope(scopeRef));
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            await RequireIfMatchExactAsync(scope.ScopeRef, workItemId, request, service, token);
            var stored = await service.AddMessageExactAsync(scope.ScopeRef, new WorkItemId(workItemId), body.Content, body.AuthorId, token);
            SetEntityHeaders(response, stored);
            return Results.Ok(ToResponse(stored.Value));
        });

    private static Task<IResult> ProvideInputAsync(Guid workItemId, string? scopeRef, ProvideWorkInputRequest body, HttpRequest request, HttpResponse response, WorkItemService service, IFlowRunExecutionScope executionScopes, ICurrentRequestContext requestContext, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(body.Text) && body.Structured is null) throw new WorkValidationException("input_required", "Text or structured input is required.");
            var scope = CurrentScope(requestContext, ParseScope(scopeRef));
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            await RequireIfMatchExactAsync(scope.ScopeRef, workItemId, request, service, token);
            var stored = await service.ProvideInputExactAsync(scope.ScopeRef, new WorkItemId(workItemId), new WorkInput(body.Text, body.Structured, body.Metadata), body.AuthorId, token);
            SetEntityHeaders(response, stored);
            return Results.Ok(ToResponse(stored.Value));
        });

    private static Task<IResult> SubmitApprovalAsync(Guid workItemId, string? scopeRef, SubmitWorkApprovalRequest body, HttpRequest request, HttpResponse response, WorkItemService service, IFlowRunExecutionScope executionScopes, ICurrentRequestContext requestContext, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var scope = CurrentScope(requestContext, ParseScope(scopeRef));
            await executionScopes.ValidateAsync(scope, token);
            using var activeScope = executionScopes.Enter(scope);
            await RequireIfMatchExactAsync(scope.ScopeRef, workItemId, request, service, token);
            var stored = await service.SubmitApprovalExactAsync(scope.ScopeRef, new WorkItemId(workItemId), body.Decision, body.AuthorId, body.Comment, token);
            SetEntityHeaders(response, stored);
            return Results.Ok(ToResponse(stored.Value));
        });

    internal static WorkAttachment ToWorkAttachment(WorkAttachmentRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new WorkValidationException("attachment_name_required", "An attachment name is required.");
        if (!Uri.TryCreate(request.Uri, UriKind.Absolute, out _)) throw new WorkValidationException("attachment_uri_invalid", "An attachment must reference an absolute URI.");
        return new WorkAttachment(request.Name.Trim(), new WorkContentReference(request.Uri, request.MediaType, request.Name), request.Size, request.Metadata);
    }

    private static async Task<StoredWorkItem> RequiredAsync(WorkspaceId workspaceId, Guid id, WorkItemService service, CancellationToken token) =>
        await service.GetAsync(workspaceId, new WorkItemId(id), token) ?? throw new KeyNotFoundException($"Work item '{id}' was not found.");

    private static async Task<StoredWorkItem> RequiredExactAsync(ResourceScopeRef scopeRef, Guid id, WorkItemService service, CancellationToken token) =>
        await service.GetExactAsync(scopeRef, new WorkItemId(id), token) ?? throw new KeyNotFoundException($"Work item '{id}' was not found.");

    private static async Task RequireIfMatchAsync(WorkspaceId workspaceId, Guid id, HttpRequest request, WorkItemService service, CancellationToken token)
    {
        var supplied = request.Headers.IfMatch.FirstOrDefault();
        if (supplied is null) return;
        var current = await RequiredAsync(workspaceId, id, service, token);
        if (!string.Equals(current.ETag, supplied, StringComparison.Ordinal)) throw new WorkItemConcurrencyException("The supplied ETag does not match the current work item version.");
    }

    private static async Task RequireIfMatchExactAsync(ResourceScopeRef scopeRef, Guid id, HttpRequest request, WorkItemService service, CancellationToken token)
    {
        var supplied = request.Headers.IfMatch.FirstOrDefault();
        if (supplied is null) return;
        var current = await RequiredExactAsync(scopeRef, id, service, token);
        if (!string.Equals(current.ETag, supplied, StringComparison.Ordinal)) throw new WorkItemConcurrencyException("The supplied ETag does not match the current work item version.");
    }

    private static void SetEntityHeaders(HttpResponse response, StoredWorkItem stored) => response.Headers.ETag = stored.ETag;
    private static WorkspaceId CurrentWorkspace(ICurrentRequestContext requestContext) => new(requestContext.Current.WorkspaceId);
    private static FlowRunScope CurrentScope(ICurrentRequestContext requestContext, ResourceScopeRef? requestedScopeRef)
    {
        var current = requestContext.Current;
        var requested = requestedScopeRef ?? ResourceScopeRef.Workspace(current.WorkspaceId);
        return requested.Kind switch
        {
            ResourceScopeKind.Instance => FlowRunScope.Instance(current.PrincipalId),
            ResourceScopeKind.Tenant when requested.TargetId == current.TenantId => FlowRunScope.Tenant(current.TenantId, current.PrincipalId),
            ResourceScopeKind.Workspace when requested.TargetId == current.WorkspaceId => FlowRunScope.Workspace(current.TenantId, new WorkspaceId(current.WorkspaceId), current.PrincipalId),
            _ => throw new WorkValidationException("work_execution_scope_mismatch", "The requested Work execution scope is not the current Instance, Tenant, or Workspace context.")
        };
    }
    private static ResourceScopeRef? ParseScope(string? value) => string.IsNullOrWhiteSpace(value) ? null : ResourceScopeRef.Parse(value);

    private static WorkItemResponse ToResponse(WorkItem item) => new(
        item.Id.Value, item.Type, item.Title, item.Instruction, item.Description, item.Status, item.CreatedAt, item.UpdatedAt,
        item.RequesterIdentity, item.CorrelationId.Value, item.Metadata, item.RequestedAgentId, item.Flow, item.SelectedAgentId,
        item.CurrentExecutionId?.Value, item.Inputs, item.Attachments, item.Messages, item.Interactions,
        item.Result is null ? null : ToResult(item.Result),
        item.Error is null ? null : new WorkErrorResponse(item.Error.Code, item.Error.Message, item.Error.Category, item.Error.IsRecoverable, item.Error.OccurredAt, item.Error.ExecutionId?.Value),
        item.Version, item.ExecutionScopeRef);

    private static WorkItemSummaryResponse ToSummary(WorkItem item) => new(item.Id.Value, item.Type, item.Title, item.Status, item.CreatedAt, item.UpdatedAt, item.RequesterIdentity, item.SelectedAgentId, item.Version, item.ExecutionScopeRef);
    private static WorkResultResponse ToResult(WorkResult result) => new(result.Contents, result.Artifacts, result.Metadata, result.CreatedAt);

    private static string NextLink(WorkItemQuery query)
    {
        var values = new List<string>
        {
            $"skip={query.Skip.ToString(CultureInfo.InvariantCulture)}",
            $"top={query.Take.ToString(CultureInfo.InvariantCulture)}",
            $"sortBy={query.SortBy}",
            $"sortDirection={query.SortDirection}"
        };
        Add("status", query.Status?.ToString());
        Add("type", query.Type);
        Add("requester", query.RequesterIdentity);
        Add("agent", query.AgentId);
        Add("createdFrom", query.CreatedFrom?.ToString("O", CultureInfo.InvariantCulture));
        Add("createdTo", query.CreatedTo?.ToString("O", CultureInfo.InvariantCulture));
        Add("scopeRef", query.ScopeRef.Value);
        return $"/api/work/workitems?{string.Join('&', values)}";

        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) values.Add($"{name}={Uri.EscapeDataString(value)}");
        }
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (KeyNotFoundException exception) { return Results.Problem(statusCode: 404, title: "workitem_not_found", detail: exception.Message); }
        catch (WorkItemConcurrencyException exception) { return Results.Problem(statusCode: 412, title: "precondition_failed", detail: exception.Message); }
        catch (WorkValidationException exception) { return Results.Problem(statusCode: 400, title: exception.Code, detail: exception.Message); }
        catch (WorkTransitionException exception) { return Results.Problem(statusCode: 409, title: exception.Code, detail: exception.Message); }
        catch (ArgumentException exception) { return Results.Problem(statusCode: 400, title: "validation_failed", detail: exception.Message); }
    }
}
