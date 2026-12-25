using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Components;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class PackInformationTargetTests
{
    [TestMethod]
    public async Task PackOptionsRespectKindsOwnersAndPagingAndRejectUnavailableTargets()
    {
        using var handler = new PackCatalogHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        var client = PackCatalogHandler.Client(http);
        var context = await new ResourceListContextProvider().GetAsync(default);
        var kinds = new[] { PackBindingTargetKind.Storage, PackBindingTargetKind.KnowledgeBinding,
            PackBindingTargetKind.StoreProfile, PackBindingTargetKind.DataSource };
        var preview = new PackInstallationPreview(new() { Publisher = "tests", Name = "kb", Version = "1.0.0" }, [], false)
        {
            TargetScope = ResourceScopeKind.Instance,
            Bindings = kinds.Select(kind => new PackBindingPreview(kind.ToString(), kind, kind.ToString(), null, true, [], null, false)).ToArray()
        };

        var options = await client.LoadAsync(preview, context, default);
        CollectionAssert.AreEquivalent(new[] { PackCatalogHandler.Selection, PackCatalogHandler.BackupSelection },
            options.Choices(PackBindingTargetKind.Storage).Select(choice => choice.Key).ToArray());
        Assert.AreEqual("/instance|default:source", options.Choices(PackBindingTargetKind.DataSource).Single().Key);
        Assert.AreEqual("/instance|default:memory", options.Choices(PackBindingTargetKind.StoreProfile).Single().Key);
        Assert.HasCount(2, options.Choices(PackBindingTargetKind.KnowledgeBinding));
        Assert.IsTrue(options.Satisfies(preview.Bindings[0], PackCatalogHandler.Selection));
        Assert.IsFalse(options.Satisfies(preview.Bindings[1], PackCatalogHandler.Selection));

        handler.DenyStorage = true;
        options = await client.LoadAsync(preview, context, default);
        Assert.IsEmpty(options.Choices(PackBindingTargetKind.Storage));
        Assert.IsFalse(options.Satisfies(preview.Bindings[0], PackCatalogHandler.Selection));
    }
}

internal sealed class PackCatalogHandler : HttpMessageHandler
{
    public const string Selection = "/instance|catalog:docs";
    public const string BackupSelection = "/instance|catalog:docs-backup";
    public static PackBindingPreview StorageBinding => new("destination", PackBindingTargetKind.Storage, "Documentation", null, true, [], null, false);
    public bool DenyStorage { get; set; }
    public static PackInformationTargets Client(HttpClient http) => new(new StoragesApiClient(http), new DataSourcesApiClient(http),
        new StoresApiClient(http), new KnowledgeDefinitionsApiClient(http));

    public static void Register(BunitContext context) => context.Services.AddSingleton(Client(new HttpClient(new PackCatalogHandler())
    { BaseAddress = new("https://agentstration.test/") }));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.AreEqual(HttpMethod.Get, request.Method);
        var scope = ResourceScopeRef.Instance;
        var empty = JsonSerializer.SerializeToElement(new { });
        var storage = new StorageResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "docs", Namespace = new("catalog") },
            Definition = new()
            {
                DisplayName = "Shared documentation",
                Configuration = empty,
                Envelope = empty,
                Type = new() { Type = new("local", scope), TypeUid = Guid.NewGuid(), Version = "1.0.0", SchemaDigest = "schema", ContractDigest = "contract" }
            }
        };
        var binding = new KnowledgeBindingResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            ScopeRef = scope,
            Metadata = new() { Name = "reference" },
            Definition = new(new(new(scope, ResourceNamespace.Default, KnowledgeKinds.Version, "docs"), Guid.NewGuid(), "digest"),
                new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None), [])
        };
        return Task.FromResult(request.RequestUri!.PathAndQuery switch
        {
            "/api/storages?scopeRef=%2Finstance&skip=0&take=100" => DenyStorage
                ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { title = "denied" }) }
                : Ok(new PagedResponse<StorageResource>([
                    storage,
                    storage with { Uid = Guid.NewGuid(), Metadata = storage.Metadata with { Name = "docs-backup" } },
                    storage with { ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) }
                ], null)),
            "/api/datasources" => Ok(new DataSourceResource[]
            {
                new() { ApiVersion = ResourceApiVersions.CoreV1, Kind = DataSourceResourceKinds.DataSource, ScopeRef = scope,
                    Metadata = new() { Name = "source" }, Definition = new() { DisplayName = "Source" } }
            }),
            "/api/knowledge-bindings?skip=0&take=100" => Ok(new PagedResponse<KnowledgeBindingResource>([binding], "more")),
            "/api/knowledge-bindings?skip=1&take=100" => Ok(new PagedResponse<KnowledgeBindingResource>(
                [binding with { Metadata = new() { Name = "second" } }], null)),
            "/api/store-profiles?skip=0&take=100" => Ok(new PagedResponse<StoreProfileDefinitionResource>([new()
            {
                ApiVersion = ResourceApiVersions.CoreV1, Kind = StoreProfileKinds.Definition, ScopeRef = scope,
                Metadata = new() { Name = "memory" },
                Definition = new("Memory", new(new(scope, storage.Namespace, storage.Kind, storage.Name), storage.Uid, 1, "digest"),
                    new("local", "1.0.0", "version"), empty, [])
            }], null)),
            _ => throw new AssertFailedException(request.RequestUri.PathAndQuery)
        });
    }

    private static HttpResponseMessage Ok(object content) => new(HttpStatusCode.OK) { Content = JsonContent.Create(content) };
}
