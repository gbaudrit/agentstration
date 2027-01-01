extern alias awpworker;

using System.Text;
using Agentstration.Awp.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AwpWorker = awpworker::Agentstration.Runtime.Worker.MicrosoftAgentFramework;

internal sealed partial class AwpTestWorker : IAsyncDisposable
{
    internal const string InstanceId = "api-test";
    private readonly AwpWorker.AwpClientCredential credential;
    private readonly AwpWorker.AwpClient client;
    private readonly AwpWorker.AwpAssignmentRunner runner;
    private readonly TimeSpan assignmentTimeout;
    private readonly AwpWorker.RuntimeWorkerOptions options = new() { LeaseSafetyMarginSeconds = 1 };
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task processing;
    private int disposed;

    private AwpTestWorker(AwpWorker.AwpClientCredential credential, AwpWorker.AwpClient client, TimeProvider clock,
        TimeSpan assignmentTimeout)
    {
        this.credential = credential;
        this.client = client;
        this.assignmentTimeout = assignmentTimeout;
        runner = new(
            new AwpWorker.AwpAssignmentExecutor(
                NullLoggerFactory.Instance,
                NullLogger<AwpWorker.AwpAssignmentExecutor>.Instance),
            clock,
            NullLogger<AwpWorker.AwpRuntimeWorkerService>.Instance);
        processing = Task.Run(ProcessAsync, CancellationToken.None);
    }

    public static async Task<AwpTestWorker> StartAsync(IServiceProvider services, HttpMessageHandler transport,
        TimeProvider? clock = null, TimeSpan? assignmentTimeout = null)
    {
        var workerId = Guid.NewGuid();
        var identities = services.GetRequiredService<AwpWorkerIdentityService>();
        _ = await identities.AnnounceAsync(new(workerId, "API test Worker",
            AwpWorkerAuthentication.ProtocolVersion), default);
        var pairing = await identities.IssuePairingCodeAsync(workerId, default);
        var issued = await identities.ClaimAsync(new(workerId, pairing.Code), InstanceId, default);
        var credential = new AwpWorker.AwpClientCredential(
            issued.WorkerId,
            issued.CredentialId,
            issued.InstanceId,
            Encoding.UTF8.GetBytes(issued.Secret));
        clock ??= TimeProvider.System;
        var client = new AwpWorker.AwpClient(
            new Uri("https://localhost"),
            credential,
            new(Guid.NewGuid()),
            clock,
            0,
            transport);
        await client.ActivateSessionAsync(default);
        _ = await client.RegisterAsync(new(
            [AwpProtocol.Version],
            new(client.WorkerId, client.SessionId, InstanceId, 1,
                [new(AwpRuntimeKinds.MicrosoftAgentFramework, "1.0", ["1.0", "1.1", "1.2", "1.4", "1.5", "1.6", "1.7", "1.8"])])), default);
        return new AwpTestWorker(credential, client, clock, assignmentTimeout ?? TimeSpan.FromSeconds(30));
    }

    private async Task ProcessAsync()
    {
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                var claim = await client.ClaimAsync(
                    new(client.WorkerId, client.SessionId, 1, 1), shutdown.Token);
                if (claim.Assignment is null)
                {
                    await Task.Delay(10, shutdown.Token);
                    continue;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                timeout.CancelAfter(assignmentTimeout);
                await runner.RunAsync(client, claim.Assignment, claim.ServerTime, options, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
        }
        catch (HttpRequestException) when (shutdown.IsCancellationRequested)
        {
        }
        catch (IOException) when (shutdown.IsCancellationRequested)
        {
            // TestServer can abort the response body after the claim headers have been read.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await shutdown.CancelAsync();
        try { await processing; }
        catch (OperationCanceledException) { }
        client.Dispose();
        credential.Dispose();
        shutdown.Dispose();
    }
}
