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
    ICurrentRequestContext? requestContext = null, IExtensionConfigurationSynchronizer? configurationSynchronizer = null)
{
    public HttpClient CreateConfigurationClient(ResolvedAepExtension extension, TimeSpan? timeout = null) => CreateHttpClient(
        McpToolServiceCollectionExtensions.AepClientName, extension.Registration.Definition.Endpoint,
        extension.AccessTokenProvider, timeout ?? TimeSpan.FromSeconds(30));

    private async Task<AepManifest> DiscoverCoreAsync(
        ResolvedAepExtension extension,
        string? expectedExtensionId,
        TimeSpan timeout,
        int timeoutRetryCount,
        CancellationToken cancellationToken)
    {
        if (configurationSynchronizer is not null) await configurationSynchronizer.EnsureAsync(extension.Registration, cancellationToken);
        using var http = CreateHttpClient(
            McpToolServiceCollectionExtensions.AepClientName,
            extension.Registration.Definition.Endpoint,
            extension.AccessTokenProvider,
            timeout);
        var client = new AepClient(
            http,
            extension.AccessTokenProvider,
            expectedExtensionId: expectedExtensionId);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var descriptor = await client.DiscoverAsync(cancellationToken);
                var errors = AepDescriptorValidator.Validate(descriptor);
                if (errors.Count > 0)
                    throw new AepProtocolException("aep_descriptor_invalid", string.Join(" ", errors));
                return descriptor;
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && exception.InnerException is TimeoutException)
            {
                if (attempt >= timeoutRetryCount)
                    throw new AepProtocolException("aep_discovery_timeout", "Discovery of the extension's AEP descriptor timed out.", innerException: exception);
            }
        }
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
        var transport = new HttpClientTransport(
            transportOptions,
            http,
            loggerFactory,
            ownsHttpClient: true);
        return McpClient.CreateAsync(transport, clientOptions, loggerFactory: loggerFactory,
            cancellationToken: cancellationToken);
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
