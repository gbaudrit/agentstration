using System.Net.Http.Headers;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace Agentstration.Tools.Mcp;

public sealed partial class AepMcpTransport(
    IHttpMessageHandlerFactory httpMessageHandlerFactory,
    ILoggerFactory loggerFactory,
    ICurrentRequestContext? requestContext = null, IExtensionConfigurationSynchronizer? configurationSynchronizer = null,
    AepDescriptorDiscovery? descriptorDiscovery = null)
{
    private readonly AepDescriptorDiscovery? toolDiscovery = descriptorDiscovery?.WithClientFactory(() =>
        new HttpClient(httpMessageHandlerFactory.CreateHandler(McpToolServiceCollectionExtensions.AepClientName), disposeHandler: false));

    public HttpClient CreateConfigurationClient(ResolvedAepExtension extension, TimeSpan? timeout = null) => CreateHttpClient(
        McpToolServiceCollectionExtensions.AepClientName, extension.Registration.Definition.Endpoint,
        extension.AccessTokenProvider, timeout ?? TimeSpan.FromSeconds(30));

    private async Task<AepManifest> DiscoverCoreAsync(
        ResolvedAepExtension extension,
        string? expectedExtensionId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (configurationSynchronizer is not null) await configurationSynchronizer.EnsureAsync(extension.Registration, cancellationToken);
        var endpoint = extension.Registration.Definition.Endpoint;
        AepManifest descriptor;
        if (toolDiscovery is not null)
        {
            descriptor = await toolDiscovery.DiscoverAsync(endpoint, extension.AccessTokenProvider, null,
                expectedExtensionId, cancellationToken, timeout);
        }
        else
        {
            using var http = CreateHttpClient(McpToolServiceCollectionExtensions.AepClientName, endpoint, extension.AccessTokenProvider, timeout);
            descriptor = await new AepClient(http, extension.AccessTokenProvider, expectedExtensionId: expectedExtensionId)
                .DiscoverAsync(cancellationToken);
        }
        var errors = AepDescriptorValidator.Validate(descriptor);
        if (errors.Count > 0)
            throw new AepProtocolException("aep_descriptor_invalid", string.Join(" ", errors));
        return descriptor;
    }

    public async Task<McpClient> ConnectAsync(ResolvedAepExtension extension, AepMcpServerDescriptor server,
        CancellationToken cancellationToken)
    {
        if (configurationSynchronizer is not null) await configurationSynchronizer.EnsureAsync(extension.Registration, cancellationToken);
        return await ConnectAsync(AepDescriptorValidator.ResolveMcpEndpoint(extension.Registration.Definition.Endpoint, server),
            server.Id, extension.AccessTokenProvider, cancellationToken);
    }

    public async Task<McpClient> ConnectAsync(ResolvedAepExtension extension, AepMcpServerDescriptor server,
        IReadOnlyDictionary<string, string> protectedHeaders, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        if (configurationSynchronizer is not null) await configurationSynchronizer.EnsureAsync(extension.Registration, cancellationToken);
        return await ConnectAsync(AepDescriptorValidator.ResolveMcpEndpoint(extension.Registration.Definition.Endpoint, server),
            server.Id, extension.AccessTokenProvider, cancellationToken, protectedHeaders, timeout);
    }

    public Task<McpClient> ConnectAsync(
        Uri endpoint,
        string name,
        IAepAccessTokenProvider? accessTokenProvider,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? protectedHeaders = null,
        TimeSpan? timeout = null,
        TimeSpan? transportTimeout = null)
    {
        var http = CreateHttpClient(
            accessTokenProvider is null
                ? McpToolServiceCollectionExtensions.McpClientName
                : McpToolServiceCollectionExtensions.AepMcpClientName,
            endpoint,
            accessTokenProvider,
            transportTimeout ?? timeout ?? TimeSpan.FromSeconds(90));
        foreach (var header in protectedHeaders ?? new Dictionary<string, string>())
            http.DefaultRequestHeaders.Add(header.Key, header.Value);
        var transportOptions = new HttpClientTransportOptions { Endpoint = endpoint, Name = name };
        McpClientOptions? clientOptions = null;
        if (timeout is { } deadline)
        {
            transportOptions.ConnectionTimeout = deadline;
            clientOptions = new() { InitializationTimeout = deadline, DiscoverProbeTimeout = deadline };
        }
        // The SDK traces raw JSON-RPC requests and responses. A protected binding can carry
        // both credentials and document contents through either of these two loggers.
        var diagnostics = protectedHeaders is { Count: > 0 } ? new ProtectedTransportLogs(loggerFactory) : loggerFactory;
        var transport = new HttpClientTransport(
            transportOptions,
            http,
            diagnostics,
            ownsHttpClient: true);
        return McpClient.CreateAsync(transport, clientOptions, loggerFactory: diagnostics,
            cancellationToken: cancellationToken);
    }

    private sealed class ProtectedTransportLogs(ILoggerFactory factory) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new EventLogger(factory.CreateLogger(categoryName));
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public void Dispose() { } // The host owns the factory.

        private sealed class EventLogger(ILogger logger) : ILogger
        {
            public bool IsEnabled(LogLevel logLevel) => logger.IsEnabled(logLevel);
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logger.IsEnabled(logLevel))
                    logger.Log(logLevel, new EventId(eventId.Id), "Protected MCP event {EventNumber}", eventId.Id);
            }
        }
    }

    private HttpClient CreateHttpClient(
        string name,
        Uri endpoint,
        IAepAccessTokenProvider? accessTokenProvider,
        TimeSpan timeout)
    {
        HttpMessageHandler handler = httpMessageHandlerFactory.CreateHandler(name);
        if (accessTokenProvider is not null)
            handler = new AepBearerAuthenticationHandler(accessTokenProvider) { InnerHandler = handler };
        return new HttpClient(handler, disposeHandler: false) { BaseAddress = endpoint, Timeout = timeout };
    }

    private sealed class AepBearerAuthenticationHandler(IAepAccessTokenProvider accessTokenProvider)
        : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var token = await accessTokenProvider.GetAccessTokenAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            try { return await base.SendAsync(request, cancellationToken); }
            finally { request.Headers.Authorization = null; }
        }
    }
}
