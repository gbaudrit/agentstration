using Agentstration.Aep.Abstractions;

namespace Agentstration.Aep.Client;

public sealed class AepDiscoveryOptions
{
    public const string SectionName = "Agentstration:Aep:Discovery";
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(15);

    public TimeSpan? Timeout { get; init; }
    public int RetryCount { get; init; } = 1;

    public void Validate()
    {
        if (Timeout is { } timeout && (timeout < TimeSpan.FromMilliseconds(1) || timeout > TimeSpan.FromMilliseconds(int.MaxValue)))
            throw new InvalidOperationException($"{SectionName}:Timeout must be a positive finite request timeout.");
        if (RetryCount < 0)
            throw new InvalidOperationException($"{SectionName}:RetryCount must be non-negative.");
    }
}

/// <summary>Applies an independent per-attempt deadline to read-only AEP descriptor discovery.</summary>
public sealed class AepDescriptorDiscovery(Func<HttpClient> createClient, AepDiscoveryOptions options)
{
    /// <summary>Keeps the discovery policy and uses the caller's HTTP transport.</summary>
    public AepDescriptorDiscovery WithClientFactory(Func<HttpClient> factory) => new(factory, options);

    public TimeSpan ResolveTimeout(TimeSpan? fallback = null) => options.Timeout ?? fallback ?? AepDiscoveryOptions.DefaultTimeout;

    public async Task<AepManifest> DiscoverAsync(Uri? endpoint, IAepAccessTokenProvider? credentials,
        AepTransportSecurityOptions? transport, string? expectedExtensionId, CancellationToken cancellationToken,
        TimeSpan? fallbackTimeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var http = createClient();
        http.BaseAddress = endpoint;
        http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        var client = new AepClient(http, credentials, transport, expectedExtensionId);
        var timeout = ResolveTimeout(fallbackTimeout);
        for (var attempt = 0; ; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                return await client.DiscoverAsync(deadline.Token);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested
                && (deadline.IsCancellationRequested || exception.InnerException is TimeoutException))
            {
                if (attempt >= options.RetryCount)
                    throw new AepProtocolException("aep_discovery_timeout", "Discovery of the extension's AEP descriptor timed out.", innerException: exception);
            }
        }
    }
}
