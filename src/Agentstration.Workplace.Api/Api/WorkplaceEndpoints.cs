using Microsoft.AspNetCore.Authorization;
using Agentstration.Application.Work;
using Agentstration.Extensions;
using Agentstration.Extensions.Aep;
using Agentstration.Flows.Application;
using Agentstration.Identity;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Resources;
using Agentstration.Runtime.Core;
using Agentstration.Sources;
using Agentstration.Web.Security;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Web;

public static partial class WorkplaceEndpoints
{
    public static IEndpointRouteBuilder MapAgentstrationWorkplaceApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workplace/workspaces", ListWorkspacesAsync)
            .RequireAuthorization(AgentstrationPolicies.WorkspaceReader);
        var workspaces = endpoints.MapGroup("/api/workspaces/{workspaceName}")
            .RequireAuthorization(AgentstrationPolicies.Authenticated)
            .AddEndpointFilter(RequireCurrentWorkspaceAsync);
        workspaces.MapGet("", GetWorkspaceAsync).RequireAuthorization(AgentstrationPolicies.WorkspaceReader);
        workspaces.MapGet("/dashboards", ListDashboardsAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        workspaces.MapGet("/dashboards/{dashboardName}", GetDashboardAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        workspaces.MapGet("/dashboard", GetDefaultDashboardAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapGet("/api/entries", ListEntriesAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapGet("/api/entries/{entryName}", GetEntryAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapGet("/api/management/entries", ListEntryDraftsAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapGet("/api/management/entries/{entryName}/summary", GetEntrySummaryAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapGet("/api/management/entries/{entryName}", GetEntryDraftAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapPut("/api/management/entries/{entryName}", PutEntryDraftAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        endpoints.MapPost("/api/management/entries/{entryName}/validate", ValidateEntryDraftAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        endpoints.MapPost("/api/management/entries/{entryName}/publish", PublishEntryDraftAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        endpoints.MapDelete("/api/management/entries/{entryName}", DeleteEntryAsync).RequireAuthorization(AgentstrationPolicies.CanDeleteResources);
        endpoints.MapGet("/api/namespaces/{namespace}/entries/{entryName}", GetNamespacedEntryAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapGet("/api/namespaces/{namespace}/management/entries/{entryName}", GetNamespacedEntryDraftAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapPut("/api/namespaces/{namespace}/management/entries/{entryName}", PutNamespacedEntryDraftAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        endpoints.MapPost("/api/namespaces/{namespace}/management/entries/{entryName}/validate", ValidateNamespacedEntryDraftAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        endpoints.MapPost("/api/namespaces/{namespace}/management/entries/{entryName}/publish", PublishNamespacedEntryDraftAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        endpoints.MapDelete("/api/namespaces/{namespace}/management/entries/{entryName}", DeleteNamespacedEntryAsync).RequireAuthorization(AgentstrationPolicies.CanDeleteResources);
        endpoints.MapGet("/api/management/entries/{entryName}/dependencies", GetEntryDependenciesAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapGet("/api/namespaces/{namespace}/management/entries/{entryName}/dependencies", GetNamespacedEntryDependenciesAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        endpoints.MapGet("/api/resources", ListResourcesAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        var dashboardManagement = endpoints.MapGroup("/api/management/workspaces/{workspaceName}/dashboards")
            .RequireAuthorization(AgentstrationPolicies.Authenticated)
            .AddEndpointFilter(RequireCurrentWorkspaceAsync);
        dashboardManagement.MapGet("", ListDashboardDraftsAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        dashboardManagement.MapGet("/{dashboardName}", GetDashboardDraftAsync).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        dashboardManagement.MapPut("/{dashboardName}", PutDashboardDraftAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        dashboardManagement.MapPost("/{dashboardName}/publish", PublishDashboardDraftAsync).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        dashboardManagement.MapDelete("/{dashboardName}", DeleteDashboardAsync).RequireAuthorization(AgentstrationPolicies.CanDeleteResources);
        workspaces.MapPost("/entries/{entryName}/interactions", SubmitEntryAsync).RequireAuthorization(AgentstrationPolicies.CanRunFlows);
        workspaces.MapPost("/namespaces/{namespace}/entries/{entryName}/interactions", SubmitNamespacedEntryAsync).RequireAuthorization(AgentstrationPolicies.CanRunFlows);
        workspaces.MapGet("/interactions", ListInteractionsAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/interactions/{interactionId:guid}", GetInteractionAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/interactions/{interactionId:guid}/messages", GetMessagesAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapPost("/interactions/{interactionId:guid}/messages", AddMessageAsync).RequireAuthorization(AgentstrationPolicies.CanRunFlows);
        workspaces.MapGet("/interactions/{interactionId:guid}/pending-actions", GetPendingActionsAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapPost("/interactions/{interactionId:guid}/pending-actions/{pendingActionId:guid}/responses", RespondPendingActionAsync).RequireAuthorization(AgentstrationPolicies.CanRunFlows);
        workspaces.MapGet("/tasks", ListTasksAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        MapTaskExecutionEvidence(workspaces);
        workspaces.MapPost("/work-plans", CreateWorkPlanAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(256 * 1024)).RequireAuthorization(AgentstrationPolicies.CanRunFlows);
        MapWorkProjectSharing(workspaces);
        MapWorkData(workspaces);
        MapWorkOrganization(workspaces);
        MapWorkUsage(workspaces);
        workspaces.MapGet("/work-capabilities", async (HttpContext http, Microsoft.AspNetCore.Authorization.IAuthorizationService authorization) =>
            Results.Ok(new WorkplaceWorkCapabilities(
                (await authorization.AuthorizeAsync(http.User, null, AgentstrationPolicies.CanReadRuns)).Succeeded,
                (await authorization.AuthorizeAsync(http.User, null, AgentstrationPolicies.CanRunFlows)).Succeeded,
                (await authorization.AuthorizeAsync(http.User, null, AgentstrationPolicies.CanExecuteRuns)).Succeeded)))
            .RequireAuthorization(AgentstrationPolicies.WorkspaceReader)
            .WithSummary("Read current Workspace work permissions for Workplace presentation")
            .Produces<WorkplaceWorkCapabilities>();
        workspaces.MapGet("/projects", ListWorkProjectsAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/projects/{projectId:guid}", GetWorkProjectAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/projects/{projectId:guid}/task-provider", DiscoverTaskProviderAsync).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/projects/{projectId:guid}/task-operations", BeginTaskProviderOperationAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(512 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/projects/{projectId:guid}/task-operations/{operationId:guid}/resume", ResumeTaskProviderOperationAsync)
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapGet("/projects/{projectId:guid}/task-operations", ListTaskProviderOperationsAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/projects/{projectId:guid}/task-operations/{operationId:guid}", GetTaskProviderOperationAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/projects/{projectId:guid}/context", GetWorkProjectContextAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapPost("/projects", CreateWorkProjectAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024)).RequireAuthorization(AgentstrationPolicies.CanRunFlows);
        workspaces.MapPut("/projects/{projectId:guid}", UpdateWorkProjectAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapGet("/work-plans/{planId:guid}", GetWorkPlanAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/work-plans/{planId:guid}/revisions/{revision:long}", GetWorkPlanRevisionAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/work-plans/{planId:guid}/commands/{commandId:guid}", GetWorkPlanCommandAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapPost("/work-plans/{planId:guid}/revisions", ReviseWorkPlanAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(256 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/work-plans/{planId:guid}/validate", ValidateWorkPlanAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/work-plans/{planId:guid}/activate", ActivateWorkPlanAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/work-plans/{planId:guid}/deactivate", DeactivateWorkPlanAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/work-plans/{planId:guid}/execution", StartWorkPlanExecutionAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/work-plans/{planId:guid}/execution/advance", AdvanceWorkPlanExecutionAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/work-plans/{planId:guid}/execution/cancel", CancelWorkPlanExecutionAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/work-plans/{planId:guid}/execution/retry", RetryWorkPlanTaskAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024 * 1024)).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/tasks/tree", CreateTaskTreeAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8 * 1024 * 1024))
            .RequireAuthorization(AgentstrationPolicies.CanRunFlows);
        workspaces.MapGet("/tasks/{taskId:guid}/tree", GetTaskTreeAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapPost("/tasks/{taskId:guid}/outcome", RecordTaskOutcomeAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024))
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapGet("/tasks/{taskId:guid}", GetTaskAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapPost("/tasks/{taskId:guid}/pause", PauseTaskAsync).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/tasks/{taskId:guid}/resume", ResumeTaskAsync).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/tasks/{taskId:guid}/cancel", CancelTaskAsync).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapGet("/tasks/{taskId:guid}/activities", GetActivitiesAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/tasks/{taskId:guid}/results", GetResultsAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/tasks/{taskId:guid}/artifacts", GetArtifactsAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/tasks/{taskId:guid}/artifacts/{artifactId:guid}/content", GetArtifactContentAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/notifications", GetNotificationsAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapGet("/notifications/unread-count", GetUnreadCountAsync).RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        workspaces.MapPost("/notifications/{notificationId:guid}/read", MarkReadAsync).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        workspaces.MapPost("/notifications/read-all", MarkAllReadAsync).RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        return endpoints;
    }









































































}
