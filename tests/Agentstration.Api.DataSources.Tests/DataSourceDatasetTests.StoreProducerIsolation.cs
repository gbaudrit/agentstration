using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task StoreProducerReservationsRejectOverlappingWritersAndLateEvidence()
    {
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost"));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, false, legacyCollections: false);
        var design = await storage.AdoptAsync(factory.Services, Owner, "producer-store", StructuredStorageFixture.InlineSchema(
            StructuredStorageFixture.Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}""")), ["dataset"]);
        var first = await CreateSourceAsync("first-producer");
        var second = await CreateSourceAsync("second-producer");
        var address = design.Destination.Address;
        var stores = factory.Services.GetRequiredService<StoreService>();
        var registry = factory.Services.GetRequiredService<StoreProducerRegistry>();
        var ingestion = factory.Services.GetRequiredService<IStructuredIngestion>();
        var store = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, default);
        var firstUid = Guid.NewGuid();
        var secondUid = Guid.NewGuid();

        var results = await Task.WhenAll(TryConfigureAsync(firstUid, first), TryConfigureAsync(secondUid, second));
        Assert.AreEqual(1, results.Count(value => value));
        var (winner, loser, winnerUid, loserUid) = results[0] ? (first, second, firstUid, secondUid) : (second, first, secondUid, firstUid);
        store = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, default);
        Assert.AreEqual(winner.Uid, store.Value.Producers.Single().Configuration.Producer.Uid);
        var overlap = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            registry.ConfigureAsync(address, loserUid, Binding(loser), store.ETag, default));
        Assert.AreEqual("store_producer_overlap", overlap.Code);
        var denied = await Assert.ThrowsExactlyAsync<StoreException>(() => ingestion.AdmitAsync(design, SourceAddress(loser), default));
        Assert.AreEqual("store_producer_write_denied", denied.Code);

        var admitted = await ingestion.AdmitAsync(design, SourceAddress(winner), default);
        var detached = await registry.DetachAsync(address, winnerUid, store.ETag, default);
        var replaced = await registry.ConfigureAsync(address, loserUid, Binding(loser), detached.ETag, default);
        var time = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var late = await Assert.ThrowsExactlyAsync<StoreException>(() => ingestion.RecordPublicationAsync(admitted,
            new(Guid.NewGuid(), "late-publication", "late-digest", time, time), default));
        Assert.AreEqual("store_producer_write_denied", late.Code);
        var current = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, default);
        Assert.AreEqual(replaced.ETag, current.ETag);
        Assert.AreEqual(loser.Uid, current.Value.Producers.Single().Configuration.Producer.Uid);
        Assert.IsNull(current.Value.Producers.Single().Publication);

        async Task<bool> TryConfigureAsync(Guid uid, DataSourceResource producer)
        {
            try
            {
                await registry.ConfigureAsync(address, uid, Binding(producer), store.ETag, default);
                return true;
            }
            catch (ResourceConcurrencyException) { return false; }
            catch (StoreException exception) when (exception.Code == "store_producer_conflict") { return false; }
        }

        async Task<DataSourceResource> CreateSourceAsync(string name)
        {
            var source = Source(name, fixture, JsonSerializer.SerializeToElement(new { dataset = name }));
            return (await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(source with
            { Definition = source.Definition with { Dataset = source.Definition.Dataset! with { Storage = null, Structured = design } } }, default)).Value;
        }

        static ScopedResourceAddress SourceAddress(DataSourceResource producer) =>
            new(producer.ScopeRef!.Value, producer.Namespace, producer.Kind, producer.Name);

        static StoreProducerBindingInput Binding(DataSourceResource producer) =>
            new(new(SourceAddress(producer), producer.Uid, producer.Generation), new(), new(TimeSpan.FromHours(1), false));
    }
}
