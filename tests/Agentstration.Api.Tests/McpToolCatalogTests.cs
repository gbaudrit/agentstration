extern alias UtilitiesExtension;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;
using Agentstration.Schemas.Aep;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class McpToolCatalogTests
{
    private static readonly ResourceScopeRef WorkspaceScope = ResourceScopeRef.Workspace(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    [TestMethod]
    public async Task StructuredMcpOutputKeepsItsProtocolEnvelopeAndValidatesItsDeclaredBusinessContent()
    {
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddMcpServer().WithTools<ContractFixtureTools>()));
        var provider = Provider();
        var adapter = new ToolProviderAdapter(new StubAepExtensionRegistrationResolver(),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new TestHttpMessageHandlerFactory(host.Server.CreateHandler), NullLoggerFactory.Instance);
        var discovered = (await adapter.DiscoverAsync(provider, default)).Tools.Single(tool => tool.ExternalId == "contract_fixture");
        Assert.IsNotNull(discovered.OutputSchema);
        var baseline = Tool(provider.Name);
        var tool = baseline with
        {
            Definition = baseline.Definition with
            {
                ExternalId = discovered.ExternalId,
                Schema = new() { Input = discovered.InputSchema, Output = discovered.OutputSchema }
            }
        };
        var result = await adapter.InvokeAsync(provider, tool, JsonSerializer.SerializeToElement(new { }), default);
        Assert.IsNotNull(result);
        Assert.IsTrue(result.Value.GetProperty("structuredContent").GetProperty("safe").GetBoolean());
        var invocationSchema = ToolInvocationContracts.OutputSchema(discovered.OutputSchema, provider.Definition);
        DataContracts.Validate(DataContracts.Declared(invocationSchema, "mcp-fixture/output"), result.Value, "tool-output");
        Assert.IsTrue(JsonElement.DeepEquals(discovered.OutputSchema.Value,
            invocationSchema!.Value.GetProperty("properties").GetProperty("structuredContent")));
    }

    public sealed record ContractFixtureOutput(bool Safe);
    [McpServerToolType]
    public sealed class ContractFixtureTools
    {
        [McpServerTool(Name = "contract_fixture", UseStructuredContent = true)]
        public static ContractFixtureOutput Invoke() => new(true);

        [McpServerTool(Name = "cancellation_fixture")]
        public static async Task<string> WaitForCancellationAsync(TransportCancellationFixture fixture, CancellationToken cancellationToken)
        {
            fixture.Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return "unexpected completion";
            }
            finally
            {
                if (cancellationToken.IsCancellationRequested) fixture.Cancelled.TrySetResult();
            }
        }
    }

    public sealed class TransportCancellationFixture
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [TestMethod]
    public async Task StreamableHttpToolCancelsTheProviderWhenItsCallerCancels()
    {
        var fixture = new TransportCancellationFixture();
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(fixture);
                services.AddMcpServer().WithTools<ContractFixtureTools>();
            }));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var provider = Provider();
        var adapter = new ToolProviderAdapter(new StubAepExtensionRegistrationResolver(),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new TestHttpMessageHandlerFactory(host.Server.CreateHandler), NullLoggerFactory.Instance);
        var discovered = (await adapter.DiscoverAsync(provider, limit.Token)).Tools.Single(tool => tool.ExternalId == "cancellation_fixture");
        var baseline = Tool(provider.Name);
        var tool = baseline with
        {
            Definition = baseline.Definition with
            {
                ExternalId = discovered.ExternalId,
                Schema = new() { Input = discovered.InputSchema, Output = discovered.OutputSchema }
            }
        };
        var invoking = adapter.InvokeAsync(provider, tool, JsonSerializer.SerializeToElement(new { }), caller.Token).AsTask();
        try
        {
            await fixture.Started.Task.WaitAsync(limit.Token);
        }
        finally
        {
            await caller.CancelAsync();
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => invoking);
        await fixture.Cancelled.Task.WaitAsync(limit.Token);
    }

    [TestMethod]
    public async Task GovernedMcpInvocationDiscoversAndCallsARealStdioProcess()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellationToken = deadline.Token;
        var executable = typeof(Agentstration.TestFixtures.McpStdio.Program).Assembly.Location;
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var baseline = Provider();
        var provider = baseline with
        {
            ScopeRef = WorkspaceScope,
            Definition = baseline.Definition with
            {
                Mcp = new() { Transport = McpToolProviderTransport.Stdio, Command = host, Arguments = [executable] }
            }
        };
        var adapter = new ToolProviderAdapter(new StubAepExtensionRegistrationResolver(),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new TestHttpMessageHandlerFactory(() => throw new InvalidOperationException("The STDIO provider must not open HTTP.")), NullLoggerFactory.Instance);
        var discovered = (await adapter.DiscoverAsync(provider, cancellationToken)).Tools.Single();
        Assert.AreEqual("echo_message", discovered.ExternalId);
        var tool = Tool(provider.Name) with
        {
            ScopeRef = WorkspaceScope,
            Definition = Tool(provider.Name).Definition with
            {
                Provider = new(provider.Name, WorkspaceScope),
                ExternalId = discovered.ExternalId,
                Schema = new() { Input = discovered.InputSchema, Output = discovered.OutputSchema }
            }
        };
        var store = new FakeStore(provider, tool);
        var descriptor = (await new McpToolCatalog(store, adapter).ResolveAsync([tool.Name], cancellationToken)).Single();
        var context = Context(descriptor) with { Arguments = JsonSerializer.SerializeToElement(new { text = "offline echo" }) };
        var result = await new ToolExecutionPipeline(new McpToolInvoker(store, adapter)).ExecuteAsync(context, cancellationToken);
        Assert.AreEqual("offline echo", result?.GetProperty("structuredContent").GetProperty("text").GetString());
        Assert.IsFalse(result!.Value.GetProperty("structuredContent").GetProperty("progressRequested").GetBoolean());
    }

    [TestMethod]
    public async Task StdioProgressIsDeliveredWhenTheCallerNegotiatesIt()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var executable = typeof(Agentstration.TestFixtures.McpStdio.Program).Assembly.Location;
        var transport = new StdioClientTransport(new()
        {
            Name = "progress-fixture",
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [executable]
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: limit.Token);
        var progress = new StdioProgressProbe();
        var result = await client.CallToolAsync("echo_message", new Dictionary<string, object?> { ["text"] = "offline echo" },
            progress: progress, cancellationToken: limit.Token);
        Assert.IsNotNull(result.StructuredContent);
        Assert.IsTrue(result.StructuredContent.Value.GetProperty("progressRequested").GetBoolean());
        Assert.AreEqual("offline echo", result.StructuredContent.Value.GetProperty("text").GetString());
        var notification = await progress.Received.Task.WaitAsync(limit.Token);
        Assert.AreEqual(1d, notification.Progress);
        Assert.AreEqual<double?>(1d, notification.Total);
        Assert.AreEqual("Echo ready", notification.Message);
    }

    private sealed class StdioProgressProbe : IProgress<ProgressNotificationValue>
    {
        public TaskCompletionSource<ProgressNotificationValue> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(ProgressNotificationValue value) => Received.TrySetResult(value);
    }

    [TestMethod]
    public async Task AepSchemaFormatContributionValidatesThroughGovernedMcpWithoutBecomingAnAgentTool()
    {
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>();
        const string token = "schema-format-extension-token";
        var registration = Registration(
            "utilities-extension",
            "Agentstration.Extensions.Utilities",
            AepTransportAuthenticationMode.StaticBearer,
            new ResourceReference("utilities-token", WorkspaceScope));
        var recorder = new AuthorizationRecorder(token);
        var secrets = new TestSecretResolver(token);
        var extensionUnavailable = false;
        var waitForOperationCancellation = false;
        var httpHandlers = new TestHttpMessageHandlerFactory(() =>
            extensionUnavailable
                ? new AuthenticationFailureHandler()
                : waitForOperationCancellation ? new WaitForCancellationHandler()
                : new RecordingAuthorizationHandler(host.Server.CreateHandler(), recorder));
        var transport = new AepMcpTransport(httpHandlers, NullLoggerFactory.Instance);
        var source = new AepSchemaFormatHandlerSource(
            new FakeStore(registration),
            transport,
            new AepSchemaFormatOptions { OperationTimeout = TimeSpan.FromSeconds(5) },
            secrets);
        var registry = new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()], [source]);

        var formats = await registry.ListAsync();
        var contributed = formats.Single(value =>
            value.Provider.Id == "Agentstration.Extensions.Utilities/json-schema.validation");
        var handler = await registry.ResolveAsync(
            SchemaFormatIds.JsonSchema,
            SchemaFormatCapabilities.ValidateDefinition,
            contributed.Provider);
        var valid = await handler.ValidateDefinitionAsync(
            JsonSerializer.SerializeToElement(new { type = "object" }),
            BuiltinJsonSchemaFormatHandler.Draft202012,
            default);
        var invalid = await handler.ValidateInstanceAsync(
            JsonSerializer.SerializeToElement(new { type = "string" }),
            JsonSerializer.SerializeToElement(42),
            BuiltinJsonSchemaFormatHandler.Draft202012,
            default);

        Assert.IsTrue(valid.IsValid);
        Assert.IsFalse(invalid.IsValid);
        Assert.AreEqual("instance_type", invalid.Issues.Single().Code);
        Assert.IsTrue(formats.Single(value =>
            value.Provider.Id == BuiltinJsonSchemaFormatHandler.ProviderId).IsDefault);
        Assert.IsTrue(recorder.Paths.Contains("/.well-known/aep", StringComparer.Ordinal));
        Assert.IsTrue(recorder.Paths.Contains("/mcp", StringComparer.Ordinal));
        Assert.IsTrue(recorder.AllRequestsAuthenticated);
        Assert.IsGreaterThanOrEqualTo(2, secrets.ResolutionCount);

        extensionUnavailable = true;
        var retained = await source.ListAsync();
        var unavailable = retained.Single(value => value.Descriptor.Provider == contributed.Provider);
        Assert.IsFalse(unavailable.Descriptor.IsAvailable);
        Assert.IsNotNull(unavailable.Descriptor.UnavailableReason);
        extensionUnavailable = false;

        var provider = AepProvider();
        var discovery = await new ToolProviderAdapter(
            new ResourceAepExtensionRegistrationResolver(new FakeStore(provider, registration), secrets),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            httpHandlers,
            NullLoggerFactory.Instance,
            transport).DiscoverAsync(provider, default);
        Assert.IsFalse(discovery.Tools.Any(value => value.ExternalId.StartsWith("schema_", StringComparison.Ordinal)));
        Assert.HasCount(3, discovery.Tools);

        var timeoutSource = new AepSchemaFormatHandlerSource(
            new FakeStore(registration),
            transport,
            new AepSchemaFormatOptions { OperationTimeout = TimeSpan.FromTicks(1) },
            secrets);
        var timeoutRegistry = new SchemaFormatRegistry([], [timeoutSource]);
        var timeoutHandler = await timeoutRegistry.ResolveAsync(
            SchemaFormatIds.JsonSchema,
            SchemaFormatCapabilities.ValidateDefinition,
            contributed.Provider);
        // Exercise cancellation deterministically instead of racing a timer against synchronous TestServer responses.
        waitForOperationCancellation = true;
        var timeout = await Assert.ThrowsAsync<SchemaFormatOperationException>(async () =>
            await timeoutHandler.ValidateDefinitionAsync(
                JsonSerializer.SerializeToElement(new { type = "object" }),
                BuiltinJsonSchemaFormatHandler.Draft202012,
                default));
        Assert.AreEqual("schema_format_provider_timeout", timeout.Code);
    }

    [TestMethod]
    public async Task SchemaFormatDeadlineSurvivesWrappedTransportCancellation()
    {
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>();
        var registration = Registration("utilities-extension", "Agentstration.Extensions.Utilities");
        var failRequests = false;
        var handlers = new TestHttpMessageHandlerFactory(() => failRequests
            ? new WrappedCancellationHandler()
            : host.Server.CreateHandler());
        var source = new AepSchemaFormatHandlerSource(new FakeStore(registration),
            new AepMcpTransport(handlers, NullLoggerFactory.Instance),
            new AepSchemaFormatOptions { OperationTimeout = TimeSpan.FromMilliseconds(100) });
        var registry = new SchemaFormatRegistry([], [source]);
        var handler = await registry.ResolveAsync(SchemaFormatIds.JsonSchema,
            SchemaFormatCapabilities.ValidateDefinition,
            new("Agentstration.Extensions.Utilities/json-schema.validation", "1.0"));
        failRequests = true;

        var exception = await Assert.ThrowsAsync<SchemaFormatOperationException>(async () =>
            await handler.ValidateDefinitionAsync(JsonSerializer.SerializeToElement(new { type = "object" }),
                BuiltinJsonSchemaFormatHandler.Draft202012, default));

        Assert.AreEqual("schema_format_provider_timeout", exception.Code);
    }

    [TestMethod]
    public void ServerMcpEndpointRemainsAvailableWithoutLegacyPlatformTools()
    {
        using var host = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = host.CreateClient();
        var routes = host.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText ?? string.Empty)
            .ToArray();
        Assert.IsTrue(routes.Any(route => route.StartsWith("/mcp", StringComparison.Ordinal)));

        var legacyTools = new[]
        {
            "list_workspaces", "list_inboxes", "ingest_text", "ingest_url", "search_memory",
            "create_mission", "get_mission", "list_mission_runs", "run_mission_now"
        };
        var publishedToolNames = typeof(global::Program).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods())
            .SelectMany(method => method.CustomAttributes)
            .Where(attribute => attribute.AttributeType.Name == "McpServerToolAttribute")
            .SelectMany(attribute => attribute.NamedArguments)
            .Where(argument => argument.MemberName == "Name")
            .Select(argument => argument.TypedValue.Value?.ToString() ?? string.Empty)
            .ToArray();
        Assert.IsFalse(publishedToolNames.Any(name => legacyTools.Contains(name, StringComparer.OrdinalIgnoreCase)));
        Assert.IsNull(typeof(global::Program).Assembly.GetType("Agentstration.Web.PlatformMcpTools"));
    }

    [TestMethod]
    public async Task GovernanceBlocksDisabledProviderToolAndUnavailableTool()
    {
        await using var host = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        var adapter = Adapter(host);
        var provider = Provider();
        var tool = Tool(provider.Metadata.Name);

        await AssertCodeAsync("tool_provider_disabled", provider with { Definition = provider.Definition with { Enabled = false } }, tool);
        await AssertCodeAsync("tool_disabled", provider, tool with { Definition = tool.Definition with { Enabled = false } });
        await AssertCodeAsync("tool_unavailable", provider, tool with { Definition = tool.Definition with { Discovery = tool.Definition.Discovery! with { Available = false } } });

        async Task AssertCodeAsync(string code, ToolProviderResource currentProvider, ToolResource currentTool)
        {
            var store = new FakeStore(currentProvider, currentTool);
            var catalog = new McpToolCatalog(store, adapter);
            var error = await Assert.ThrowsAsync<ToolResolutionException>(async () => await catalog.ResolveAsync([currentTool.Metadata.Name]));
            Assert.AreEqual(code, error.Code);
            var invocationError = await Assert.ThrowsAsync<ToolResolutionException>(async () =>
                await new ToolExecutionPipeline(new McpToolInvoker(store, adapter)).ExecuteAsync(new ToolExecutionContext
                {
                    ToolCallId = "governance-call",
                    InvocationId = "governance-invocation",
                    ToolId = currentTool.Metadata.Name,
                    ToolName = currentTool.Definition.ExternalId ?? currentTool.Metadata.Name,
                    ToolProviderId = currentProvider.Metadata.Name,
                    ExternalToolId = currentTool.Definition.ExternalId
                }));
            Assert.AreEqual(code, invocationError.Code);
        }
    }

    [TestMethod]
    public async Task ApprovalGovernanceIsRetainedAsProviderNeutralMetadata()
    {
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>();
        var provider = Provider();
        var baseline = Tool(provider.Metadata.Name);
        var tool = baseline with
        {
            Metadata = new ResourceMetadata { Name = "local.hash_compute" },
            Definition = baseline.Definition with { ExternalId = "hash_compute", RequiresApproval = true }
        };
        var configuration = new ConfigurationBuilder().Build();
        var adapter = new ToolProviderAdapter(
            new StubAepExtensionRegistrationResolver(),
            new ConfigurationToolProviderEnvironmentResolver(configuration),
            new TestHttpMessageHandlerFactory(host.Server.CreateHandler),
            NullLoggerFactory.Instance);
        var catalog = new McpToolCatalog(new FakeStore(provider, tool), adapter);

        var runtime = (await catalog.ResolveAsync([tool.Metadata.Name])).Single();

        Assert.IsTrue(runtime.RequiresApproval);
        Assert.IsFalse(runtime is AITool);
    }

    [TestMethod]
    public async Task AepContributionInvokesMcpThroughTheSameExecutionPipeline()
    {
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>();
        var provider = Provider() with
        {
            Metadata = new ResourceMetadata { Name = "utilities" },
            ScopeRef = WorkspaceScope,
            Definition = new ToolProviderProperties
            {
                DisplayName = "Utilities AEP",
                ProviderType = ToolProviderType.Aep,
                Aep = new AepToolProviderConfiguration
                {
                    Extension = new ResourceReference("utilities-extension", WorkspaceScope, ResourceNamespace.Default)
                }
            }
        };
        var tool = Tool(provider.Metadata.Name) with
        {
            Metadata = new ResourceMetadata { Name = "utilities.hash.compute" },
            Definition = Tool(provider.Metadata.Name).Definition with { ExternalId = "hash.compute" }
        };
        var registration = Registration("utilities-extension", "Agentstration.Extensions.Utilities");
        var store = new FakeStore(provider, tool, registration);
        var adapter = new ToolProviderAdapter(
            new ResourceAepExtensionRegistrationResolver(store),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new TestHttpMessageHandlerFactory(host.Server.CreateHandler),
            NullLoggerFactory.Instance);
        var descriptor = (await new McpToolCatalog(store, adapter).ResolveAsync([tool.Metadata.Name])).Single();
        var pipeline = new ToolExecutionPipeline(new McpToolInvoker(store, adapter));
        var context = Context(descriptor) with
        {
            Arguments = JsonSerializer.SerializeToElement(new { text = "agentstration" })
        };

        var result = await pipeline.ExecuteAsync(context);

        Assert.AreEqual("utilities", descriptor.ProviderId);
        Assert.AreEqual("hash.compute", descriptor.ExternalId);
        Assert.IsNotNull(result);
        StringAssert.Contains(result.Value.GetRawText(), UtilitiesExtension::Agentstration.Extensions.Utilities.UtilityTools.ComputeHash("agentstration"));
    }

    [TestMethod]
    public async Task AepMcpToolFailureIsPropagatedInsteadOfReturnedAsSuccessfulOutput()
    {
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>();
        var provider = AepProvider();
        var baseline = Tool(provider.Metadata.Name);
        var tool = baseline with
        {
            Metadata = new ResourceMetadata { Name = "utilities.json.compact" },
            ScopeRef = WorkspaceScope,
            Definition = baseline.Definition with { ExternalId = "json.compact" }
        };
        var registration = Registration("utilities-extension", "Agentstration.Extensions.Utilities");
        var store = new FakeStore(provider, tool, registration);
        var adapter = new ToolProviderAdapter(
            new ResourceAepExtensionRegistrationResolver(store),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new TestHttpMessageHandlerFactory(host.Server.CreateHandler),
            NullLoggerFactory.Instance);
        var descriptor = (await new McpToolCatalog(store, adapter).ResolveAsync([tool.Metadata.Name])).Single();
        var pipeline = new ToolExecutionPipeline(new McpToolInvoker(store, adapter));

        var exception = await Assert.ThrowsAsync<ToolResolutionException>(async () =>
            await pipeline.ExecuteAsync(Context(descriptor) with
            {
                Arguments = JsonSerializer.SerializeToElement(new { json = "{" })
            }));

        Assert.AreEqual("mcp_tool_failed", exception.Code);
        StringAssert.Contains(exception.Message, "json_compact");
    }

    [TestMethod]
    public async Task AepDiscoveryAndMcpCallsUseThePairedRegistrationCredential()
    {
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>();
        const string token = "paired-extension-token";
        var provider = AepProvider();
        var registration = Registration(
            "utilities-extension",
            "Agentstration.Extensions.Utilities",
            AepTransportAuthenticationMode.StaticBearer,
            new ResourceReference("utilities-token", WorkspaceScope));
        var store = new FakeStore(provider, registration);
        var recorder = new AuthorizationRecorder(token);
        var secrets = new TestSecretResolver(token);
        var adapter = new ToolProviderAdapter(
            new ResourceAepExtensionRegistrationResolver(store, secrets),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new TestHttpMessageHandlerFactory(() => new RecordingAuthorizationHandler(host.Server.CreateHandler(), recorder)),
            NullLoggerFactory.Instance);

        var result = await adapter.DiscoverAsync(provider, default);

        Assert.IsGreaterThan(0, result.Tools.Count);
        Assert.IsTrue(recorder.Paths.Contains("/.well-known/aep", StringComparer.Ordinal));
        Assert.IsTrue(recorder.Paths.Contains("/mcp", StringComparer.Ordinal));
        Assert.IsTrue(recorder.AllRequestsAuthenticated);
        Assert.IsGreaterThanOrEqualTo(2, secrets.ResolutionCount);
        Assert.AreEqual(ExtensionKinds.ExtensionRegistration, secrets.LastContext?.Consumer.Kind);
        Assert.AreEqual("utilities-extension", secrets.LastContext?.Consumer.Name);
    }

    [TestMethod]
    public async Task AepRegistrationResolutionFailsClosedForMissingDisabledOrMismatchedScope()
    {
        var provider = AepProvider();

        await AssertResolutionCodeAsync("extension_unavailable", new FakeStore());
        await AssertResolutionCodeAsync("extension_disabled", new FakeStore(
            Registration("utilities-extension", "Agentstration.Extensions.Utilities") with
            {
                Definition = Registration("utilities-extension", "Agentstration.Extensions.Utilities").Definition with { Enabled = false }
            }));
        await AssertResolutionCodeAsync("extension_unavailable", new FakeStore(
            Registration("utilities-extension", "Agentstration.Extensions.Utilities") with
            {
                ScopeRef = ResourceScopeRef.Workspace(Guid.Parse("22222222-2222-2222-2222-222222222222"))
            }));
        var siblingScope = ResourceScopeRef.Workspace(Guid.Parse("22222222-2222-2222-2222-222222222222"));
        await AssertResolutionCodeAsync("extension_scope_mismatch", new FakeStore(), AepProvider() with
        {
            Definition = AepProvider().Definition with
            {
                Aep = new AepToolProviderConfiguration
                {
                    Extension = new ResourceReference("utilities-extension", siblingScope, ResourceNamespace.Default)
                }
            }
        });

        static async Task AssertResolutionCodeAsync(string expected, IResourceStore store, ToolProviderResource? candidate = null)
        {
            var exception = await Assert.ThrowsAsync<ToolResolutionException>(async () =>
                await new ResourceAepExtensionRegistrationResolver(store).ResolveAsync(candidate ?? AepProvider(), default));
            Assert.AreEqual(expected, exception.Code);
        }
    }

    [TestMethod]
    public async Task AepDiscoveryRejectsAManifestWithAnotherExtensionIdentity()
    {
        await using var host = new WebApplicationFactory<UtilitiesExtension::Program>();
        var provider = AepProvider() with
        {
            Definition = AepProvider().Definition with
            {
                Aep = new AepToolProviderConfiguration
                {
                    Extension = new ResourceReference("unexpected", WorkspaceScope, ResourceNamespace.Default)
                }
            }
        };
        var store = new FakeStore(provider, Registration("unexpected", "Agentstration.Extensions.Unexpected"));
        var adapter = new ToolProviderAdapter(
            new ResourceAepExtensionRegistrationResolver(store),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new TestHttpMessageHandlerFactory(host.Server.CreateHandler),
            NullLoggerFactory.Instance);

        var exception = await Assert.ThrowsAsync<AepProtocolException>(async () =>
            await adapter.DiscoverAsync(provider, default));

        Assert.AreEqual("extension_identity_mismatch", exception.Code);
    }

    [TestMethod]
    public async Task AepDiscoverySurfacesAuthenticationFailure()
    {
        var provider = AepProvider();
        var registration = Registration(
            "utilities-extension",
            "Agentstration.Extensions.Utilities",
            AepTransportAuthenticationMode.StaticBearer,
            new ResourceReference("utilities-token", WorkspaceScope));
        var store = new FakeStore(provider, registration);
        var adapter = new ToolProviderAdapter(
            new ResourceAepExtensionRegistrationResolver(store, new TestSecretResolver("rejected-token")),
            new ConfigurationToolProviderEnvironmentResolver(new ConfigurationBuilder().Build()),
            new TestHttpMessageHandlerFactory(() => new AuthenticationFailureHandler()),
            NullLoggerFactory.Instance);

        var exception = await Assert.ThrowsAsync<AepProtocolException>(async () =>
            await adapter.DiscoverAsync(provider, default));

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
        var invoker = new McpToolInvoker(new FakeStore(provider, tool), null!);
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

    private static ToolExecutionContext Context(IAgentTool tool) => new()
    {
        ToolCallId = "call-1",
        InvocationId = "invocation-1",
        ToolId = tool.Id,
        ToolName = tool.Name,
        ToolProviderId = tool.ProviderId,
        ExternalToolId = tool.ExternalId
    };

    private static ToolProviderAdapter Adapter(WebApplicationFactory<global::Program> host)
    {
        var configuration = new ConfigurationBuilder().Build();
        return new ToolProviderAdapter(new StubAepExtensionRegistrationResolver(), new ConfigurationToolProviderEnvironmentResolver(configuration), new TestHttpMessageHandlerFactory(host.Server.CreateHandler), NullLoggerFactory.Instance);
    }

    private static ToolProviderResource AepProvider() => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolProvider,
        Metadata = new ResourceMetadata { Name = "utilities" },
        ScopeRef = WorkspaceScope,
        Definition = new ToolProviderProperties
        {
            DisplayName = "Utilities AEP",
            ProviderType = ToolProviderType.Aep,
            Aep = new AepToolProviderConfiguration
            {
                Extension = new ResourceReference("utilities-extension", WorkspaceScope, ResourceNamespace.Default)
            }
        }
    };

    private static ExtensionRegistrationResource Registration(
        string name,
        string extensionId,
        AepTransportAuthenticationMode authenticationMode = AepTransportAuthenticationMode.None,
        ResourceReference? credential = null) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionRegistration,
            Metadata = new ResourceMetadata { Name = name },
            ScopeRef = WorkspaceScope,
            Definition = new ExtensionRegistrationProperties
            {
                DisplayName = name,
                Endpoint = new Uri("http://extension/"),
                ExpectedExtensionId = extensionId,
                Enabled = true,
                AuthenticationMode = authenticationMode,
                EnrollmentMode = AepEnrollmentMode.PairingCode,
                Credential = credential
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

    private sealed class TestHttpMessageHandlerFactory(Func<HttpMessageHandler> handler) : IHttpMessageHandlerFactory
    {
        public HttpMessageHandler CreateHandler(string name) => handler();
    }

    private sealed class FakeStore(params Resource[] resources) : IResourceStore
    {
        private readonly IReadOnlyList<Resource> values = resources;
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<StoredResource<T>?> GetAsync<T>(ResourceKey key, CancellationToken cancellationToken) where T : Resource => Task.FromResult(values.OfType<T>().Where(value => value.Kind == key.Kind && value.Namespace == key.Namespace && value.Name == key.Name).Select(Stored).SingleOrDefault());
        public Task<StoredResource<T>?> GetExactAsync<T>(ScopedResourceAddress address, CancellationToken cancellationToken) where T : Resource => Task.FromResult(values.OfType<T>().Where(value => value.Kind == address.Address.Kind && value.Namespace == address.Address.Namespace && value.Name == address.Address.Name && value.ScopeRef == address.ScopeRef).Select(Stored).SingleOrDefault());
        public Task<IReadOnlyList<StoredResource<T>>> ListVisibleAsync<T>(ResourceScopeRef targetScopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource => Task.FromResult<IReadOnlyList<StoredResource<T>>>(values.OfType<T>().Where(value => value.Kind == kind && (value.ScopeRef == ResourceScopeRef.Instance || value.ScopeRef == targetScopeRef)).Skip(skip).Take(take).Select(Stored).ToArray());
        public Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource => Task.FromResult<IReadOnlyList<StoredResource<T>>>(values.OfType<T>().Where(value => value.Kind == kind).Skip(skip).Take(take).Select(Stored).ToArray());
        public Task<StoredResource<T>> PutAsync<T>(T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException();
        public Task<StoredResource<T>> CreateImmutableAsync<T>(T resource, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException();
        public Task DeleteAsync(ResourceKey key, string? ifMatch, CancellationToken cancellationToken) => throw new NotSupportedException();
        private static StoredResource<T> Stored<T>(T value) where T : Resource => new(value, "test", DateTimeOffset.UnixEpoch);
    }

    private sealed class StubAepExtensionRegistrationResolver : IAepExtensionRegistrationResolver
    {
        public Task<ResolvedAepExtension> ResolveAsync(ToolProviderResource provider, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class TestSecretResolver(string token) : ISecretResolver
    {
        public int ResolutionCount { get; private set; }
        public SecretResolutionContext? LastContext { get; private set; }

        public Task<ResolvedSecret?> ResolveAsync(SecretReference secret, SecretResolutionContext context, CancellationToken cancellationToken = default)
        {
            ResolutionCount++;
            LastContext = context;
            return Task.FromResult<ResolvedSecret?>(new ResolvedSecret(
                secret.Address,
                new ResourceAddress(ResourceNamespace.Default, "Vault", "test"),
                new SecretValue(Encoding.UTF8.GetBytes(token))));
        }
    }

    private sealed class AuthorizationRecorder(string expectedToken)
    {
        public List<string> Paths { get; } = [];
        public bool AllRequestsAuthenticated { get; private set; } = true;

        public void Record(HttpRequestMessage request)
        {
            Paths.Add(request.RequestUri?.AbsolutePath ?? string.Empty);
            AllRequestsAuthenticated &= request.Headers.Authorization?.Scheme == "Bearer"
                && request.Headers.Authorization.Parameter == expectedToken;
        }
    }

    private sealed class RecordingAuthorizationHandler(HttpMessageHandler inner, AuthorizationRecorder recorder) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            recorder.Record(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class WaitForCancellationHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The request must be cancelled by its operation timeout.");
        }
    }

    private sealed class WrappedCancellationHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException exception)
            {
                throw new HttpRequestException("Transport wrapped the cancelled request.", exception);
            }
            throw new InvalidOperationException("The request must finish through cancellation.");
        }
    }

    private sealed class AuthenticationFailureHandler : HttpMessageHandler
    {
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
