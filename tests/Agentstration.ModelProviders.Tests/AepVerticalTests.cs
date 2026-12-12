using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Parameters;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;

namespace Agentstration.ModelProviders.Tests;

[TestClass]
public sealed class AepVerticalTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void ContractsRoundTripWithProtocolVersionAndExtensibleContent()
    {
        var descriptor = new AepManifest(
            AepProtocol.Version,
            new("extension.test", "Test", "1.2.3"),
            new Dictionary<string, AepCapabilityDescriptor>(),
            new([new("test", "Test provider", new(Tools: true, ModelDiscovery: true))]));

        var json = JsonSerializer.Serialize(descriptor, AepProtocol.JsonOptions);
        var roundTrip = JsonSerializer.Deserialize<AepManifest>(json, AepProtocol.JsonOptions);

        Assert.IsNotNull(roundTrip);
        Assert.AreEqual(AepProtocol.Version, roundTrip.ProtocolVersion);
        Assert.IsTrue(roundTrip.Contributions.ModelProviders[0].Capabilities.Tools);
        StringAssert.Contains(json, "modelProviders");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DescriptorSupportsMultipleMcpServersAndSchemaFreeToolMappings()
    {
        var descriptor = new AepManifest(
            AepProtocol.Version,
            new("extension.tools", "Tools", "1.0.0"),
            new Dictionary<string, AepCapabilityDescriptor>(),
            new([], [new("search", "Search", new("primary", "search_docs"), "Search documents")]),
            new([new("primary", "/mcp"), new("remote", "https://tools.example/mcp")]));

        var json = JsonSerializer.Serialize(descriptor, AepProtocol.JsonOptions);
        var errors = AepDescriptorValidator.Validate(descriptor);

        Assert.IsEmpty(errors);
        Assert.AreEqual(new Uri("http://extension/mcp"), AepDescriptorValidator.ResolveMcpEndpoint(new Uri("http://extension"), descriptor.Mcp!.Servers[0]));
        Assert.IsFalse(json.Contains("inputSchema", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("outputSchema", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DescriptorRejectsUnknownMcpServerAndMalformedEndpoint()
    {
        var descriptor = new AepManifest(
            AepProtocol.Version,
            new("extension.tools", "Tools", "1.0.0"),
            new Dictionary<string, AepCapabilityDescriptor>(),
            new([], [new("search", "Search", new("missing", "search_docs"))]),
            new([new("primary", "ftp://invalid/mcp")]));

        var errors = AepDescriptorValidator.Validate(descriptor);

        Assert.HasCount(2, errors);
        Assert.IsTrue(errors.Any(value => value.Contains("HTTP(S)", StringComparison.Ordinal)));
        Assert.IsTrue(errors.Any(value => value.Contains("unknown MCP server", StringComparison.Ordinal)));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ClientRejectsIncompatibleProtocol()
    {
        var descriptor = new AepManifest("2.0", new("x", "x", "1"), new Dictionary<string, AepCapabilityDescriptor>(), new([]));
        using var httpClient = new HttpClient(new StaticHandler(HttpStatusCode.OK, JsonSerializer.Serialize(descriptor, AepProtocol.JsonOptions))) { BaseAddress = new Uri("http://extension") };

        var exception = await Assert.ThrowsAsync<AepProtocolException>(() => new AepClient(httpClient).DiscoverAsync());

        Assert.AreEqual("protocol_incompatible", exception.Code);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void GenericModelProviderResolverUsesAepFallbackForContributionIds()
    {
        using var client = new HttpClient(new StaticHandler(HttpStatusCode.OK, string.Empty));
        var aep = new AepModelProvider(new FixedHttpClientFactory(client));
        var resolver = new ModelProviderResolver([aep]);

        Assert.AreSame(aep, resolver.GetRequiredProvider("ollama"));
        Assert.AreSame(aep, resolver.GetRequiredProvider("llamacpp"));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ScopedAepCredentialIsResolvedForEveryRequestAndRotatesWithoutConfigurationChanges()
    {
        var resolver = new MutableSecretResolver("first-token");
        var handler = new CredentialRecordingHandler("extension.test");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://extension.test/") };
        var provider = new AepModelProvider(new FixedHttpClientFactory(httpClient), resolver);
        var configuration = AuthenticatedConfiguration("extension.test");

        _ = await provider.ListModelsAsync(configuration);
        resolver.Token = "second-token";
        _ = await provider.ListModelsAsync(configuration);

        CollectionAssert.AreEqual(
            new[]
            {
                "Bearer first-token", "Bearer first-token", "Bearer first-token",
                "Bearer second-token", "Bearer second-token", "Bearer second-token"
            },
            handler.Authorizations);
        Assert.AreEqual(6, resolver.ResolutionCount);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task EnrolledExtensionInspectionUsesItsScopedCredential()
    {
        var resolver = new MutableSecretResolver("enrollment-token");
        var handler = new CredentialRecordingHandler("extension.enrolled");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://extension.test/") };
        var provider = new AepModelProvider(new FixedHttpClientFactory(httpClient), resolver);
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var registration = new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionRegistration,
            Metadata = new ResourceMetadata { Name = "paired-extension" },
            ScopeRef = scope,
            Definition = new ExtensionRegistrationProperties
            {
                DisplayName = "Paired extension",
                Endpoint = httpClient.BaseAddress!,
                ExpectedExtensionId = "extension.enrolled",
                AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
                EnrollmentMode = Agentstration.Extensions.Contracts.AepEnrollmentMode.PairingCode,
                Credential = new ResourceReference("enrollment-secret", scope)
            }
        };

        var inspection = await provider.InspectAsync(registration);

        Assert.AreEqual("available", inspection.Status);
        Assert.HasCount(2, handler.Authorizations);
        Assert.IsTrue(handler.Authorizations.All(value => value == "Bearer enrollment-token"));
        Assert.AreEqual(2, resolver.ResolutionCount);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task MissingScopedCredentialFailsBeforeDiscoveryIsSent()
    {
        var resolver = new MutableSecretResolver(null);
        var handler = new CredentialRecordingHandler("extension.test");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://extension.test/") };
        var provider = new AepModelProvider(new FixedHttpClientFactory(httpClient), resolver);

        var exception = await Assert.ThrowsAsync<AepProtocolException>(() =>
            provider.ListModelsAsync(AuthenticatedConfiguration("extension.test")).AsTask());

        Assert.AreEqual("credential_unavailable", exception.Code);
        Assert.IsEmpty(handler.Authorizations);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ConcurrentExtensionsKeepScopedCredentialsSeparated()
    {
        var resolver = new NamedSecretResolver(new Dictionary<string, string>
        {
            ["first-secret"] = "first-token",
            ["second-secret"] = "second-token"
        });
        var firstHandler = new CredentialRecordingHandler("extension.first");
        var secondHandler = new CredentialRecordingHandler("extension.second");
        using var firstHttp = new HttpClient(firstHandler) { BaseAddress = new Uri("https://first.test/") };
        using var secondHttp = new HttpClient(secondHandler) { BaseAddress = new Uri("https://second.test/") };
        var first = new AepModelProvider(new FixedHttpClientFactory(firstHttp), resolver);
        var second = new AepModelProvider(new FixedHttpClientFactory(secondHttp), resolver);
        var firstConfiguration = AuthenticatedConfiguration("extension.first") with
        {
            Endpoint = firstHttp.BaseAddress!,
            Credential = new ResourceReference("first-secret")
        };
        var secondConfiguration = AuthenticatedConfiguration("extension.second") with
        {
            Endpoint = secondHttp.BaseAddress!,
            Credential = new ResourceReference("second-secret")
        };

        await Task.WhenAll(
            first.ListModelsAsync(firstConfiguration).AsTask(),
            second.ListModelsAsync(secondConfiguration).AsTask());

        Assert.HasCount(3, firstHandler.Authorizations);
        Assert.HasCount(3, secondHandler.Authorizations);
        Assert.IsTrue(firstHandler.Authorizations.All(value => value == "Bearer first-token"));
        Assert.IsTrue(secondHandler.Authorizations.All(value => value == "Bearer second-token"));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ExpectedExtensionIdentityIsCheckedBeforeFunctionalRequest()
    {
        var handler = new CredentialRecordingHandler("extension.other");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://extension.test/") };
        var provider = new AepModelProvider(new FixedHttpClientFactory(httpClient));
        var configuration = AuthenticatedConfiguration("extension.expected") with
        {
            AuthenticationMode = AepTransportAuthenticationMode.None,
            Credential = null
        };

        var exception = await Assert.ThrowsAsync<AepProtocolException>(() => provider.ListModelsAsync(configuration).AsTask());

        Assert.AreEqual("extension_identity_mismatch", exception.Code);
        Assert.AreEqual(1, handler.RequestCount);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ProviderRejectsAParameterChangedToADisallowedValueBeforeInvocation()
    {
        var scope = ResourceScopeRef.Tenant(Guid.NewGuid());
        var parameter = new ParameterReference(ResourceAddress.Create(ResourceNamespace.Default, ParameterResourceKinds.Parameter,
            "authentication-mode"), scope);
        var allowed = JsonSerializer.SerializeToElement("ApiKey");
        var resolver = new MutableParameterResolver(parameter, allowed);
        using var handler = new BoundModelDiscoveryHandler(allowed);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://extension.test/") };
        var adapter = new AepModelProvider(new FixedHttpClientFactory(http), parameters: resolver);
        var configuration = new ModelProviderConfiguration
        {
            Uid = Guid.NewGuid(),
            Namespace = ResourceNamespace.Default,
            ScopeRef = scope,
            Name = "provider",
            AdapterType = AepModelProvider.AdapterType,
            ContributionId = "test",
            Extension = new("extension", scope),
            Endpoint = http.BaseAddress!,
            ValueBindings = [ModelProviderValueBinding.FromParameter("authentication", parameter)]
        };

        var first = await adapter.ListModelsAsync(configuration);
        Assert.AreEqual("test-model", first.Single().Name);
        resolver.Value = JsonSerializer.SerializeToElement("Password");
        var failure = await Assert.ThrowsExactlyAsync<ModelProviderConfigurationException>(() => adapter.ListModelsAsync(configuration).AsTask());

        Assert.Contains("bound_value_not_allowed", failure.Message);
        var expectedContext = new ParameterResolutionContext(scope, new(configuration.Namespace, ModelResourceKinds.ModelProvider, configuration.Name));
        CollectionAssert.AreEqual(new[] { (parameter, expectedContext), (parameter, expectedContext) }, resolver.Resolutions.ToArray());
        var sent = handler.Requests.Single().BoundValues!.Single();
        Assert.AreEqual("authentication", sent.RequirementId);
        Assert.AreEqual(AepBoundValueKind.Inline, sent.Kind);
        Assert.AreEqual("ApiKey", sent.InlineValue!.Value.GetString());
    }

    private static ModelProviderConfiguration AuthenticatedConfiguration(string expectedExtensionId)
    {
        var scope = ResourceScopeRef.Tenant(Guid.NewGuid());
        return new ModelProviderConfiguration
        {
            Uid = Guid.NewGuid(),
            Namespace = ResourceNamespace.Default,
            ScopeRef = scope,
            Name = "test-local",
            AdapterType = AepModelProvider.AdapterType,
            ContributionId = "test",
            Extension = new ResourceReference("test-extension", scope),
            ExtensionScopeRef = scope,
            Endpoint = new Uri("https://extension.test/"),
            ExpectedExtensionId = expectedExtensionId,
            AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
            Credential = new ResourceReference("test-secret", scope)
        };
    }

    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StaticHandler(HttpStatusCode statusCode, string content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        });
    }

    private sealed class CredentialRecordingHandler(string extensionId) : HttpMessageHandler
    {
        public List<string> Authorizations { get; } = [];
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            if (request.Headers.Authorization is { } authorization)
                Authorizations.Add(authorization.ToString());
            var value = request.RequestUri?.AbsolutePath switch
            {
                AepProtocol.DiscoveryPath => JsonSerializer.Serialize(new AepManifest(
                    AepProtocol.Version,
                    new(extensionId, "Test", "1.0.0"),
                    new Dictionary<string, AepCapabilityDescriptor>(),
                    new([new("test", "Test", new(ModelDiscovery: true))])), AepProtocol.JsonOptions),
                AepProtocol.ConfigurationPath => JsonSerializer.Serialize(new AepConfigurationCatalog([]), AepProtocol.JsonOptions),
                _ => JsonSerializer.Serialize(new[] { new AepModelDescriptor("test-model", "Test model") }, AepProtocol.JsonOptions)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(value, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class MutableSecretResolver(string? token) : ISecretResolver
    {
        public string? Token { get; set; } = token;
        public int ResolutionCount { get; private set; }

        public Task<ResolvedSecret?> ResolveAsync(
            SecretReference secret,
            SecretResolutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResolutionCount++;
            if (Token is null) return Task.FromResult<ResolvedSecret?>(null);
            var value = new SecretValue(Encoding.UTF8.GetBytes(Token));
            return Task.FromResult<ResolvedSecret?>(new ResolvedSecret(
                secret.Address,
                new ResourceAddress(secret.Address.Namespace, SecretResourceKinds.Vault, "test-vault"),
                value));
        }
    }

    private sealed class MutableParameterResolver(ParameterReference expected, JsonElement value) : IParameterResolver
    {
        public JsonElement Value { get; set; } = value;
        public List<(ParameterReference Parameter, ParameterResolutionContext Context)> Resolutions { get; } = [];

        public Task<ResolvedParameter?> ResolveAsync(ParameterReference parameter, ParameterResolutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Resolutions.Add((parameter, context));
            return Task.FromResult(parameter == expected ? new ResolvedParameter(parameter.Address, Value) : null);
        }
    }

    private sealed class BoundModelDiscoveryHandler(JsonElement allowed) : HttpMessageHandler
    {
        public List<AepBoundValuesRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == AepProtocol.DiscoveryPath)
            {
                var manifest = new AepManifest(AepProtocol.Version, new("extension.test", "Test", "1.0.0"),
                    new Dictionary<string, AepCapabilityDescriptor>
                    {
                        [AepCapabilityNames.BoundValues] = new(AepProtocol.BoundValuesCapabilityVersion)
                    },
                    new([new("test", "Test", new(ModelDiscovery: true))]), ValueRequirements:
                    [new(AepContributionKinds.ModelProvider, "test", "authentication", true, AllowedValues: [allowed])]);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(manifest, options: AepProtocol.JsonOptions) };
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual($"{AepProtocol.ModelProvidersPath}/test/models", request.RequestUri?.AbsolutePath);
            Requests.Add((await request.Content!.ReadFromJsonAsync<AepBoundValuesRequest>(AepProtocol.JsonOptions, cancellationToken))!);
            return new(HttpStatusCode.OK)
            { Content = JsonContent.Create(new[] { new AepModelDescriptor("test-model", "Test model") }, options: AepProtocol.JsonOptions) };
        }
    }

    private sealed class NamedSecretResolver(IReadOnlyDictionary<string, string> tokens) : ISecretResolver
    {
        public Task<ResolvedSecret?> ResolveAsync(
            SecretReference secret,
            SecretResolutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!tokens.TryGetValue(secret.Address.Name, out var token)) return Task.FromResult<ResolvedSecret?>(null);
            return Task.FromResult<ResolvedSecret?>(new ResolvedSecret(
                secret.Address,
                new ResourceAddress(secret.Address.Namespace, SecretResourceKinds.Vault, "test-vault"),
                new SecretValue(Encoding.UTF8.GetBytes(token))));
        }
    }

}
