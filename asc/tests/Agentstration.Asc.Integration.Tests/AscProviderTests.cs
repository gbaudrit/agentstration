using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Asc.Samples.LocalStorage;

namespace Agentstration.Asc.Tests;

[TestClass]
public sealed class AscProviderTests
{
    [TestMethod]
    public async Task NativeFailureAfterCommitNeverBecomesAnInventedFinalReceipt()
    {
        var provider = new FailingProvider();
        await using var host = new AscTestHost(provider); await host.StartAsync();
        var first = await host.Client.WriteBlobAsync(host.Write("notes/unknown", [1], false));
        var end = new AscWriteBlobRequest("final", 1, true, "", first.SessionRef);
        await AscTestHost.Error("unknown_outcome", () => host.Client.WriteBlobAsync(end));
        await AscTestHost.Error("unknown_outcome", () => host.Client.WriteBlobAsync(end));
        Assert.AreEqual(1, provider.Commits);
        var status = await host.Client.WriteStatusAsync(new("status", first.SessionRef));
        Assert.AreEqual("unknown", status.State); Assert.IsNull(status.Receipt);
        Assert.HasCount(1, (await host.Client.ListAsync(new("count", "notes/", 10))).Objects);
    }
    [TestMethod]
    public async Task ExpiryReleasesProviderHandleWithoutAnotherContentCall()
    {
        var provider = new TrackingProvider();
        await using var host = new AscTestHost(provider); await host.StartAsync();
        _ = await host.Client.WriteBlobAsync(host.Write("notes/expiring", [1], false));
        host.Clock.Now = host.Clock.Now.AddMinutes(3);
        await provider.Aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(provider.Disposed);
    }
    private sealed class TrackingProvider : LimitedProvider
    {
        public TaskCompletionSource Aborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public override AscTransferCapabilities Transfers => Inner.Transfers;
        public override async ValueTask<IAscWriteHandle> OpenWriteAsync(AscAccessContext c, AscWriteOptions o, CancellationToken ct) => new Tracked(this, await Inner.OpenWriteAsync(c, o, ct));
        private sealed class Tracked(TrackingProvider owner, IAscWriteHandle inner) : IAscWriteHandle
        {
            public Stream Content => inner.Content;
            public ValueTask<AscProviderObject> CompleteAsync(CancellationToken ct) => inner.CompleteAsync(ct);
            public ValueTask AbortAsync(CancellationToken ct) => inner.AbortAsync(ct);
            public async ValueTask DisposeAsync() { await inner.DisposeAsync(); owner.Disposed = true; owner.Aborted.TrySetResult(); }
        }
    }
    [TestMethod]
    public async Task ProviderCapabilityVariantRefusesUnsupportedOptionsAndProgressiveWrites()
    {
        await using var host = new AscTestHost(new LimitedProvider()); await host.StartAsync();
        await AscTestHost.Error("unsupported_option", () => host.Client.WriteBlobAsync(host.Write("notes/metadata", [1]) with { Options = new("notes/metadata", Metadata: new(ContentType: "text/plain")) }));
        await AscTestHost.Error("unsupported_operation", () => host.Client.WriteBlobAsync(host.Write("notes/progressive", [1], false)));
        var done = await host.Client.WriteBlobAsync(host.Write("notes/complete", [1])); Assert.IsTrue(done.Final);
    }
    [TestMethod]
    public async Task MultipleConcurrentIdenticalInitialCallsProduceOnePublication()
    {
        await using var host = new AscTestHost(); await host.StartAsync();
        var request = host.Write("notes/concurrent", [1, 2, 3]);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => host.Client.WriteBlobAsync(request)));
        Assert.HasCount(1, results.Select(r => r.Receipt!.Item.Version).Distinct().ToArray());
    }
    private class LimitedProvider : IAscObjectReader, IAscObjectWriter
    {
        protected readonly MemoryObjectProvider Inner = new();
        public string ProviderId => Inner.ProviderId;
        public string ProviderVersion => Inner.ProviderVersion;
        public JsonElement ConfigurationSchema => Inner.ConfigurationSchema;
        public virtual AscTransferCapabilities Transfers => Inner.Transfers with { ProgressiveWrite = false, Metadata = false };
        public ValueTask<AscProviderPage> ListAsync(AscAccessContext c, string p, string? a, int l, CancellationToken ct) => Inner.ListAsync(c, p, a, l, ct);
        public ValueTask<AscProviderObject> StatAsync(AscAccessContext c, string k, string? v, string? etag, CancellationToken ct) => Inner.StatAsync(c, k, v, etag, ct);
        public ValueTask<AscReadHandle> OpenReadAsync(AscAccessContext c, string k, string? v, string? etag, AscByteRange? r, CancellationToken ct) => Inner.OpenReadAsync(c, k, v, etag, r, ct);
        public virtual ValueTask<IAscWriteHandle> OpenWriteAsync(AscAccessContext c, AscWriteOptions o, CancellationToken ct) => Inner.OpenWriteAsync(c, o, ct);
    }
    private sealed class FailingProvider : LimitedProvider
    {
        public int Commits { get; set; }
        public override AscTransferCapabilities Transfers => Inner.Transfers;
        public override async ValueTask<IAscWriteHandle> OpenWriteAsync(AscAccessContext c, AscWriteOptions o, CancellationToken ct) => new Failure(this, await Inner.OpenWriteAsync(c, o, ct));
        private sealed class Failure(FailingProvider owner, IAscWriteHandle inner) : IAscWriteHandle
        {
            public Stream Content => inner.Content;
            public async ValueTask<AscProviderObject> CompleteAsync(CancellationToken ct)
            {
                _ = await inner.CompleteAsync(ct); owner.Commits++;
                throw new OperationCanceledException("The native response was lost after publication.");
            }
            public ValueTask AbortAsync(CancellationToken ct) => inner.AbortAsync(ct);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
