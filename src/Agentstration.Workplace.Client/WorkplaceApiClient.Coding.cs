using Agentstration.Coding.Contracts;
using Agentstration.Work;

namespace Agentstration.Workplace.Client;

public partial interface IWorkplaceApiClient
{
    Task<CodingIssueReadiness> GetCodingReadinessAsync(string workspace, Guid project, Guid plan, CancellationToken token);
    Task<CodingIssueIntakeResponse> AcknowledgeCodingAsync(string workspace, Guid project, AcknowledgeCodingIssueRequest request, CancellationToken token);
    Task<WorkTaskDeliveryPage> ListDeliveriesAsync(string workspace, Guid project, int skip, CancellationToken token);
    Task<WorkTaskDeliveryOperation> BeginDeliveryAsync(string workspace, Guid project, BeginCodingDeliveryRequest request, CancellationToken token);
    Task<WorkTaskDeliveryOperation> ResumeDeliveryAsync(string workspace, Guid project, Guid delivery, CancellationToken token);
}

public sealed partial class WorkplaceApiClient
{
    public Task<CodingIssueReadiness> GetCodingReadinessAsync(string workspace, Guid project, Guid plan, CancellationToken token) => ReadWorkAsync<CodingIssueReadiness>(HttpMethod.Get, ProjectPath(workspace, project) + $"/coding/plans/{plan:D}/issue-readiness", null, token);
    public Task<CodingIssueIntakeResponse> AcknowledgeCodingAsync(string workspace, Guid project, AcknowledgeCodingIssueRequest request, CancellationToken token) => ReadWorkAsync<CodingIssueIntakeResponse>(HttpMethod.Post, ProjectPath(workspace, project) + "/coding/issues/acknowledge", request, token);
    public Task<WorkTaskDeliveryPage> ListDeliveriesAsync(string workspace, Guid project, int skip, CancellationToken token) => ReadWorkAsync<WorkTaskDeliveryPage>(HttpMethod.Get, ProjectPath(workspace, project) + $"/coding/deliveries/?skip={skip}&take=25", null, token);
    public Task<WorkTaskDeliveryOperation> BeginDeliveryAsync(string workspace, Guid project, BeginCodingDeliveryRequest request, CancellationToken token) => ReadWorkAsync<WorkTaskDeliveryOperation>(HttpMethod.Post, ProjectPath(workspace, project) + "/coding/deliveries/", request, token);
    public Task<WorkTaskDeliveryOperation> ResumeDeliveryAsync(string workspace, Guid project, Guid delivery, CancellationToken token) => ReadWorkAsync<WorkTaskDeliveryOperation>(HttpMethod.Post, ProjectPath(workspace, project) + $"/coding/deliveries/{delivery:D}/resume", null, token);
}
