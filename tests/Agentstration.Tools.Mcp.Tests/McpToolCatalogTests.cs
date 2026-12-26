using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Web.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class McpToolCatalogTests
{
    private static readonly ResourceScopeRef WorkspaceScope = ResourceScopeRef.Workspace(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    [TestMethod]
    public async Task AepRegistrationResolutionFailsClosedForMissingDisabledOrMismatchedScope()
    {
        var provider = AepProvider();
        var registration = Registration();
        var sibling = ResourceScopeRef.Workspace(Guid.Parse("22222222-2222-2222-2222-222222222222"));

        await AssertResolutionCodeAsync(provider, null, "extension_unavailable");
        await AssertResolutionCodeAsync(provider, registration with { Definition = registration.Definition with { Enabled = false } }, "extension_disabled");
        await AssertResolutionCodeAsync(provider, registration with { ScopeRef = sibling }, "extension_unavailable");
        var mismatched = provider with
        {
            Definition = provider.Definition with { Aep = new() { Extension = new(registration.Name, sibling, registration.Namespace) } }
        };
        await AssertResolutionCodeAsync(mismatched, null, "extension_scope_mismatch");

        static async Task AssertResolutionCodeAsync(ToolProviderResource candidate, ExtensionRegistrationResource? stored, string expected)
        {
            var resolver = new ResourceAepExtensionRegistrationResolver(RegistrationStore(stored));
            var error = await Assert.ThrowsAsync<ToolResolutionException>(async () => await resolver.ResolveAsync(candidate, default));
            Assert.AreEqual(expected, error.Code);
        }
    }

    [TestMethod]
    public async Task AepDiscoverySurfacesAuthenticationFailure()
    {
        var provider = AepProvider();
        var registration = Registration();
        registration = registration with
        {
            Definition = registration.Definition with
            {
                AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
                Credential = new("utilities-token", WorkspaceScope)
            }
        };
        var credential = new SecretReference(new ResourceAddress(registration.Namespace, "Secret", "utilities-token"), WorkspaceScope);
        var consumer = new SecretResolutionContext(WorkspaceScope, registration.Address);
        var secrets = new Mock<ISecretResolver>(MockBehavior.Strict);
        secrets.Setup(x => x.ResolveAsync(credential, consumer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ResolvedSecret(credential.Address, new ResourceAddress(registration.Namespace, "Vault", "test"),
                new SecretValue("rejected-token"u8.ToArray())));
        var adapter = Adapter(RegistrationStore(registration), secrets.Object);

        var exception = await Assert.ThrowsAsync<AepProtocolException>(async () => await adapter.DiscoverAsync(provider, default));

        Assert.AreEqual("authentication_failed", exception.Code);
    }

    [TestMethod]
    [DataRow(0, 1, 1)]
    [DataRow(1, 1, 2)]
    [DataRow(1, 2, 2)]
    [DataRow(2, 2, 3)]
    public async Task AepDescriptorDiscoveryRespectsTheConfiguredRetryCount(int retries, int timeouts, int expectedRequests)
    {
        var registration = Registration();
        var extension = new ResolvedAepExtension(registration, null);
        using var handler = new DescriptorTransport(registration.Definition.ExpectedExtensionId!, timeouts);
        var policy = new AepDescriptorDiscovery(() => throw new AssertFailedException("Use the Tool transport for discovery."),
            new() { RetryCount = retries });
        var transport = new AepMcpTransport(handler, NullLoggerFactory.Instance, descriptorDiscovery: policy);
        using var discovery = transport.BeginDiscoveryOperation(default);

        if (timeouts < expectedRequests)
        {
            var manifest = await transport.DiscoverAsync(extension, registration.Definition.ExpectedExtensionId, default);
            Assert.AreEqual(registration.Definition.ExpectedExtensionId, manifest.Extension.Id);
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<AepProtocolException>(() =>
                transport.DiscoverAsync(extension, registration.Definition.ExpectedExtensionId, default));
            Assert.AreEqual("aep_discovery_timeout", error.Code);
        }
        Assert.AreEqual(expectedRequests, handler.Requests);
    }

    [TestMethod]
    public async Task AepDescriptorDiscoveryAppliesTheTimeoutToEveryAttempt()
    {
        var registration = Registration();
        using var handler = new DescriptorTransport(registration.Definition.ExpectedExtensionId!, 0, waitForTimeout: true);
        var policy = new AepDescriptorDiscovery(() => new HttpClient(handler, disposeHandler: false), new() { Timeout = TimeSpan.FromMilliseconds(25) });
        var transport = new AepMcpTransport(handler, NullLoggerFactory.Instance, descriptorDiscovery: policy);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => transport.DiscoverAsync(new(registration, null),
            registration.Definition.ExpectedExtensionId, deadline.Token, TimeSpan.FromSeconds(90)));
        Assert.AreEqual("aep_discovery_timeout", error.Code);
        Assert.AreEqual(2, handler.Requests);
    }

    [TestMethod]
    public async Task AepDescriptorDiscoveryDoesNotRetryCallerCancellation()
    {
        var registration = Registration();
        using var cancellation = new CancellationTokenSource();
        using var handler = new DescriptorTransport(registration.Definition.ExpectedExtensionId!, 1, cancellation.Cancel);
        var policy = new AepDescriptorDiscovery(() => new HttpClient(handler, disposeHandler: false), new());
        var transport = new AepMcpTransport(handler, NullLoggerFactory.Instance, descriptorDiscovery: policy);

        await Assert.ThrowsAsync<OperationCanceledException>(() => transport.DiscoverAsync(new(registration, null),
            registration.Definition.ExpectedExtensionId, cancellation.Token));
        Assert.AreEqual(1, handler.Requests);
    }

    [TestMethod]
    public async Task ToolInvokerUsesExactExecutionPinsAndRejectsStaleMaterial()
    {
        var providerUid = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var toolUid = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var provider = Provider() with { ScopeRef = WorkspaceScope, Uid = providerUid, Generation = 3 };
        var tool = Tool(provider.Name) with
        {
            ScopeRef = WorkspaceScope,
            Uid = toolUid,
            Generation = 5,
            Definition = Tool(provider.Name).Definition with
            {
                Provider = new ResourceReference(provider.Name, WorkspaceScope, provider.Namespace)
            }
        };
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        store.Setup(x => x.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(WorkspaceScope, tool.Namespace, tool.Kind, tool.Name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResource<ToolResource>(tool, "test", DateTimeOffset.UnixEpoch));
        store.Setup(x => x.GetExactAsync<ToolProviderResource>(ScopedResourceAddress.Create(WorkspaceScope, provider.Namespace, provider.Kind, provider.Name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResource<ToolProviderResource>(provider, "test", DateTimeOffset.UnixEpoch));
        var invoker = new McpToolInvoker(store.Object, Adapter(store.Object));
        var context = new ToolExecutionContext
        {
            ToolCallId = "call-1",
            InvocationId = "invocation-1",
            ToolId = tool.Name,
            ToolNamespace = tool.Namespace,
            ToolScopeRef = WorkspaceScope,
            ToolUid = toolUid,
            ToolGeneration = 5,
            ToolName = tool.Definition.ExternalId!,
            ToolProviderId = provider.Name,
            ToolProviderNamespace = provider.Namespace,
            ToolProviderScopeRef = WorkspaceScope,
            ToolProviderUid = providerUid,
            ToolProviderGeneration = 3,
            ExternalToolId = tool.Definition.ExternalId,
            Arguments = JsonSerializer.SerializeToElement(new { })
        };

        await invoker.ValidateAsync(context, default);
        var exception = await Assert.ThrowsAsync<ToolResolutionException>(async () =>
            await invoker.ValidateAsync(context with { ToolGeneration = 4 }, default));

        Assert.AreEqual("tool_stale", exception.Code);
    }

    [TestMethod]
    public async Task StreamableHttpMapsTheSelectedToolArgumentsAndPreservesStructuredOutput()
    {
        using var transport = new ScriptedMcpTransport();
        var provider = Provider();
        var adapter = Adapter(RegistrationStore(null), transport: transport);

        var result = await adapter.InvokeAsync(provider, Tool(provider.Name),
            JsonSerializer.SerializeToElement(new { query = "inventory", limit = 2 }), default);

        var request = await transport.Call.Task;
        Assert.AreEqual("sample_tool", request.GetProperty("name").GetString());
        var arguments = request.GetProperty("arguments");
        Assert.AreEqual("inventory", arguments.GetProperty("query").GetString());
        Assert.AreEqual(2, arguments.GetProperty("limit").GetInt32());
        Assert.IsNotNull(result);
        Assert.AreEqual(2, result.Value.GetProperty("structuredContent").GetProperty("count").GetInt32());
    }

    [TestMethod]
    public async Task StreamableHttpPropagatesTheGovernedInvocationCancellation()
    {
        using var transport = new ScriptedMcpTransport(waitForCancellation: true);
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(watchdog.Token);
        var provider = Provider();
        var adapter = Adapter(RegistrationStore(null), transport: transport);
        var invocation = adapter.InvokeAsync(provider, Tool(provider.Name), null, cancellation.Token).AsTask();
        try
        {
            await transport.Call.Task.WaitAsync(watchdog.Token);
        }
        finally
        {
            await cancellation.CancelAsync();
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => invocation);
        await transport.Cancelled.Task.WaitAsync(watchdog.Token);
    }

    private sealed class ScriptedMcpTransport(bool waitForCancellation = false) : HttpMessageHandler, IHttpMessageHandlerFactory
    {
        public TaskCompletionSource<JsonElement> Call { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpMessageHandler CreateHandler(string name) => this;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var message = document.RootElement;
            var method = message.GetProperty("method").GetString();
            if (method is "notifications/initialized" or "notifications/cancelled")
                return new(HttpStatusCode.Accepted);
            if (method == "server/discover")
                return JsonResponse(new
                {
                    jsonrpc = "2.0",
                    id = message.GetProperty("id"),
                    error = new { code = -32601, message = "Fixture uses the initialize handshake." }
                });
            var parameters = message.TryGetProperty("params", out var value) ? value : default;
            if (method == "tools/call")
            {
                Call.TrySetResult(parameters.Clone());
                if (waitForCancellation)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                    finally { if (cancellationToken.IsCancellationRequested) Cancelled.TrySetResult(); }
                }
            }

            object result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = parameters.GetProperty("protocolVersion").GetString(),
                    serverInfo = new { name = "fixture", version = "1" },
                    capabilities = new { tools = new { } }
                },
                "tools/list" => new { tools = new[] { new { name = "sample_tool", inputSchema = new { type = "object" } } } },
                "tools/call" => new { content = Array.Empty<object>(), structuredContent = new { count = 2 } },
                _ => throw new AssertFailedException($"Unexpected MCP message: {method}")
            };
            return JsonResponse(new { jsonrpc = "2.0", id = message.GetProperty("id"), result });
        }

        private static HttpResponseMessage JsonResponse<T>(T body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
    }

    private static ToolProviderAdapter Adapter(IResourceStore store, ISecretResolver? secrets = null, IHttpMessageHandlerFactory? transport = null) =>
        new(new ResourceAepExtensionRegistrationResolver(store, secrets),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            transport ?? new RejectedTransport(), NullLoggerFactory.Instance);

    private static IResourceStore RegistrationStore(ExtensionRegistrationResource? stored)
    {
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        var requested = ScopedResourceAddress.Create(WorkspaceScope, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, "utilities-extension");
        var record = stored?.ScopeRef == WorkspaceScope ? new StoredResource<ExtensionRegistrationResource>(stored, "test", DateTimeOffset.UnixEpoch) : null;
        store.Setup(x => x.GetExactAsync<ExtensionRegistrationResource>(requested, It.IsAny<CancellationToken>())).ReturnsAsync(record);
        return store.Object;
    }

    private static ToolProviderResource AepProvider() => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolProvider,
        Metadata = new() { Name = "utilities" },
        ScopeRef = WorkspaceScope,
        Definition = new()
        {
            DisplayName = "Utilities",
            ProviderType = ToolProviderType.Aep,
            Aep = new() { Extension = new("utilities-extension", WorkspaceScope, ResourceNamespace.Default) }
        }
    };

    private static ExtensionRegistrationResource Registration() => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ExtensionKinds.ExtensionRegistration,
        Metadata = new() { Name = "utilities-extension" },
        ScopeRef = WorkspaceScope,
        Definition = new()
        {
            DisplayName = "Utilities",
            Endpoint = new Uri("http://extension/"),
            ExpectedExtensionId = "Agentstration.Extensions.Utilities",
            Enabled = true,
            EnrollmentMode = AepEnrollmentMode.PairingCode
        }
    };

    private static ToolProviderResource Provider() => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolProvider,
        Metadata = new ResourceMetadata { Name = "local" },
        Definition = new ToolProviderProperties { DisplayName = "Local MCP", ProviderType = ToolProviderType.Mcp, Mcp = new McpToolProviderConfiguration { Transport = McpToolProviderTransport.StreamableHttp, Endpoint = new Uri("http://localhost/mcp") } }
    };

    private static ToolResource Tool(string providerId) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.Tool,
        Metadata = new ResourceMetadata { Name = "local.sample_tool" },
        Definition = new ToolResourceProperties
        {
            DisplayName = "List workspaces",
            Provider = new ResourceReference(providerId),
            ExternalId = "sample_tool",
            Enabled = true,
            Discovery = new ToolDiscoveryState { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch },
            Schema = new ToolSchema { Input = JsonSerializer.SerializeToElement(new { type = "object" }) }
        }
    };

    private sealed class RejectedTransport : HttpMessageHandler, IHttpMessageHandlerFactory
    {
        public HttpMessageHandler CreateHandler(string name) => this;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(
                    "{\"error\":{\"code\":\"authentication_failed\",\"message\":\"A valid AEP workload credential is required.\"}}",
                    Encoding.UTF8,
                    "application/json")
            });
    }

    private sealed class DescriptorTransport(string extensionId, int timeouts, Action? cancel = null, bool waitForTimeout = false)
        : HttpMessageHandler, IHttpMessageHandlerFactory
    {
        public int Requests { get; private set; }
        public HttpMessageHandler CreateHandler(string name) => this;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(AepProtocol.DiscoveryPath, request.RequestUri!.AbsolutePath);
            Requests++;
            if (waitForTimeout) return new TaskCompletionSource<HttpResponseMessage>().Task.WaitAsync(cancellationToken);
            if (Requests <= timeouts)
            {
                cancel?.Invoke();
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("HTTP request timed out.", new TimeoutException()));
            }
            var manifest = new AepManifest(AepProtocol.Version, new(extensionId, "Utilities", "1.0.0"),
                new Dictionary<string, AepCapabilityDescriptor>(), new([]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(manifest, options: AepProtocol.JsonOptions) });
        }
    }
}
