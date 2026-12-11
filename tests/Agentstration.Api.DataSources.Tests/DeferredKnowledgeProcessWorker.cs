using System.Diagnostics;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

internal sealed class DeferredKnowledgeProcessWorker(Process process, string credentialPath) : IAsyncDisposable
{
    public static async Task<DeferredKnowledgeProcessWorker> StartAsync(WebApplicationFactory<Program> factory, CancellationToken ct)
    {
        _ = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        var workerId = Guid.NewGuid();
        var identities = factory.Services.GetRequiredService<AwpWorkerIdentityService>();
        await identities.AnnounceAsync(new(workerId, "Deferred Knowledge test worker", AwpWorkerAuthentication.ProtocolVersion), ct);
        var pairing = await identities.IssuePairingCodeAsync(workerId, ct);
        var issued = await identities.ClaimAsync(new(workerId, pairing.Code), "api-test", ct);
        using var client = factory.CreateClient();
        var assembly = typeof(DeferredKnowledgeProcessWorker).Assembly.Location;
        var worker = Path.Combine(AppContext.BaseDirectory, "Agentstration.Runtime.Worker.MicrosoftAgentFramework.dll");
        var credentialPath = Path.Combine(Path.GetTempPath(), $"agentstration-test-worker-{workerId:N}.key");
        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in new[]
        {
            "exec", "--runtimeconfig", Path.ChangeExtension(assembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(assembly, ".deps.json"), worker
        })
            startInfo.ArgumentList.Add(argument);
        var settings = startInfo.Environment;
        settings["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        settings["ASPNETCORE_ENVIRONMENT"] = "Testing";
        settings["Agentstration__RuntimeWorker__AuthorityUrl"] = client.BaseAddress!.AbsoluteUri;
        settings["Agentstration__RuntimeWorker__AllowInsecureHttp"] = "true";
        settings["Agentstration__RuntimeWorker__WorkerId"] = workerId.ToString("D");
        settings["Agentstration__RuntimeWorker__CredentialId"] = issued.CredentialId.ToString("D");
        settings["Agentstration__RuntimeWorker__InstanceId"] = issued.InstanceId;
        settings["Agentstration__RuntimeWorker__SharedKeyFile"] = credentialPath;
        settings["Agentstration__RuntimeWorker__ClaimWaitSeconds"] = "1";
        settings["Agentstration__RuntimeWorker__LeaseSafetyMarginSeconds"] = "1";
        try
        {
            var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(credentialPath, fileOptions))
            await using (var writer = new StreamWriter(file))
            {
                await writer.WriteAsync(issued.Secret.AsMemory(), ct);
            }
            var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The AWP worker process did not start.");
            Console.WriteLine($"Started AWP worker {workerId:D} in process {process.Id}.");
            return new(process, credentialPath);
        }
        catch
        {
            File.Delete(credentialPath);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using (process)
        {
            if (!process.HasExited)
            {
                process.Kill();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(timeout.Token);
            }
            Console.WriteLine($"Stopped AWP worker process {process.Id}.");
        }
        File.Delete(credentialPath);
    }
}
