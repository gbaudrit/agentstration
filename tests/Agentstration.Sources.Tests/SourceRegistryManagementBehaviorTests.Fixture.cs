using System.Net;
using System.Text;
using Agentstration.Identity;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using static Agentstration.TestFixtures.SourceRegistryBehaviorFixtures;

namespace Agentstration.Sources.Tests;

public sealed partial class SourceRegistryManagementBehaviorTests
{
    private static RetrievedSourceRegistryDocument Document(
        string url,
        string fileName,
        string content,
        string? etag = null,
        DateTimeOffset? lastModified = null) =>
        new(new(url), new(url), fileName, etag, lastModified, false, content);

    private const string RegistryManifestDigest = "sha256:4b2aa0694ee27bc2b53b49cd52e5c221838f9ceed304fbd15c42ae26e2273b7d";

    private static string RegistryJson(string name) => RegistryJson(name, SourceRegistryPublisherStatuses.Official, RegistryManifestDigest);

    private static string RegistryJson(string name, string publisherStatus, string manifestDigest) => """
        {"apiVersion":"agentstration.io/v1","kind":"SourceRegistry","metadata":{"name":"$NAME$"},"definition":{"publishers":[{"name":"agentstration","status":"Official"}],"sources":[{"publisher":"agentstration","name":"sample","latest":"1","versions":[{"version":"1","manifestUrl":"sources/agentstration/sample/1/source.yaml","manifestDigest":"sha256:4b2aa0694ee27bc2b53b49cd52e5c221838f9ceed304fbd15c42ae26e2273b7d"}]}]}}
        """.Replace("$NAME$", name, StringComparison.Ordinal)
            .Replace("\"status\":\"Official\"", $"\"status\":\"{publisherStatus}\"", StringComparison.Ordinal)
            .Replace(RegistryManifestDigest, manifestDigest, StringComparison.Ordinal);

    private static string IndexJson(string digest) => """
        {"apiVersion":"agentstration.io/v1","kind":"SourceRegistryIndex","metadata":{"name":"official"},"definition":{"catalogs":[{"name":"compatible","compatibility":{"agentstration":{"minVersion":"0.2.0-alpha.1","maxVersionExclusive":"0.3.0"}},"registryUrl":"registry-compatible.json","registryDigest":"$DIGEST$"},{"name":"future","compatibility":{"agentstration":{"minVersion":"1.0.0","maxVersionExclusive":"1.1.0"}},"registryUrl":"registry-future.json","registryDigest":"$DIGEST$"}]}}
        """.Replace("$DIGEST$", digest, StringComparison.Ordinal);

    private sealed class Fixture : IDisposable
    {
        private readonly IDisposable systemScope;
        public Guid? UnlistedRegistry { get; set; }

        public Fixture(TimeProvider? timeProvider = null)
        {
            var context = new CurrentRequestContext();
            systemScope = context.PushSystem();
            Store = new MemoryStore();
            Documents = new FakeDocuments();
            Cache = new MemoryCache();
            Version = new FakeVersion();
            Audit = new FakeAudit();
            var operations = new ResourceScopeOperationService(context, context, null!, null!, null!, new InstanceScopeResolver());
            Service = new(
                Store,
                new SourceRegistryIndexReader(),
                new SourceRegistryReader(),
                new SourceRegistryRuntimeReferenceResolver(),
                Documents,
                Cache,
                Version,
                operations,
                context,
                context,
                Audit,
                timeProvider ?? TimeProvider.System,
                NullLogger<SourceRegistryManagementService>.Instance);
            Trust = new(Store, Cache, new SourceRegistryReader(), timeProvider ?? TimeProvider.System);
            var verification = new SourceVerificationService(new EmptyVerificationIndex(), [Trust]);
            Sources = new(Store, context, new SourceManifestReader(), new NullSourceRetriever(),
                timeProvider ?? TimeProvider.System, operations, verification);
            var lifecycle = new Mock<IResourceLifecycleStore>(MockBehavior.Strict);
            lifecycle.Setup(value => value.FindUnlistedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<Guid> candidates, CancellationToken _) =>
                    candidates.Where(candidate => candidate == UnlistedRegistry).ToHashSet());
            Discovery = new(Store, Cache, new SourceRegistryIndexReader(), new SourceRegistryReader(), new SourceRegistryRuntimeReferenceResolver(),
                Documents, Version, Trust, Sources, context, Audit, timeProvider ?? TimeProvider.System, lifecycle.Object);
            Scheduler = new SourceRefreshScheduler(null!, null!, context, timeProvider ?? TimeProvider.System, Service);
        }

