using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task StoreProducersRefreshAndReadTheirOwnEntitySetsIndependently()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost"));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var fixture = await PrepareAsync(services);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, false, legacyCollections: false);

        var logical = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json(
            """{"type":"object","properties":{"dataset":{"type":"string"}}}"""));
        var model = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
            {
              "$Version": "4.01",
              "$EntityContainer": "Structured.Container",
              "Structured": {
                "Record": { "$Kind": "EntityType", "$Key": ["Id"],
                  "Id": { "$Type": "Edm.Guid" }, "dataset": { "$Nullable": true } },
                "Container": { "$Kind": "EntityContainer",
                  "First": { "$Collection": true, "$Type": "Structured.Record" },
                  "Second": { "$Collection": true, "$Type": "Structured.Record" }
                }
              }
            }
            """), SchemaFormatIds.CsdlJson, "4.01");
        var stores = services.GetRequiredService<StoreService>();
        var draft = await stores.CreateAsync(new("partitioned-store", "Partitioned Store", Owner,
            NewProfile: storage.Profile("Partitioned Store") with { ExpectedModel = model }), ct);
        var adopted = await stores.AdoptAsync(Owner, draft.Value.Namespace, draft.Value.Name,
            new("1.0.0", SchemaFormatIds.CsdlJson, model), draft.ETag, ct);
        var address = new ScopedResourceAddress(Owner, adopted.Value.Namespace, adopted.Value.Kind, adopted.Value.Name);
        var revision = adopted.Value.ModelRevisions.Single();
        var destination = new StoreReference(address, adopted.Value.Uid, revision.Uid);
        var mappings = services.GetRequiredService<DataMaterializationService>();
        var sources = services.GetRequiredService<DataSourceManagementService>();
        var producers = services.GetRequiredService<StoreProducerRegistry>();
        var first = await CreateSourceAsync("First", "first-feed");
        var second = await CreateSourceAsync("Second", "second-feed");
        var firstBinding = await ConfigureAsync(first.Source, first.EntitySet, first.Mapping);
        var secondBinding = await ConfigureAsync(second.Source, second.EntitySet, second.Mapping);

        var refresh = services.GetRequiredService<StoreProducerRefreshService>();
        var refreshedFirst = await refresh.RefreshAsync(address, firstBinding, ct);
        Assert.AreEqual(StoreProducerFreshness.Fresh, refreshedFirst.State, refreshedFirst.Binding.Failure);
        Assert.IsNull((await GetAsync()).Producers.Single(binding => binding.Uid == secondBinding).Publication);

        var refreshedSecond = await refresh.RefreshAsync(address, secondBinding, ct);
        Assert.AreEqual(StoreProducerFreshness.Fresh, refreshedSecond.State, refreshedSecond.Binding.Failure);
        var final = await GetAsync();
        var retainedFirst = final.Producers.Single(binding => binding.Uid == firstBinding).Publication;
        Assert.AreEqual(refreshedFirst.Binding.Publication?.ExecutionUid, retainedFirst?.ExecutionUid);
        Assert.AreEqual(refreshedFirst.Binding.Publication?.Digest, retainedFirst?.Digest);
        Assert.AreNotEqual(refreshedFirst.Binding.Publication!.ExecutionUid, refreshedSecond.Binding.Publication!.ExecutionUid);
        await VerifyPublicationAsync(first.Source, first.EntitySet, refreshedFirst.Binding.Publication.ExecutionUid, "first-feed");
        await VerifyPublicationAsync(second.Source, second.EntitySet, refreshedSecond.Binding.Publication.ExecutionUid, "second-feed");

        async Task<StoreResource> GetAsync() => (await stores.GetAsync(Owner, address.Namespace, address.Name, ct)).Value;

        async Task<(DataSourceResource Source, Guid EntitySet, DataMaterializationReference Mapping)> CreateSourceAsync(string entitySet, string name)
        {
            var set = revision.EntitySets.Single(item => item.Name == entitySet);
            var request = new DataMaterializationPreviewRequest(new(logical, new("", [new("dataset")]), model, EntitySet: entitySet),
                Owner, adopted.Value.Namespace);
            var preview = await mappings.PreviewAsync(request, ct);
            Assert.IsNotNull(preview.Fingerprint, JsonSerializer.Serialize(preview.Diagnostics));
            var mapping = await mappings.PublishAsync(new(name, name, "1.0.0", request, preview.Fingerprint), ct);
            var defined = Source(name, fixture, JsonSerializer.SerializeToElement(new { dataset = name }));
            var source = (await sources.CreateAsync(defined with
            {
                Definition = defined.Definition with
                {
                    Dataset = defined.Definition.Dataset! with
                    {
                        Storage = null,
                        Structured = new(destination, set.Uid) { Materialization = mapping }
                    }
                }
            }, ct)).Value;
            return (source, set.Uid, mapping);
        }

        async Task<Guid> ConfigureAsync(DataSourceResource source, Guid entitySet, DataMaterializationReference mapping)
        {
            var identity = new StoreProducerReference(new(Owner, source.Namespace, source.Kind, source.Name), source.Uid, source.Generation);
            var binding = Guid.NewGuid();
            var current = await stores.GetAsync(Owner, address.Namespace, address.Name, ct);
            await producers.ConfigureAsync(address, binding, new(identity, new(entitySet), new(TimeSpan.FromHours(1), true), mapping),
                current.ETag, ct);
            return binding;
        }

        async Task VerifyPublicationAsync(DataSourceResource source, Guid entitySet, Guid execution, string expected)
        {
            var acquisition = (await services.GetRequiredService<DataSourceAcquisitionService>()
                .ListAsync(source.Namespace, source.Name, Owner, ct)).Single();
            Assert.AreEqual(execution, acquisition.Uid);
            Assert.AreEqual(destination.Uid, acquisition.Publication!.Store!.StoreUid);
            Assert.AreEqual(entitySet, acquisition.Publication.Store.EntitySetUid);
            var path = $"/api/datasourceacquisitions/{acquisition.Name}/documents";
            var description = (await client.GetFromJsonAsync<DataSourceDocumentDescription>(path + "/capabilities", ct))!;
            using var response = await client.PostAsJsonAsync(path + "/query",
                new DataSourceDocumentQueryRequest { Profile = description.Selection.Contract.Profile, Query = Empty }, ct);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            var query = (await response.Content.ReadFromJsonAsync<DataSourceDocumentQueryResult>(ct))!;
            Assert.AreEqual(expected, query.Page.Documents.Single().Value.GetProperty("dataset").GetString());
        }
    }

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
