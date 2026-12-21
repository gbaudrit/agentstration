using System.Net;
using System.Text;
using Agentstration.Security.Contracts;
using Agentstration.Sources.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.TestFixtures;

internal static class SourceRegistryBehaviorFixtures
{
    internal static SourceRegistryRegistrationProperties Registration(string indexUrl) => new()
    {
        DisplayName = "Test registry",
        IndexUrl = new Uri(indexUrl)
    };

    internal sealed class FakeDocuments : ISourceRegistryDocumentRetriever
    {
        private readonly Queue<RetrievedSourceRegistryDocument> responses = new();
        public List<(Uri Url, string? ETag, DateTimeOffset? LastModified)> Requests { get; } = [];
        public Exception? Failure { get; set; }
        public bool PauseNextRequest { get; set; }
        public TaskCompletionSource<bool> RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Enqueue(RetrievedSourceRegistryDocument response) => responses.Enqueue(response);

        public async Task<RetrievedSourceRegistryDocument> RetrieveAsync(Uri source, string? etag, DateTimeOffset? lastModified, int maximumBytes, SourceRegistryRetrievalContext context, CancellationToken cancellationToken)
        {
            Requests.Add((source, etag, lastModified));
            if (Failure is not null) throw Failure;
            if (PauseNextRequest)
            {
                PauseNextRequest = false;
                RequestStarted.TrySetResult(true);
                await ReleaseRequest.Task.WaitAsync(cancellationToken);
            }
            var response = responses.Dequeue();
            Assert.AreEqual(source, response.RequestedUrl);
            Assert.IsTrue(Encoding.UTF8.GetByteCount(response.Content ?? string.Empty) <= maximumBytes);
            return response;
        }
    }

    internal sealed class MemoryCache : ISourceRegistryCacheStore
    {
        private readonly Dictionary<Guid, SourceRegistryCachedPublication> values = [];
        public Task StoreAsync(SourceRegistryCachedPublication publication, CancellationToken cancellationToken)
        {
            values.Add(publication.ObservationId, publication);
            return Task.CompletedTask;
        }
        public Task<SourceRegistryCachedPublication?> GetAsync(Guid observationId, CancellationToken cancellationToken) =>
            Task.FromResult(values.GetValueOrDefault(observationId));
        public Task RemoveAsync(Guid observationId, CancellationToken cancellationToken)
        {
            values.Remove(observationId);
            return Task.CompletedTask;
        }
        public bool Contains(Guid observationId) => values.ContainsKey(observationId);
    }

    internal sealed class MutableTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
        public void Advance(TimeSpan duration) => value += duration;
    }

    internal sealed class FakeVersion : IAgentstrationVersionProvider
    {
        public string? CurrentVersion { get; set; } = "0.2.0";
    }

    internal sealed class FakeAudit : ISecurityAuditWriter
    {
        public List<SecurityAuditWrite> Entries { get; } = [];
        public Task WriteAsync(SecurityAuditWrite entry, CancellationToken cancellationToken)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

}
