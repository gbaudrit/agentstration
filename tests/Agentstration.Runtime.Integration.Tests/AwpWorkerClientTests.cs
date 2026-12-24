using System.Net;
using System.Text;
using Agentstration.Awp.Abstractions;
using Agentstration.Http.Diagnostics;
using Agentstration.Runtime.Worker.Core;
using Agentstration.Runtime.Worker.MicrosoftAgentFramework;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed partial class AwpWorkerClientTests
{
    [TestMethod]
    public async Task EnrollmentWaitsForAuthorityStartupAndStopsOnCancellation()
    {
        var configured = Microsoft.Extensions.Options.Options.Create(new RuntimeWorkerOptions
        {
            WorkerId = Guid.NewGuid(),
            AuthorityUrl = "https://authority.invalid",
            CredentialStateFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "credential.json")
        });
        using var handler = new UnavailableEnrollmentHandler();
        var factory = new EnrollmentHttpFactory(handler);
        var provider = new AwpWorkerCredentialProvider(configured, factory, NullLogger<AwpWorkerCredentialProvider>.Instance);
        using var service = new AwpRuntimeWorkerService(configured,
            new("fixture", [new(AwpRuntimeKinds.MicrosoftAgentFramework, "1.0", ["1.0", "1.1"])]), provider,
            new AwpAssignmentRunner(new AwpAssignmentExecutor(NullLoggerFactory.Instance, NullLogger<AwpAssignmentExecutor>.Instance),
                TimeProvider.System, NullLogger<AwpRuntimeWorkerService>.Instance),
            new RuntimeWorkerReadiness(), TimeProvider.System, factory, NullLogger<AwpRuntimeWorkerService>.Instance);
        await service.StartAsync(default);
        await handler.Retried.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsFalse(service.ExecuteTask!.IsCompleted);
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StopAsync(stopping.Token);
        Assert.IsTrue(service.ExecuteTask.IsCompleted);
    }

    private sealed class EnrollmentHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class UnavailableEnrollmentHandler : HttpMessageHandler
    {
        private int requests;
        public TaskCompletionSource Retried { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref requests) >= 2) Retried.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [TestMethod]
    public async Task FactoryClientPreservesAwpSignaturesWithHttpDiagnosticsEnabled()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Observability:Http:Enabled"] = "true"
        });
        builder.AddAgentstrationHttpDiagnostics();
        var secret = Encoding.UTF8.GetBytes("test-worker-secret-material-at-least-32-bytes");
        using var credential = new AwpClientCredential(Guid.NewGuid(), Guid.NewGuid(), "test-instance", secret);
        var handler = new RecordingHandler(secret, credential);
        builder.Services.AddHttpClient("agentstration-awp").ConfigurePrimaryHttpMessageHandler(() => handler);
        using var host = builder.Build();
        using var client = new AwpClient(new Uri("https://authority.test"), credential,
            new(Guid.NewGuid()), TimeProvider.System, 1, host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("agentstration-awp"));

        var response = await client.RegisterAsync(new([AwpProtocol.Version], new(client.WorkerId, client.SessionId,
            "test", 1, [new(AwpRuntimeKinds.MicrosoftAgentFramework, "1.0", ["1.0"])])), CancellationToken.None);

        Assert.AreEqual(AwpProtocol.Version, response.SelectedProtocolVersion);
        Assert.HasCount(2, handler.Requests);
        Assert.IsTrue(handler.Requests.All(request => request.SignatureValid));
    }
}
