using System.Net;
using System.Text;
using System.Text.Json;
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

    private static ToolProviderAdapter Adapter(IResourceStore store, ISecretResolver? secrets = null) =>
        new(new ResourceAepExtensionRegistrationResolver(store, secrets),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new RejectedTransport(), NullLoggerFactory.Instance);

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
}
