using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Workplace.Client;

public sealed class WorkplaceApiException(HttpStatusCode status, string code) : HttpRequestException(code, null, status)
{
    public string Code { get; } = code;
}

public partial interface IWorkplaceApiClient
{
    Task<WorkplaceWorkCapabilities> GetWorkCapabilitiesAsync(string workspace, CancellationToken token);
    Task<WorkProjectPageResponse> ListProjectsAsync(string workspace, int skip, int take, CancellationToken token);
    Task<WorkProjectResponse> GetProjectAsync(string workspace, Guid project, CancellationToken token);
    Task<WorkProjectResponse> CreateProjectAsync(string workspace, CreateWorkProjectRequest request, CancellationToken token);
    Task<WorkProjectResponse> UpdateProjectAsync(string workspace, Guid project, UpdateWorkProjectRequest request, CancellationToken token);
    Task<WorkProjectContextResponse> GetProjectContextAsync(string workspace, Guid project, CancellationToken token);
    Task<WorkDataPreview> PreviewWorkDataAsync(string workspace, Guid project, PreviewWorkDataRequest request, CancellationToken token);
    Task<WorkDataImportResponse> ImportWorkDataAsync(string workspace, Guid project, ImportWorkDataRequest request, CancellationToken token);
    Task<WorkDataImportResponse> ResumeWorkDataAsync(string workspace, Guid project, Guid operation, CancellationToken token);
    Task<WorkSharingStateResponse> PullProjectAsync(string workspace, Guid project, CancellationToken token);
    Task<WorkSharingOperationPageResponse> ListSharingOperationsAsync(string workspace, Guid project, int skip, CancellationToken token);
    Task<WorkSharingOperationResponse> ResumeSharingAsync(string workspace, Guid project, Guid operation, CancellationToken token);
    Task<WorkUsageSummary> GetUsageSummaryAsync(string workspace, Guid project, WorkUsageSummaryQuery query, CancellationToken token);
    Task<WorkPlanResponse> GetPlanAsync(string workspace, Guid plan, CancellationToken token);
    Task<WorkPlanResponse> CreatePlanAsync(string workspace, CreateWorkPlanRequest request, CancellationToken token);
    Task<WorkPlanResponse> TransitionPlanAsync(string workspace, Guid plan, string action, TransitionWorkPlanRequest request, CancellationToken token);
    Task<WorkPlanResponse> StartPlanAsync(string workspace, Guid plan, StartWorkPlanExecutionRequest request, CancellationToken token);
    Task<WorkPlanResponse> ControlPlanAsync(string workspace, Guid plan, string action, ControlWorkPlanExecutionRequest request, CancellationToken token);
    Task<WorkTaskTreeResponse> GetTaskTreeAsync(string workspace, Guid task, CancellationToken token);
    Task<WorkTaskTreeResponse> CreateTaskTreeAsync(string workspace, CreateWorkTaskTreeRequest request, CancellationToken token);
    Task<WorkTaskTreeResponse> RecordTaskOutcomeAsync(string workspace, Guid task, RecordWorkTaskOutcomeRequest request, CancellationToken token);
}

