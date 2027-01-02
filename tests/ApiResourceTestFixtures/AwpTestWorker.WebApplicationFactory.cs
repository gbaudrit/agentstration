using Agentstration.Identity.Contracts;
using Agentstration.Secrets.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

internal sealed partial class AwpTestWorker
{
    public static void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Agentstration:AwpWorkerTrust:Enabled", "true");
        builder.UseSetting("Agentstration:AwpWorkerTrust:InstanceId", InstanceId);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IMasterKeyProvider>();
            services.AddSingleton<IMasterKeyProvider, TestMasterKeyProvider>();
        });
    }

    public static async Task<AwpTestWorker> StartAsync(WebApplicationFactory<Program> factory,
        Func<HttpMessageHandler, HttpMessageHandler>? configureTransport = null, TimeProvider? clock = null)
    {
        _ = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var transport = factory.Server.CreateHandler();
        return await StartAsync(factory.Services, configureTransport?.Invoke(transport) ?? transport, clock);
    }

    private sealed class TestMasterKeyProvider : IMasterKeyProvider, IMasterKeyInitializer
    {
        private static readonly byte[] Key = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();

        public ValueTask<byte[]> GetKeyAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Key.ToArray());

        public Task<SecretVaultInitializationResult> InitializeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new SecretVaultInitializationResult(
                true,
                Path.Combine(Path.GetTempPath(), "agentstration-api-tests", "master.key")));
        }
    }
}
