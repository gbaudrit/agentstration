using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.OpenApi;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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
            using var transport = new HttpClient(new NantesOpenApiContractTransport(response.Resource.Definition.GetProperty("content")));
            var settings = Options.Create(new OpenApiOptions { AllowedDomains = ["offline.invalid"] });
            var extension = new OpenApiService(transport, new(settings, new NantesOpenApiAddressResolver()), new(settings), settings,
                NullLogger<OpenApiService>.Instance);
            var manifest = await extension.DiscoverConnectionAsync("https://offline.invalid/", ["/nantes-openapi.json"], null, "nantes-offline", token);
            var discovered = manifest.Operations.Single();
            Assert.IsTrue(discovered.Definition.TryGetProperty("outputSchema", out _));
            candidates.Add(apiDiscovery.Flow.Flow.Name, new()
            {
                ExternalId = discovered.ExternalId,
                DisplayName = discovered.DisplayName,
                Type = apiDiscovery.ProducedTypes.Single(),
                Definition = discovered.Definition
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

    private sealed class NantesOpenApiContractTransport : HttpMessageHandler
    {
        private readonly string document;

        internal NantesOpenApiContractTransport(JsonElement response)
        {
            var output = JsonNode.Parse(response.GetRawText().Replace("#/$defs/", "#/components/schemas/", StringComparison.Ordinal))!.AsObject();
            var schemas = output["$defs"]!.DeepClone().AsObject();
            output.Remove("$schema");
            output.Remove("$defs");
            schemas["AlertsResponse"] = output;
            var contract = JsonNode.Parse("""
                {
                  "openapi":"3.1.0",
                  "info":{"title":"Nantes offline contract","version":"1.0.0"},
                  "paths":{"/catalog/datasets/{dataset_id}/records":{"get":{
                    "operationId":"getRecords",
                    "parameters":[
                      {"name":"dataset_id","in":"path","required":true,"schema":{"type":"string"}},
                      {"name":"limit","in":"query","schema":{"type":"integer"}}
                    ],
                    "responses":{"200":{"description":"Records","content":{"application/json":{
                      "schema":{"$ref":"#/components/schemas/AlertsResponse"}
                    }}}}
                  }}},
                  "components":{}
                }
                """)!;
            contract["components"]!["schemas"] = schemas;
            document = contract.ToJsonString();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(new Uri("https://offline.invalid/nantes-openapi.json"), request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(document, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class NantesOpenApiAddressResolver : IOpenApiAddressResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual("offline.invalid", host);
            return Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("8.8.8.8")]);
        }
    }
}
