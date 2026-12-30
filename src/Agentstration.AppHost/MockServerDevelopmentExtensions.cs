using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.Configuration;

namespace Agentstration.AppHost;

internal static class MockServerDevelopmentExtensions
{
    private const string HttpEndpoint = "http";
    private const string ReadinessPath = "/mockserver/liveness";
    private const string ConfigDirectory = "/config";
    private const string ExpectationsFileName = "expectations.json";

    public static IResourceBuilder<ContainerResource>? AddMockServerIfEnabled(
        this IDistributedApplicationBuilder builder,
        bool foundryEnabled)
    {
        if (!builder.Configuration.GetValue<bool>("MockServer:Enabled"))
            return null;

        if (foundryEnabled)
            throw new InvalidOperationException("MockServer:Enabled requires Foundry:Enabled to be false. Foundry inference endpoints are bound per Model Provider.");

        return builder.AddContainer("mockserver", "mockserver/mockserver", "9.4.1")
            .WithImageSHA256("26fbb78c1b86815981867bcf202f5c9d35ab4b6aa8102e7a786f8ba21b6799f2")
            .WithHttpEndpoint(targetPort: 1080, name: HttpEndpoint)
            .WithHttpHealthCheck(ReadinessPath, endpointName: HttpEndpoint)
            .WithDeveloperCertificateTrust(false)
            .WithContainerFiles(ConfigDirectory, [new ContainerFile
            {
                Name = ExpectationsFileName,
                Contents = File.ReadAllText(Path.Combine(builder.AppHostDirectory, "MockServer", ExpectationsFileName)),
                Mode = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead
            }])
            .WithEnvironment("MOCKSERVER_INITIALIZATION_JSON_PATH", $"{ConfigDirectory}/{ExpectationsFileName}")
            .WithEnvironment("MOCKSERVER_FAIL_ON_INITIALIZATION_ERROR", "true")
            .WithEnvironment("MOCKSERVER_LIVENESS_HTTP_GET_PATH", ReadinessPath)
            .WithEnvironment("MOCKSERVER_ATTEMPT_TO_PROXY_IF_NO_MATCHING_EXPECTATION", "false")
            .WithEnvironment("MOCKSERVER_FORWARD_PROXY_BLOCK_PRIVATE_NETWORKS", "true")
            .WithEnvironment("MOCKSERVER_FORWARD_PROXY_TLS_X509_CERTIFICATES_TRUST_MANAGER_TYPE", "JVM")
            .WithEnvironment("MOCKSERVER_DYNAMICALLY_CREATE_CERTIFICATE_AUTHORITY_CERTIFICATE", "true")
            .WithEnvironment("MOCKSERVER_CERTIFICATE_DIRECTORY_TO_SAVE_DYNAMIC_SSL_CERTIFICATE", "/tmp")
            .WithEnvironment("MOCKSERVER_LOG_LEVEL", "WARN");
    }

    public static IResourceBuilder<DotnetProjectResource> WithInferenceEndpoint(
        this IResourceBuilder<DotnetProjectResource> extension,
        IConfiguration configuration,
        string provider,
        string defaultEndpoint,
        IResourceBuilder<ContainerResource>? mockServer)
    {
        var setting = $"{provider}:Endpoint";
        var variable = $"{provider}__Endpoint";
        if (mockServer is not null)
            return extension.WithEnvironment(variable, mockServer.GetEndpoint(HttpEndpoint)).WaitFor(mockServer);

        var configuredEndpoint = configuration[setting] ?? defaultEndpoint;
        if (!Uri.TryCreate(configuredEndpoint, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{setting} must be an absolute HTTP(S) URL.");
        }

        return extension.WithEnvironment(variable, endpoint.AbsoluteUri);
    }
}
