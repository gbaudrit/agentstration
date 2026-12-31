using System.Collections.Concurrent;
using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private sealed class NantesOfflineDiscovery(TimeProvider time) : IConnectedServiceOperationDiscoveryFlowGateway
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly ConcurrentDictionary<string, (ConnectedServiceDiscoveryFlowRunRequest Request, ConnectedServiceDiscoveryFlowRunSnapshot Snapshot)> runs = new();
        private readonly Dictionary<string, ConnectedServiceOperationCandidate> candidates = new(StringComparer.Ordinal);

        internal async Task ConfigureAsync(IServiceProvider native, LoadedBootstrapProfile profile, CancellationToken token)
        {
            var types = native.GetRequiredService<ConnectedServiceTypeManagementService>();
            var http = await types.GetExactAsync(ResourceScopeRef.Instance, ResourceNamespace.Default,
                ConnectedServicePlatformResourceProvisioner.HttpTypeName, token);
            var openApi = await types.GetExactAsync(ResourceScopeRef.Instance, ResourceNamespace.Parse("Agentstration.Extensions.OpenApi"), "openapi", token);
            Assert.IsNotNull(http);
            Assert.IsNotNull(openApi);
            var httpDiscovery = http.Value.Definition.Versions.Single().OperationDiscovery!;
            var apiDiscovery = openApi.Value.Definition.Versions.Single().OperationDiscovery!;
            var feed = profile.Resources.Single(item => item.Resource.Kind == "ConnectedService" && item.Resource.Metadata.Name == "rss-2-0-google-news");
            var sample = feed.Resource.Definition.GetProperty("bindings").EnumerateArray().Single().GetProperty("literal").GetString()!;
            candidates.Add(httpDiscovery.Flow.Flow.Name, BuiltinHttpOperation.Discover(sample, httpDiscovery.ProducedTypes.Single()));
            var response = profile.Resources.Single(item => item.Resource.Kind == "Schema" && item.Resource.Metadata.Name == "nantes-metropole-alertes-response");
            using var input = JsonDocument.Parse("""
                {"type":"object","properties":{
                    "path":{"type":"object","properties":{"dataset_id":{"type":"string"}},"required":["dataset_id"],"additionalProperties":false},
                    "query":{"type":"object","properties":{"limit":{"type":"integer"}},"additionalProperties":false}},
                    "required":["path"],"additionalProperties":false}
                """);
            candidates.Add(apiDiscovery.Flow.Flow.Name, new()
            {
                ExternalId = "nantes-fixture-get-records",
                DisplayName = "Nantes fixture records",
                Type = apiDiscovery.ProducedTypes.Single(),
                Definition = JsonSerializer.SerializeToElement(new
                {
                    contractUri = "https://offline.invalid/nantes-openapi.json",
                    contractDigest = new string('0', 64),
                    server = "https://offline.invalid/",
                    operationId = "getRecords",
                    method = "GET",
                    path = "/catalog/datasets/{dataset_id}/records",
                    readOnly = true,
                    inputSchema = input.RootElement,
                    outputSchema = response.Resource.Definition.GetProperty("content")
                }, Json)
            });
        }

        public Task<ConnectedServiceDiscoveryFlowRunSnapshot> StartAsync(ConnectedServiceDiscoveryFlowRunRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual(ResourceScopeRef.Workspace(request.WorkspaceId), request.LogicalScopeRef);
            Assert.IsTrue(candidates.TryGetValue(request.Flow.Flow.Name, out var output));
            var resource = JsonSerializer.SerializeToElement(new ConnectedServiceOperationDiscoveryManifest { Operations = [output] }, Json);
            var run = runs.GetOrAdd(request.RunId, _ => (request, new(request.RunId, ConnectedServiceOperationDiscoveryState.Succeeded,
                resource, null, null, time.GetUtcNow())));
            Assert.AreEqual(request.WorkspaceId, run.Request.WorkspaceId);
            Assert.AreEqual(request.TenantId, run.Request.TenantId);
            Assert.AreEqual(request.PrincipalId, run.Request.PrincipalId);
            return Task.FromResult(run.Snapshot);
        }

        public Task<ConnectedServiceDiscoveryFlowRunSnapshot?> GetAsync(Guid workspaceId, string runId, Guid tenantId, Guid principalId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(runs.TryGetValue(runId, out var run) && run.Request.WorkspaceId == workspaceId
                && run.Request.TenantId == tenantId && run.Request.PrincipalId == principalId ? run.Snapshot : null);
        }

        public async Task<ConnectedServiceDiscoveryFlowRunSnapshot> CancelAsync(Guid workspaceId, string runId, Guid tenantId, Guid principalId,
            CancellationToken cancellationToken) => await GetAsync(workspaceId, runId, tenantId, principalId, cancellationToken)
                ?? throw new AssertFailedException("The Nantes fixture cannot cancel an unknown discovery.");
    }
}