public sealed partial class WorkplaceApiClient
{
    private static string WorkPath(string workspace) => $"api/workspaces/{E(workspace)}";
    private static string ProjectPath(string workspace, Guid project) => $"{WorkPath(workspace)}/projects/{project:D}";
    public Task<WorkplaceWorkCapabilities> GetWorkCapabilitiesAsync(string workspace, CancellationToken token) => ReadWorkAsync<WorkplaceWorkCapabilities>(HttpMethod.Get, WorkPath(workspace) + "/work-capabilities", null, token);
    public Task<WorkProjectPageResponse> ListProjectsAsync(string workspace, int skip, int take, CancellationToken token) => ReadWorkAsync<WorkProjectPageResponse>(HttpMethod.Get, WorkPath(workspace) + $"/projects?skip={skip}&take={take}", null, token);
    public Task<WorkProjectResponse> GetProjectAsync(string workspace, Guid project, CancellationToken token) => ReadWorkAsync<WorkProjectResponse>(HttpMethod.Get, ProjectPath(workspace, project), null, token);
    public Task<WorkProjectResponse> CreateProjectAsync(string workspace, CreateWorkProjectRequest request, CancellationToken token) => ReadWorkAsync<WorkProjectResponse>(HttpMethod.Post, WorkPath(workspace) + "/projects", request, token);
    public Task<WorkProjectResponse> UpdateProjectAsync(string workspace, Guid project, UpdateWorkProjectRequest request, CancellationToken token) => ReadWorkAsync<WorkProjectResponse>(HttpMethod.Put, ProjectPath(workspace, project), request, token);
    public Task<WorkProjectContextResponse> GetProjectContextAsync(string workspace, Guid project, CancellationToken token) => ReadWorkAsync<WorkProjectContextResponse>(HttpMethod.Get, ProjectPath(workspace, project) + "/context", null, token);
    public Task<WorkDataPreview> PreviewWorkDataAsync(string workspace, Guid project, PreviewWorkDataRequest request, CancellationToken token) => ReadWorkAsync<WorkDataPreview>(HttpMethod.Post, ProjectPath(workspace, project) + "/data/preview", request, token);
    public Task<WorkDataImportResponse> ImportWorkDataAsync(string workspace, Guid project, ImportWorkDataRequest request, CancellationToken token) => ReadWorkAsync<WorkDataImportResponse>(HttpMethod.Post, ProjectPath(workspace, project) + "/data/imports", request, token);
    public Task<WorkDataImportResponse> ResumeWorkDataAsync(string workspace, Guid project, Guid operation, CancellationToken token) => ReadWorkAsync<WorkDataImportResponse>(HttpMethod.Post, ProjectPath(workspace, project) + $"/data/imports/{operation:D}/resume", null, token);
    public Task<WorkSharingStateResponse> PullProjectAsync(string workspace, Guid project, CancellationToken token) => ReadWorkAsync<WorkSharingStateResponse>(HttpMethod.Post, ProjectPath(workspace, project) + "/sharing/pull", new PullWorkSharingRequest(), token);
    public Task<WorkSharingOperationPageResponse> ListSharingOperationsAsync(string workspace, Guid project, int skip, CancellationToken token) => ReadWorkAsync<WorkSharingOperationPageResponse>(HttpMethod.Get, ProjectPath(workspace, project) + $"/sharing/operations?skip={skip}&take=25", null, token);
    public Task<WorkSharingOperationResponse> ResumeSharingAsync(string workspace, Guid project, Guid operation, CancellationToken token) => ReadWorkAsync<WorkSharingOperationResponse>(HttpMethod.Post, ProjectPath(workspace, project) + $"/sharing/operations/{operation:D}/resume", null, token);
    public Task<WorkUsageSummary> GetUsageSummaryAsync(string workspace, Guid project, WorkUsageSummaryQuery query, CancellationToken token) => ReadWorkAsync<WorkUsageSummary>(HttpMethod.Post, ProjectPath(workspace, project) + "/usage/summary", query, token);
    public Task<WorkPlanResponse> GetPlanAsync(string workspace, Guid plan, CancellationToken token) => ReadWorkAsync<WorkPlanResponse>(HttpMethod.Get, WorkPath(workspace) + $"/work-plans/{plan:D}", null, token);
    public Task<WorkPlanResponse> CreatePlanAsync(string workspace, CreateWorkPlanRequest request, CancellationToken token) => ReadWorkAsync<WorkPlanResponse>(HttpMethod.Post, WorkPath(workspace) + "/work-plans", request, token);
    public Task<WorkPlanResponse> TransitionPlanAsync(string workspace, Guid plan, string action, TransitionWorkPlanRequest request, CancellationToken token)
    {
        if (action is not ("validate" or "activate" or "deactivate")) throw new ArgumentOutOfRangeException(nameof(action));
        return ReadWorkAsync<WorkPlanResponse>(HttpMethod.Post, WorkPath(workspace) + $"/work-plans/{plan:D}/{action}", request, token);
    }
    public Task<WorkPlanResponse> StartPlanAsync(string workspace, Guid plan, StartWorkPlanExecutionRequest request, CancellationToken token) => ReadWorkAsync<WorkPlanResponse>(HttpMethod.Post, WorkPath(workspace) + $"/work-plans/{plan:D}/execution", request, token);
    public Task<WorkPlanResponse> ControlPlanAsync(string workspace, Guid plan, string action, ControlWorkPlanExecutionRequest request, CancellationToken token)
    {
        if (action is not ("advance" or "cancel" or "retry")) throw new ArgumentOutOfRangeException(nameof(action));
        return ReadWorkAsync<WorkPlanResponse>(HttpMethod.Post, WorkPath(workspace) + $"/work-plans/{plan:D}/execution/{action}", request, token);
    }
    public Task<WorkTaskTreeResponse> GetTaskTreeAsync(string workspace, Guid task, CancellationToken token) => ReadWorkAsync<WorkTaskTreeResponse>(HttpMethod.Get, WorkPath(workspace) + $"/tasks/{task:D}/tree", null, token);
    public Task<WorkTaskTreeResponse> CreateTaskTreeAsync(string workspace, CreateWorkTaskTreeRequest request, CancellationToken token) => ReadWorkAsync<WorkTaskTreeResponse>(HttpMethod.Post, WorkPath(workspace) + "/tasks/tree", request, token);
    public Task<WorkTaskTreeResponse> RecordTaskOutcomeAsync(string workspace, Guid task, RecordWorkTaskOutcomeRequest request, CancellationToken token) => ReadWorkAsync<WorkTaskTreeResponse>(HttpMethod.Post, WorkPath(workspace) + $"/tasks/{task:D}/outcome", request, token);

    private async Task<T> ReadWorkAsync<T>(HttpMethod method, string path, object? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType());
        using var response = await httpClient.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            var code = "workplace_request_failed";
            if (response.Content.Headers.ContentType?.MediaType is "application/problem+json" or "application/json")
            {
                try
                {
                    var problem = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                    if (problem.TryGetProperty("title", out var title) && title.GetString() is { Length: > 0 and <= 128 } value
                        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) code = value;
                }
                catch (JsonException) { }
            }
            throw new WorkplaceApiException(response.StatusCode, code);
        }
        var payload = await response.Content.ReadFromJsonAsync<T>(token)
            ?? throw new WorkplaceApiException(HttpStatusCode.BadGateway, "workplace_empty_response");
        token.ThrowIfCancellationRequested();
        return payload;
    }
}
