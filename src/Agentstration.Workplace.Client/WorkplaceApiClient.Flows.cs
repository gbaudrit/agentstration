using Agentstration.Flows.Contracts;
using Agentstration.Resources;

namespace Agentstration.Workplace.Client;

public partial interface IWorkplaceApiClient
{
    Task<Agentstration.Flows.FlowRun> GetWorkFlowRunAsync(string run, CancellationToken token);
    Task<FlowPageResponse> ListWorkFlowsAsync(int skip, CancellationToken token);
    Task<FlowVersionResponse> GetWorkFlowAsync(string name, ResourceNamespace resourceNamespace, string version, ResourceScopeRef? scope, CancellationToken token);
}

public sealed partial class WorkplaceApiClient
{
    public Task<Agentstration.Flows.FlowRun> GetWorkFlowRunAsync(string run, CancellationToken token) => ReadWorkAsync<Agentstration.Flows.FlowRun>(HttpMethod.Get, $"api/flowRuns/{E(run)}", null, token);
    public Task<FlowPageResponse> ListWorkFlowsAsync(int skip, CancellationToken token) => ReadWorkAsync<FlowPageResponse>(HttpMethod.Get, $"api/flows?allNamespaces=true&skip={skip}&top=25", null, token);
    public Task<FlowVersionResponse> GetWorkFlowAsync(string name, ResourceNamespace resourceNamespace, string version, ResourceScopeRef? scope, CancellationToken token) => ReadWorkAsync<FlowVersionResponse>(HttpMethod.Get, $"api/namespaces/{E(resourceNamespace.Value)}/flows/{E(name)}/versions/{E(version)}" + (scope is null ? "" : $"?scopeRef={E(scope.Value.ToString())}"), null, token);
}