        public MemoryStore Store { get; }
        public FakeDocuments Documents { get; }
        public MemoryCache Cache { get; }
        public FakeVersion Version { get; }
        public FakeAudit Audit { get; }
        public SourceRegistryManagementService Service { get; }
        public SourceRegistryTrustEvaluationService Trust { get; }
        public SourceManagementService Sources { get; }
        public SourceRegistryDiscoveryService Discovery { get; }
        public SourceRefreshScheduler Scheduler { get; }
        public void EnqueueSuccessfulRefresh(string baseUrl, string name = "compatible")
        {
            var shard = RegistryJson(name);
            var digest = new SourceRegistryReader().Read(shard, $"registry-{name}.json").RegistryDigest;
            Documents.Enqueue(Document($"{baseUrl}/index.json", "index.json", IndexJson(digest), $"\"{name}\""));
            Documents.Enqueue(Document($"{baseUrl}/registry-compatible.json", "registry-compatible.json", shard));
        }
        public void Dispose() => systemScope.Dispose();
    }

    private sealed class NullSourceRetriever : ISourceManifestRetriever
    {
        public Task<RetrievedSourceManifest> RetrieveAsync(Uri source, CancellationToken cancellationToken) =>
            Task.FromException<RetrievedSourceManifest>(new AssertFailedException("The registry import must use the registry retriever."));
    }

    private sealed class EmptyVerificationIndex : ISourceVerificationIndexProvider
    {
        public Task<VerifiedSourceIndexManifest?> GetAsync(CancellationToken cancellationToken) => Task.FromResult<VerifiedSourceIndexManifest?>(null);
    }

    private sealed class InstanceScopeResolver : IResourceScopeResolver
    {
        private static readonly ResourceScope Instance = new(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null);
        public Task<ResolvedResourceScope?> ResolveAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
            Task.FromResult<ResolvedResourceScope?>(scopeRef == ResourceScopeRef.Instance ? new(Instance, []) : null);
    }

    private sealed class MemoryStore : IResourceStore
    {
        private readonly Dictionary<ScopedResourceAddress, (Resource Value, string ETag, DateTimeOffset At)> values = [];
        private long version;
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<StoredResource<T>?> GetAsync<T>(ResourceKey key, CancellationToken cancellationToken) where T : Resource => GetExactAsync<T>(key.AtScope(ResourceScopeRef.Instance), cancellationToken);
        public Task<StoredResource<T>?> GetExactAsync<T>(ScopedResourceAddress address, CancellationToken cancellationToken) where T : Resource =>
            Task.FromResult(values.TryGetValue(address, out var entry) && entry.Value is T typed ? new StoredResource<T>(typed, entry.ETag, entry.At) : null);
        public Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource => ListExactAsync<T>(ResourceScopeRef.Instance, kind, skip, take, cancellationToken);
        public Task<IReadOnlyList<StoredResource<T>>> ListExactAsync<T>(ResourceScopeRef scopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource =>
            Task.FromResult<IReadOnlyList<StoredResource<T>>>(values.Where(value => value.Key.ScopeRef == scopeRef && value.Key.Address.Kind == kind && value.Value.Value is T).Select(value => new StoredResource<T>((T)value.Value.Value, value.Value.ETag, value.Value.At)).Skip(skip).Take(take).ToArray());
        public Task<IReadOnlyList<StoredResource<T>>> ListVisibleAsync<T>(ResourceScopeRef targetScopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource => ListExactAsync<T>(targetScopeRef, kind, skip, take, cancellationToken);
        public Task<StoredResource<T>> PutAsync<T>(T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource => PutExactAsync(resource.ScopeRef ?? ResourceScopeRef.Instance, resource, ifMatch, ifNoneMatch, cancellationToken);
        public Task<StoredResource<T>> PutExactAsync<T>(ResourceScopeRef scopeRef, T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource
        {
            var key = ScopedResourceAddress.Create(scopeRef, resource.Namespace, resource.Kind, resource.Name);
            if (ifNoneMatch && values.ContainsKey(key)) throw new ResourceConcurrencyException("Already exists.");
            if (ifMatch is not null && (!values.TryGetValue(key, out var current) || current.ETag != ifMatch)) throw new ResourceConcurrencyException("ETag mismatch.");
            var etag = $"\"{Interlocked.Increment(ref version)}\"";
            var value = resource.WithSystemState(resource.Uid == Guid.Empty ? Guid.NewGuid() : resource.Uid, scopeRef, etag);
            values[key] = (value, etag, DateTimeOffset.UnixEpoch);
            return Task.FromResult(new StoredResource<T>((T)value, etag, DateTimeOffset.UnixEpoch));
        }
        public Task<StoredResource<T>> CreateImmutableAsync<T>(T resource, CancellationToken cancellationToken) where T : Resource => PutAsync(resource, null, true, cancellationToken);
        public Task DeleteAsync(ResourceKey key, string? ifMatch, CancellationToken cancellationToken) => DeleteExactAsync(key.AtScope(ResourceScopeRef.Instance), ifMatch, cancellationToken);
        public Task DeleteExactAsync(ScopedResourceAddress address, string? ifMatch, CancellationToken cancellationToken) { values.Remove(address); return Task.CompletedTask; }
    }

    private sealed class RefreshDeadlineClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        private DeadlineTimer? timer;

        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            timer = new DeadlineTimer(callback, state, dueTime);

        public void FireAfter(TimeSpan elapsed)
        {
            Assert.IsNotNull(timer);
            Assert.AreEqual(elapsed, timer.DueTime);
            now += elapsed;
            timer.Fire();
        }

        private sealed class DeadlineTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            public TimeSpan DueTime { get; private set; } = dueTime;
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) { DueTime = dueTime; return true; }
            public void Dispose() => DueTime = Timeout.InfiniteTimeSpan;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
