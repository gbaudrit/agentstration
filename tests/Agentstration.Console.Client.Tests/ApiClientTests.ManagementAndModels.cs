using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Api.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Models;
using Agentstration.Models.Contracts;
using Agentstration.Parameters;
using Agentstration.Parameters.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Schemas.Contracts;
using Agentstration.Secrets.Contracts;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Web.Tests;

public sealed partial class ApiClientTests
{
    [TestMethod]
    public async Task EnrollmentAssignmentUsesTheSelectedOwnerContext()
    {
        var target = ResourceScopeRef.Instance;
        string? context = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            context = request.Headers.GetValues(ConsoleContextHeaders.Name).Single();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }))
        { BaseAddress = new Uri("http://localhost/") };

        await new ExtensionsApiClient(httpClient).AssignEnrollmentAsync(Guid.NewGuid(), target, default);

        Assert.AreEqual(target.Value, context);
    }

    [TestMethod]
    public async Task OptionVersionObservationUsesTheExactRegistrationAndOwnerContext()
    {
        const string extensionId = "fixture.model-provider";
        var instanceId = Guid.NewGuid();
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var registration = new ScopedResourceAddress(owner, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, "fixture");
        var publication = new AepObservedOptionSetVersion(Guid.NewGuid(), new(owner, ResourceNamespace.Default,
            "AepOptionSetVersion", "contract"), new(Guid.NewGuid(), Guid.NewGuid(), instanceId, extensionId, "2.0",
            "model-provider", "fixture", "model-profile", "options", "1", "sha256:fixture"), false, false, false, "\"lifecycle\"");
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual($"/api/aep/enrollments/{instanceId:D}/option-versions?extensionId={extensionId}"
                + $"&scopeRef={Uri.EscapeDataString(owner.Value)}&resourceNamespace=default&registrationName=fixture", request.RequestUri?.PathAndQuery);
            Assert.AreEqual(owner.Value, request.Headers.GetValues(ConsoleContextHeaders.Name).Single());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { publication }) };
        }))
        { BaseAddress = new Uri("http://localhost/") };

        var result = await new ExtensionsApiClient(httpClient).ObserveOptionVersionsAsync(registration, extensionId, instanceId, default);

        Assert.AreEqual(publication, result.Single());
    }

    [TestMethod]
    public async Task ConsoleContextHandlerReadsNavigationContextForEveryRequest()
    {
        var contexts = new List<string?>();
        var navigationContext = new MutableConsoleNavigationContext { ScopeRef = ResourceScopeRef.Instance.Value };
        using var client = new HttpClient(new ConsoleNavigationContextHandler(navigationContext)
        {
            InnerHandler = new StubHandler(request =>
            {
                contexts.Add(request.Headers.TryGetValues(ConsoleContextHeaders.Name, out var values)
                    ? values.Single()
                    : null);
                return new HttpResponseMessage(HttpStatusCode.OK);
            })
        })
        {
            BaseAddress = new Uri("http://localhost/")
        };

        using var instanceResponse = await client.GetAsync("api/agents");
        navigationContext.ScopeRef = ResourceScopeRef.Workspace(Guid.Parse(
            "cccccccc-cccc-cccc-cccc-cccccccccccc")).Value;
        using var workspaceResponse = await client.GetAsync("api/agents");

        CollectionAssert.AreEqual(new[]
        {
            ResourceScopeRef.Instance.Value,
            "/workspaces/cccccccc-cccc-cccc-cccc-cccccccccccc"
        }, contexts);
    }

    [TestMethod]
    public async Task ConsoleContextsRemainIndependentAcrossSameHostnameDifferentPorts()
    {
        var requests = new List<(int Port, string? ScopeRef)>();
        var firstWorkspace = ResourceScopeRef.Workspace(Guid.Parse(
            "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")).Value;
        var secondWorkspace = ResourceScopeRef.Workspace(Guid.Parse(
            "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")).Value;
        var firstContext = new MutableConsoleNavigationContext { ScopeRef = firstWorkspace };
        var secondContext = new MutableConsoleNavigationContext { ScopeRef = secondWorkspace };

        using var firstClient = CreateContextClient(7100, firstContext, requests);
        using var secondClient = CreateContextClient(7200, secondContext, requests);

        using var firstResponse = await firstClient.GetAsync("api/agents");
        using var secondResponse = await secondClient.GetAsync("api/agents");
        firstContext.ScopeRef = ResourceScopeRef.Instance.Value;
        using var updatedFirstResponse = await firstClient.GetAsync("api/agents");
        using var unchangedSecondResponse = await secondClient.GetAsync("api/agents");

        CollectionAssert.AreEqual(new[]
        {
            (7100, firstWorkspace),
            (7200, secondWorkspace),
            (7100, ResourceScopeRef.Instance.Value),
            (7200, secondWorkspace)
        }, requests);

        static HttpClient CreateContextClient(
            int port,
            IConsoleNavigationContext navigationContext,
            ICollection<(int Port, string? ScopeRef)> requests)
            => new(new ConsoleNavigationContextHandler(navigationContext)
            {
                InnerHandler = new StubHandler(request =>
                {
                    requests.Add((
                        request.RequestUri!.Port,
                        request.Headers.TryGetValues(ConsoleContextHeaders.Name, out var values)
                            ? values.Single()
                            : null));
                    return new HttpResponseMessage(HttpStatusCode.OK);
                })
            })
            {
                BaseAddress = new Uri($"http://localhost:{port}/")
            };
    }

    [TestMethod]
    public async Task ParametersClientPreservesExactScopeAndConcurrencyToken()
    {
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var resource = new ParameterResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ParameterResourceKinds.Parameter,
            Metadata = new() { Name = "endpoint" },
            ScopeRef = scope,
            Definition = new() { DisplayName = "Endpoint", ValueType = ParameterValueType.Text, Value = JsonSerializer.SerializeToElement("https://example.test") }
        };
        string? path = null;
        string? ifMatch = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            path = request.RequestUri?.PathAndQuery;
            ifMatch = request.Headers.IfMatch.SingleOrDefault()?.ToString();
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(resource) };
            response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };

        var snapshot = await new ParametersApiClient(httpClient).UpdateParameterAsync(
            "endpoint", scope, new PutParameterRequest(resource.Definition), "\"v1\"", default);

        Assert.AreEqual($"/api/parameters/endpoint?scopeRef={Uri.EscapeDataString(scope.Value)}", path);
        Assert.AreEqual("\"v1\"", ifMatch);
        Assert.AreEqual("\"v2\"", snapshot.ETag);
    }

    [TestMethod]
    public async Task ManagementClientPreservesETagAndSendsCreatePrecondition()
    {
        var resource = CreateAgentResource("web-agent");
        var sawCreatePrecondition = false;
        string? requestPath = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requestPath = request.RequestUri?.AbsolutePath;
            sawCreatePrecondition = request.Headers.IfNoneMatch.Any(value => value == EntityTagHeaderValue.Any);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(resource) };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ManagementApiClient(httpClient);

        var snapshot = await client.PutAgentAsync(ToRequest(resource), null, createOnly: true, CancellationToken.None);

        Assert.IsTrue(sawCreatePrecondition);
        Assert.AreEqual("/api/agents/web-agent", requestPath);
        Assert.AreEqual("\"v1\"", snapshot.ETag);
        Assert.AreEqual("web-agent", snapshot.Value.Name);
    }

    [TestMethod]
    public async Task ManagementClientListsAgentsThroughApiInsteadOfRazorPage()
    {
        var @namespace = new ResourceNamespace("agentstration.who-am-i");
        var resource = CreateAgentResource("web-agent") with
        {
            Metadata = CreateAgentResource("web-agent").Metadata with { Namespace = @namespace },
            Definition = CreateAgentResource("web-agent").Definition with
            {
                ModelProfile = new ResourceReference("reasoning-shared", ResourceScopeRef.Instance, new ResourceNamespace("shared.models")),
                InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
                InputSchemaBinding = new SchemaBinding
                {
                    Reference = new SchemaVersionReference
                    {
                        Name = "agent-request",
                        Version = "1.0.0",
                        Namespace = new("shared.schemas"),
                        ScopeRef = ResourceScopeRef.Workspace(Guid.Parse("11111111-1111-1111-1111-111111111111"))
                    }
                }
            }
        };
        var requestedPaths = new List<string>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requestedPaths.Add(request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri.AbsolutePath == "/api/agents"
                    ? JsonContent.Create(new PagedResponse<AgentResource>([resource], null))
                    : JsonContent.Create(new PagedResponse<AgentDeployment>([], null))
            };
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ManagementApiClient(httpClient);

        var agents = await client.GetAgentsAsync(CancellationToken.None);

        CollectionAssert.Contains(requestedPaths, "/api/agents?allNamespaces=true&top=1000");
        CollectionAssert.Contains(requestedPaths, "/api/deployments?top=1000");
        Assert.HasCount(1, agents);
        Assert.AreEqual(@namespace, agents[0].Namespace);
        Assert.AreEqual(new ResourceNamespace("shared.models"), agents[0].ModelProfileNamespace);
        Assert.AreEqual(ResourceScopeRef.Instance, agents[0].ModelProfileScopeRef);
        Assert.AreEqual("/modelprofiles/reasoning-shared?namespace=shared.models&scopeRef=%2Finstance", ConsoleResourceUrls.ModelProfile(agents[0].ModelProfileAddress, agents[0].ModelProfileScopeRef));
        Assert.AreEqual("object", agents[0].InputSchema?.GetProperty("type").GetString());
        Assert.AreEqual(resource.Definition.InputSchemaBinding.Reference, agents[0].InputSchemaReference);
        Assert.AreEqual("/namespaces/agentstration.who-am-i/agents/web-agent", agents[0].DetailsUrl);
    }

    [TestMethod]
    public async Task ManagementClientListsDesignerAgentsInTheExplicitFlowContext()
    {
        var scope = ResourceScopeRef.Tenant(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
        var contexts = new List<string>();
        var paths = new List<string>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            contexts.Add(request.Headers.GetValues("X-Agentstration-Context").Single());
            paths.Add(request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath == "/api/agents"
                    ? JsonContent.Create(new PagedResponse<AgentResource>([], null))
                    : JsonContent.Create(new PagedResponse<AgentDeployment>([], null))
            };
        }))
        { BaseAddress = new Uri("http://localhost/") };

        _ = await new ManagementApiClient(httpClient).GetAgentsAsync(scope, default);

        CollectionAssert.AreEqual(new[] { scope.Value }, contexts);
        CollectionAssert.AreEqual(
            new[] { $"/api/agents?allNamespaces=true&top=1000&scopeRef={Uri.EscapeDataString(scope.Value)}" },
            paths);
    }

    [TestMethod]
    public async Task ManagementClientReportsTheCurrentAgentDeployment()
    {
        var updatedAt = new DateTimeOffset(2026, 8, 31, 15, 20, 0, TimeSpan.Zero);
        var agent = CreateAgentResource("web-agent") with
        {
            Generation = 4,
            Metadata = CreateAgentResource("web-agent").Metadata with { Namespace = new ResourceNamespace("engineering") }
        };
        var deployment = new AgentDeployment
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentDeployment,
            Metadata = new ResourceMetadata { Name = "web-agent--g000004", Namespace = agent.Namespace },
            AgentNamespace = agent.Namespace,
            RevisionName = "web-agent--000004",
            AgentName = agent.Metadata.Name,
            Environment = "local",
            RuntimeProfileName = "maf-builtin",
            HostingMode = AgentHostingMode.InProcess,
            DesiredState = DesiredAgentState.Running,
            ProvisioningState = ProvisioningState.Succeeded,
            OperationalState = OperationalState.Ready,
            ObservedRevisionName = "web-agent--000004",
            UpdatedAt = updatedAt
        };
        using var httpClient = new HttpClient(new StubHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath == "/api/agents"
                ? JsonContent.Create(new PagedResponse<AgentResource>([agent], null))
                : JsonContent.Create(new PagedResponse<AgentDeployment>([deployment], null))
        }))
        { BaseAddress = new Uri("http://localhost/") };

        var agents = await new ManagementApiClient(httpClient).GetAgentsAsync(default);

        Assert.HasCount(1, agents);
        Assert.AreEqual("Ready", agents[0].Runtime);
        Assert.AreEqual("web-agent--g000004", agents[0].DeploymentId);
        Assert.AreEqual("/deployments#deployment-engineering-web-agent--g000004", agents[0].DeploymentUrl);
        Assert.AreEqual(updatedAt, agents[0].LastActivity);
    }

    [TestMethod]
    public async Task ManagementClientGetsAndUpdatesAgentInItsNamespace()
    {
        var @namespace = new ResourceNamespace("agentstration.who-am-i");
        var resource = CreateAgentResource("who-am-i-judge") with
        {
            Metadata = CreateAgentResource("who-am-i-judge").Metadata with { Namespace = @namespace }
        };
        var requests = new List<(HttpMethod Method, Uri Uri)>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requests.Add((request.Method, request.RequestUri!));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(resource) };
            response.Headers.ETag = new EntityTagHeaderValue("\"stored\"");
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ManagementApiClient(httpClient);

        var actual = await client.GetAgentAsync(@namespace, resource.Metadata.Name, CancellationToken.None);
        await client.PutAgentAsync(ToRequest(resource), "\"stored\"", createOnly: false, CancellationToken.None);

        Assert.HasCount(2, requests);
        Assert.IsTrue(requests.All(request => request.Uri.AbsolutePath == "/api/namespaces/agentstration.who-am-i/agents/who-am-i-judge"));
        CollectionAssert.AreEqual(new[] { HttpMethod.Get, HttpMethod.Put }, requests.Select(request => request.Method).ToArray());
        Assert.AreEqual(@namespace, actual.Value.Namespace);
    }

    [TestMethod]
    public async Task ManagementClientSendsETagForUpdateAndDelete()
    {
        var resource = CreateAgentResource("web-agent");
        var methods = new List<(HttpMethod Method, string? IfMatch)>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            methods.Add((request.Method, request.Headers.IfMatch.FirstOrDefault()?.ToString()));
            var response = new HttpResponseMessage(request.Method == HttpMethod.Delete ? HttpStatusCode.NoContent : HttpStatusCode.OK);
            if (request.Method != HttpMethod.Delete)
            {
                response.Content = JsonContent.Create(resource);
                response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
            }
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ManagementApiClient(httpClient);

        _ = await client.PutAgentAsync(ToRequest(resource), "\"v1\"", createOnly: false, CancellationToken.None);
        await client.DeleteAgentAsync("web-agent", "\"v2\"", CancellationToken.None);

        CollectionAssert.AreEqual(new[] { (HttpMethod.Put, "\"v1\""), (HttpMethod.Delete, "\"v2\"") }, methods);
    }

    [TestMethod]
    public async Task ManagementClientExposesProblemDetailsAndConcurrencyConflict()
    {
        using var httpClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.PreconditionFailed)
        {
            Content = JsonContent.Create(new { title = "precondition_failed", detail = "The ETag is stale.", status = 412 })
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ManagementApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<AgentstrationApiException>(() => client.GetAgentAsync("web-agent", CancellationToken.None));

        Assert.IsTrue(exception.IsConcurrencyConflict);
        Assert.AreEqual("precondition_failed", exception.ProblemTitle);
        Assert.AreEqual("The ETag is stale.", exception.Message);
    }

    [TestMethod]
    public async Task ModelProvidersClientMapsProviderAndDynamicModels()
    {
        var provider = new ModelProviderResponse("provider-id", "ollama-local", new ModelProviderPropertiesResponse("Ollama local", "aep", "ollama", "ollama-extension", "default", "aspire", "available", "Ollama extension", 1));
        var model = new AvailableModelResponse("qwen3:4b", "Qwen 3 4B", "available", new ModelSpecification
        {
            Input = [ModelContentType.Text],
            Features = new ModelFeatureSpecifications
            {
                Streaming = new() { Support = ModelFeatureSupport.Native }
            }
        }, new ModelIdentity { Model = "qwen3", Version = "4b" });
        using var httpClient = new HttpClient(new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ValueResponse<AvailableModelResponse>([model])) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ValueResponse<ModelProviderResponse>([provider])) }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ModelProvidersApiClient(httpClient);

        var providers = await client.GetModelProvidersAsync(default);
        var models = await client.GetProviderModelsAsync("ollama-local", default);

        Assert.AreEqual("aspire", providers[0].Properties.RegistrationSource);
        Assert.AreEqual("qwen3:4b", models[0].Name);
        Assert.AreEqual("4b", models[0].Identity!.Version);
        CollectionAssert.AreEqual(new[] { ModelContentType.Text }, models[0].Specification.Input!.ToArray());
    }

    [TestMethod]
    public async Task ModelProvidersClientUsesTheExplicitPageContextForCatalogAndDiscovery()
    {
        var contexts = new List<string?>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            contexts.Add(request.Headers.TryGetValues(ConsoleContextHeaders.Name, out var values)
                ? values.Single()
                : null);
            object value = request.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
                ? new ValueResponse<AvailableModelResponse>([])
                : new ValueResponse<ModelProviderResponse>([]);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        }))
        {
            BaseAddress = new Uri("http://localhost/")
        };
        var client = new ModelProvidersApiClient(httpClient);

        _ = await client.GetModelProvidersAsync(ResourceScopeRef.Instance, CancellationToken.None);
        _ = await client.GetProviderModelsAsync(
            ResourceNamespace.Default,
            "ollama",
            ResourceScopeRef.Instance,
            CancellationToken.None);

        CollectionAssert.AreEqual(
            new[] { ResourceScopeRef.Instance.Value, ResourceScopeRef.Instance.Value },
            contexts);
    }

    [TestMethod]
    public async Task ModelProvidersClientRefreshesExactNamespacedProvider()
    {
        string? path = null;
        HttpMethod? method = null;
        var expected = new ModelProviderStatusResponse("ollama/local", "unknown", DateTimeOffset.MinValue, null);
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            path = request.RequestUri!.PathAndQuery;
            method = request.Method;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(expected) };
        }))
        { BaseAddress = new Uri("http://localhost/") };

        var result = await new ModelProvidersApiClient(httpClient).RefreshProviderModelsAsync(
            new ResourceNamespace("shared.models"), "ollama/local", default);

        Assert.AreEqual(HttpMethod.Post, method);
        Assert.AreEqual("/api/modelproviders/ollama%2Flocal/models/refresh?resourceNamespace=shared.models", path);
        Assert.AreEqual(expected, result);
    }

    [TestMethod]
    public async Task ModelsClientReadsExactNamespacedResourceAndPreservesEtag()
    {
        var resource = new ModelResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ModelResourceKinds.Model,
            Metadata = new ResourceMetadata { Name = "foundry.gpt-5-deadbeef", Namespace = new("shared.models") },
            Generation = 2,
            Definition = new ModelProperties
            {
                DisplayName = "GPT-5",
                Provider = new ResourceReference("foundry", @namespace: new("shared.models")),
                ProviderUid = Guid.NewGuid(),
                ExternalId = "gpt-5",
                ProviderStatus = "available",
                Specification = new ModelSpecification(),
                Observation = new ModelObservation
                {
                    FirstObservedAt = DateTimeOffset.UnixEpoch,
                    LastObservedAt = DateTimeOffset.UnixEpoch,
                    LastAttemptedAt = DateTimeOffset.UnixEpoch
                }
            }
        };
        string? requestedPath = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requestedPath = request.RequestUri!.PathAndQuery;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(resource) };
            response.Headers.ETag = new EntityTagHeaderValue("\"model-v2\"");
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };

        var snapshot = await new ModelsApiClient(httpClient).GetModelAsync(resource.Namespace, resource.Name, default);

        Assert.AreEqual("/api/models/foundry.gpt-5-deadbeef?resourceNamespace=shared.models", requestedPath);
        Assert.AreEqual("\"model-v2\"", snapshot.ETag);
        Assert.AreEqual("gpt-5", snapshot.Value.Definition.ExternalId);
        Assert.AreEqual("/models/foundry.gpt-5-deadbeef?namespace=shared.models", ConsoleResourceUrls.Model(
            ResourceAddress.Create(resource.Namespace, resource.Kind, resource.Name)));
    }

    [TestMethod]
    public void DiscoveredModelLinksCarryTheOwnerContextBeforeInteractiveNavigationStarts()
    {
        var address = ResourceAddress.Create(new ResourceNamespace("shared.models"), ModelResourceKinds.Model, "provider.model");
        Assert.AreEqual("/models/provider.model?namespace=shared.models&context=%2Finstance",
            ConsoleResourceUrls.Model(address, ResourceScopeRef.Instance));
        Assert.AreEqual("/models/provider.model?context=%2Finstance",
            ConsoleResourceUrls.Model(address with { Namespace = ResourceNamespace.Default }, ResourceScopeRef.Instance));
    }

    [TestMethod]
    public async Task SourceProvidersClientPreservesNamespaceAndETag()
    {
        var scopeRef = ResourceScopeRef.Tenant(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
        var provider = new SourceProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SourceResourceKinds.SourceProvider,
            Metadata = new ResourceMetadata { Name = "git-local", Namespace = new("platform.sources") },
            ScopeRef = scopeRef,
            Definition = new SourceProviderProperties { DisplayName = "Git", Extension = new("git-extension", scopeRef), ContributionId = "git" }
        };
        var requests = new List<(HttpMethod Method, string Path, string? IfMatch)>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Headers.IfMatch.FirstOrDefault()?.ToString()));
            var response = new HttpResponseMessage(request.Method == HttpMethod.Delete ? HttpStatusCode.NoContent : HttpStatusCode.OK);
            if (request.Method != HttpMethod.Delete) { response.Content = JsonContent.Create(provider); response.Headers.ETag = new("\"v2\""); }
            return response;
        }))
        {
            BaseAddress = new("http://localhost/")
        };
        var client = new SourceProvidersApiClient(httpClient);

        _ = await client.UpdateSourceProviderAsync(scopeRef, provider.Namespace, provider.Name, new(provider.Definition), "\"v1\"", default);
        await client.DeleteSourceProviderAsync(scopeRef, provider.Namespace, provider.Name, "\"v2\"", default);

        CollectionAssert.AreEqual(new[]
        {
            (HttpMethod.Put, "/api/sourceproviders/git-local?resourceNamespace=platform.sources&scopeRef=%2Ftenants%2Faaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "\"v1\""),
            (HttpMethod.Delete, "/api/sourceproviders/git-local?resourceNamespace=platform.sources&scopeRef=%2Ftenants%2Faaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "\"v2\"")
        }, requests);
    }

    [TestMethod]
    public async Task ModelManagementClientsPreserveNamespaceInResourceRequests()
    {
        var requests = new List<string>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            object response = request.RequestUri.AbsolutePath switch
            {
                var path when path.Contains("modelproviders", StringComparison.Ordinal) => new ValueResponse<AvailableModelResponse>([]),
                var path when path.Contains("modelprofiles", StringComparison.Ordinal) => new ModelProfileUsagesResponse([], 0),
                _ => new RuntimeProfileUsagesResponse([], 0)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var resourceNamespace = new ResourceNamespace("team-a");

        _ = await new ModelProvidersApiClient(httpClient).GetProviderModelsAsync(resourceNamespace, "shared", default);
        _ = await new ModelProfilesApiClient(httpClient).GetModelProfileUsagesAsync(resourceNamespace, "shared", default);
        _ = await new RuntimeProfilesApiClient(httpClient).GetRuntimeProfileUsagesAsync(resourceNamespace, "shared", default);

        CollectionAssert.AreEqual(new[]
        {
            "/api/modelproviders/shared/models?resourceNamespace=team-a",
            "/api/modelprofiles/shared/usages?resourceNamespace=team-a",
            "/api/runtimeprofiles/shared/usages?resourceNamespace=team-a"
        }, requests);
    }

    [TestMethod]
    public async Task ModelProfileUsagesPreserveOwnerScopeAndExplicitConsultationContext()
    {
        var workspaceScope = ResourceScopeRef.Workspace(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
        string? path = null;
        string? context = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            path = request.RequestUri!.PathAndQuery;
            context = request.Headers.GetValues("X-Agentstration-Context").Single();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ModelProfileUsagesResponse([], 0))
            };
        }))
        { BaseAddress = new Uri("http://localhost/") };

        _ = await new ModelProfilesApiClient(httpClient).GetModelProfileUsagesAsync(
            ResourceNamespace.Default,
            "shared",
            ResourceScopeRef.Instance,
            workspaceScope,
            default);

        Assert.AreEqual("/api/modelprofiles/shared/usages?resourceNamespace=default&scopeRef=%2Finstance", path);
        Assert.AreEqual(workspaceScope.Value, context);
    }

    [TestMethod]
    [DataRow("shared.models", "shared.models")]
    [DataRow(null, "local.models")]
    public async Task SelectedProfilePreservesExplicitAndRelativeProviderNamespaces(string? providerNamespace, string expected)
    {
        var template = CreateModelProfile("reasoning");
        var profile = template with
        {
            Metadata = template.Metadata with { Namespace = new("local.models") },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = template.Definition with
            {
                Provider = new ResourceReference("ollama-local", ResourceScopeRef.Instance,
                    providerNamespace is null ? null : new ResourceNamespace(providerNamespace))
            }
        };
        var resolution = new ModelProfileResolutionResponse(new(profile.Name, profile.Name), null,
            new(profile.Definition.Model.Name), new(new(), new()), "unavailable", []);
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith("/resolution", StringComparison.Ordinal)
                    ? JsonContent.Create(resolution) : JsonContent.Create(profile)
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };

        var selected = await new ModelProfilesApiClient(httpClient).FindModelProfileChoiceAsync(
            profile.Namespace, profile.Name, profile.ScopeRef, default);

        Assert.IsNotNull(selected);
        Assert.AreEqual(expected, selected.Properties.Provider.Namespace);
    }

    [TestMethod]
    public async Task ModelProfilesClientPreservesETagForUpdateAndDelete()
    {
        var profile = CreateModelProfile("reasoning-default");
        var requests = new List<(HttpMethod Method, string? IfMatch)>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requests.Add((request.Method, request.Headers.IfMatch.FirstOrDefault()?.ToString()));
            var response = new HttpResponseMessage(request.Method == HttpMethod.Delete ? HttpStatusCode.NoContent : HttpStatusCode.OK);
            if (request.Method != HttpMethod.Delete) { response.Content = JsonContent.Create(profile); response.Headers.ETag = new EntityTagHeaderValue("\"v2\""); }
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ModelProfilesApiClient(httpClient);

        _ = await client.UpdateModelProfileAsync(profile.Name, new PutModelProfileRequest(profile.Definition), "\"v1\"", default);
        await client.DeleteModelProfileAsync(profile.Name, "\"v2\"", default);

        CollectionAssert.AreEqual(new[] { (HttpMethod.Put, "\"v1\""), (HttpMethod.Delete, "\"v2\"") }, requests);
    }

    [TestMethod]
    public async Task ModelProfilesClientPreservesExactScopeForHomonymousResources()
    {
        var scopeRef = ResourceScopeRef.Workspace(Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"));
        var @namespace = new ResourceNamespace("shared.models");
        var profile = CreateModelProfile("reasoning") with
        {
            Metadata = CreateModelProfile("reasoning").Metadata with { Namespace = @namespace },
            ScopeRef = scopeRef
        };
        var requests = new List<(HttpMethod Method, string Path)>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requests.Add((request.Method, request.RequestUri!.PathAndQuery));
            var response = new HttpResponseMessage(request.Method == HttpMethod.Delete ? HttpStatusCode.NoContent : HttpStatusCode.OK);
            if (request.Method != HttpMethod.Delete)
            {
                response.Content = JsonContent.Create(profile);
                response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
            }
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ModelProfilesApiClient(httpClient);

        _ = await client.GetModelProfileAsync(@namespace, profile.Name, scopeRef, default);
        _ = await client.UpdateModelProfileAsync(@namespace, profile.Name, scopeRef, new(profile.Definition), "\"v1\"", default);
        await client.DeleteModelProfileAsync(@namespace, profile.Name, scopeRef, "\"v2\"", default);

        var exactPath = "/api/modelprofiles/reasoning?resourceNamespace=shared.models&scopeRef=%2Fworkspaces%2Fcccccccc-cccc-cccc-cccc-cccccccccccc";
        CollectionAssert.AreEqual(new[]
        {
            (HttpMethod.Get, exactPath),
            (HttpMethod.Put, exactPath),
            (HttpMethod.Delete, exactPath)
        }, requests);
        Assert.AreEqual(
            "/modelprofiles/reasoning?namespace=shared.models&scopeRef=%2Fworkspaces%2Fcccccccc-cccc-cccc-cccc-cccccccccccc",
            ConsoleResourceUrls.ModelProfile(profile.Address, scopeRef));
        Assert.AreEqual(
            "/namespaces/shared.models/agents/assistant?scopeRef=%2Fworkspaces%2Fcccccccc-cccc-cccc-cccc-cccccccccccc&context=%2Fworkspaces%2Fcccccccc-cccc-cccc-cccc-cccccccccccc",
            ConsoleResourceUrls.Agent(new ResourceNamespace("shared.models"), "assistant", scopeRef, scopeRef));
        Assert.AreEqual("/modelprofiles/reasoning?context=%2Finstance&tab=usages",
            ConsoleResourceUrls.LocalReturnUrl("/modelprofiles/reasoning?context=%2Finstance&tab=usages"));
        Assert.IsNull(ConsoleResourceUrls.LocalReturnUrl("https://example.test/redirect"));
        Assert.IsNull(ConsoleResourceUrls.LocalReturnUrl("//example.test/redirect"));
        using var contextClient = new HttpClient();
        ConsoleContextHeaders.Apply(contextClient, scopeRef.Value);
        Assert.AreEqual(scopeRef.Value,
            contextClient.DefaultRequestHeaders.GetValues(ConsoleContextHeaders.Name).Single());
    }

    [TestMethod]
    public void ModelProfilePickerFilteringCoversNameProviderAndModelAndRejectsInvalidProfiles()
    {
        var ready = Summary("reasoning-default", "ollama-local", "qwen3:4b", "ready");
        var invalid = Summary("broken", "remote-provider", "missing", "invalidConfiguration");

        Assert.HasCount(1, ModelManagementUi.FilterProfiles([ready, invalid], "qwen3"));
        Assert.HasCount(1, ModelManagementUi.FilterProfiles([ready, invalid], "remote-provider"));
        Assert.IsFalse(ModelManagementUi.IsInvalid(ready));
        Assert.IsTrue(ModelManagementUi.IsInvalid(invalid));
    }

    private sealed class MutableConsoleNavigationContext : IConsoleNavigationContext
    {
        public string? ScopeRef { get; set; }
        public string AddToUri(string uri) => uri;
    }

    [TestMethod]
    public async Task SecretsClientWritesValueThroughDedicatedEndpointAndNeverOffersReadValue()
    {
        HttpMethod? method = null;
        string? path = null;
        string? body = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            method = request.Method;
            path = request.RequestUri?.AbsolutePath;
            body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }))
        {
            BaseAddress = new Uri("http://localhost/")
        };
        var client = new SecretsApiClient(httpClient);

        await client.SetSecretValueAsync("openai-key", "sensitive-value", default);

        Assert.AreEqual(HttpMethod.Put, method);
        Assert.AreEqual("/api/secrets/openai-key/value", path);
        StringAssert.Contains(body, "sensitive-value");
        Assert.IsFalse(typeof(ISecretsClient).GetMethods().Any(value => value.Name.Contains("GetSecretValue", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SecretsClientListsVaultsAndSecretsForTheExactConsumerScope()
    {
        var paths = new List<string>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<object>()) };
        }))
        {
            BaseAddress = new Uri("http://localhost/")
        };
        var client = new SecretsApiClient(httpClient);

        await client.GetVaultsAsync(ResourceScopeRef.Instance, default);
        await client.GetSecretsAsync(ResourceScopeRef.Instance, default);

        CollectionAssert.AreEqual(new[]
        {
            "/api/vaults?consumerScopeRef=%2Finstance",
            "/api/secrets?consumerScopeRef=%2Finstance"
        }, paths);
    }

    [TestMethod]
    public async Task VaultInitializationPostsToDedicatedEndpointWithoutReturningKeyMaterial()
    {
        HttpMethod? method = null;
        string? path = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            method = request.Method;
            path = request.RequestUri?.AbsolutePath;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new VaultInitializationResponse("initialized", "C:\\data\\secrets\\master.key"))
            };
        }))
        {
            BaseAddress = new Uri("http://localhost/")
        };
        var client = new SecretsApiClient(httpClient);

        var response = await client.InitializeVaultAsync("local vault", default);

        Assert.AreEqual(HttpMethod.Post, method);
        Assert.AreEqual("/api/vaults/local%20vault/initialize", path);
        Assert.AreEqual("initialized", response.Status);
        Assert.AreEqual("C:\\data\\secrets\\master.key", response.KeyFilePath);
        CollectionAssert.AreEquivalent(
            new[] { nameof(VaultInitializationResponse.Status), nameof(VaultInitializationResponse.KeyFilePath) },
            typeof(VaultInitializationResponse).GetProperties().Select(property => property.Name).ToArray());
    }

    [TestMethod]
    public void ModelProviderEditorPersistsExtensionAndContributionReferences()
    {
        var editor = new ModelProviderEditorModel
        {
            Name = "openai",
            DisplayName = "OpenAI",
            ExtensionId = "default:openai-extension",
            ContributionId = "openai"
        };

        var properties = editor.ToProperties();

        Assert.AreEqual("openai-extension", properties.Extension.Name);
        Assert.IsNull(properties.Extension.Namespace);
        Assert.AreEqual("openai", properties.ContributionId);
    }

    [TestMethod]
    public void SecretEditorBuildsAValidIdentifierFromDisplayName()
    {
        Assert.AreEqual("cle-openai-production", SecretEditorModel.IdentifierFromDisplayName("  Clé OpenAI — Production  "));
        Assert.AreEqual("github-token", SecretEditorModel.IdentifierFromDisplayName("GitHub___Token"));
        Assert.AreEqual(string.Empty, SecretEditorModel.IdentifierFromDisplayName("---"));
    }

    [TestMethod]
    public void ModelProfileEditorPersistsOnlyProviderReferenceModelAndSupportedOptions()
    {
        var editor = new ModelProfileEditorModel
        {
            Name = "reasoning-default",
            DisplayName = "Default reasoning",
            ProviderName = "ollama-local",
            ModelName = "qwen3:4b",
            Temperature = 0.2,
            MaxOutputTokens = 1000
        };

        var request = editor.ToCreateRequest();

        Assert.AreEqual("ollama-local", request.Properties.Provider.Name);
        Assert.AreEqual("qwen3:4b", request.Properties.Model.Name);
        Assert.AreEqual(0.2, request.Properties.Generation.Temperature);
    }

    [TestMethod]
    public async Task AgentsModelClientUsesAgentResolutionEndpoint()
    {
        Uri? requested = null;
        var response = new AgentModelResponse(
            new DeclaredAgentModelResponse(new ModelProfileIdentityResponse("profile-id", "reasoning-default", "Default reasoning")),
            new ResolvedAgentModelResponse(new ModelProviderReferenceResponse("provider-id", "ollama-local", "Ollama local", "ollama", "available"), new ModelReferenceResponse("qwen3:4b", "available"), new EffectiveModelOptionsResponse(new ModelGenerationOptions { Temperature = 0.2, MaxOutputTokens = 1000 }, new ModelReasoningOptions())),
            "ready", []);
        using var httpClient = new HttpClient(new StubHandler(request => { requested = request.RequestUri; return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) }; })) { BaseAddress = new Uri("http://localhost/") };

        var actual = await new AgentsModelApiClient(httpClient).GetAgentModelResolutionAsync("sql-expert", default);

        Assert.AreEqual("qwen3:4b", actual.Resolved.Model.Name);
        Assert.AreEqual("/api/agents/sql-expert/model", requested!.PathAndQuery);
    }

    [TestMethod]
    public async Task AgentsModelClientKeepsTheAgentNamespace()
    {
        Uri? requested = null;
        var response = new AgentModelResponse(
            new DeclaredAgentModelResponse(new ModelProfileIdentityResponse("reasoning", "reasoning", Namespace: "shared.models")),
            new ResolvedAgentModelResponse(null, new ModelReferenceResponse("qwen3:4b"), new EffectiveModelOptionsResponse(new(), new())),
            "ready", []);
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requested = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }))
        { BaseAddress = new Uri("http://localhost/") };

        var actual = await new AgentsModelApiClient(httpClient).GetAgentModelResolutionAsync(new ResourceNamespace("agentstration.daily-life-assistant"), "concierge", default);

        Assert.AreEqual("shared.models", actual.Declared.ModelProfile.Namespace);
        Assert.AreEqual("/api/namespaces/agentstration.daily-life-assistant/agents/concierge/model", requested!.AbsolutePath);
    }

    [TestMethod]
    [DataRow("default")]
    [DataRow("team.agents")]
    public async Task AgentModelClientKeepsTheExactDefinitionOwner(string namespaceValue)
    {
        Uri? requested = null;
        var owner = ResourceScopeRef.Tenant(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
        var response = new AgentModelResponse(new(new("reasoning", "reasoning")), new(null, new("local-model"), new(new(), new())), "ready", []);
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requested = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }))
        { BaseAddress = new Uri("http://localhost/") };
        await new AgentsModelApiClient(httpClient).GetAgentModelResolutionAsync(new(namespaceValue), "concierge", owner, default);
        var expectedPath = namespaceValue == "default" ? "/api/agents/concierge/model" : $"/api/namespaces/{namespaceValue}/agents/concierge/model";
        Assert.AreEqual(expectedPath + "?scopeRef=" + Uri.EscapeDataString(owner.Value), requested!.PathAndQuery);
    }

    [TestMethod]
    public void AgentEditorMarksOnlyAnEffectiveModelProfileChange()
    {
        var model = new AgentEditorModel
        {
            ModelProfileName = "default-reasoning",
            ModelProfileNamespace = "default"
        };
        var current = Summary("default-reasoning", "ollama-local", "qwen3:1.7b", "available");
        var namespaced = current with { Namespace = "shared.models" };

        Assert.IsFalse(model.SelectModelProfile(current));
        Assert.IsTrue(model.SelectModelProfile(namespaced));
        Assert.AreEqual("shared.models", model.ModelProfileNamespace);
    }

    [TestMethod]
    public async Task ManagementClientMapsPersistedAgentDeploymentsWithoutInventedMetrics()
    {
        var updatedAt = new DateTimeOffset(2026, 8, 21, 9, 30, 0, TimeSpan.Zero);
        var deployment = new AgentDeployment
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentDeployment,
            Metadata = new ResourceMetadata { Name = "sql-expert--g000007", Namespace = new ResourceNamespace("engineering") },
            RevisionName = "sql-expert--000007",
            AgentName = "sql-expert",
            Environment = "local",
            RuntimeProfileName = "maf-default",
            HostingMode = AgentHostingMode.InProcess,
            DesiredState = DesiredAgentState.Running,
            ProvisioningState = ProvisioningState.Succeeded,
            OperationalState = OperationalState.Ready,
            ObservedRevisionName = "sql-expert--000007",
            UpdatedAt = updatedAt
        };
        using var httpClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new PagedResponse<AgentDeployment>([deployment], null))
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ManagementApiClient(httpClient);

        var actual = await client.GetDeploymentsAsync(default);

        Assert.HasCount(1, actual);
        Assert.AreEqual("sql-expert--g000007", actual[0].Id);
        Assert.AreEqual("engineering", actual[0].Namespace);
        Assert.AreEqual("Ready", actual[0].Status);
        Assert.AreEqual("maf-default", actual[0].RuntimeProfile);
        Assert.AreEqual(updatedAt, actual[0].UpdatedAt);
    }

}
