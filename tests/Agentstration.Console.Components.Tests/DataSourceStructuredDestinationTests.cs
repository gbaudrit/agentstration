using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSpaces;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class DataSourceStructuredDestinationTests
{
    [TestMethod]
    [DataRow("existing")]
    [DataRow("generate")]
    public async Task PreviewHasNoSideEffectsAndConfirmPinsTheAdoptedModel(string mode)
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        using var api = new DestinationApi();
        using var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new("http://localhost/") };
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IDataSpacesClient>(new DataSpacesApiClient(http));
        context.Services.AddSingleton<ISchemasClient>(new SchemasApiClient(http));
        context.Services.AddSingleton<IStructuredModelsClient>(new StructuredModelsApiClient(http));
        context.ComponentFactories.AddStub<ReusableSchemaBindingEditor>();
        StructuredIngestionDesign? saved = null;
        var rendered = context.Render<DataSourceStructuredDestination>(parameters => parameters
            .Add(component => component.OwnerScope, ResourceScopeRef.Instance)
            .Add(component => component.OwnerNamespace, ResourceNamespace.Default)
            .Add(component => component.Storages, [api.Storage])
            .Add(component => component.ValueChanged, value => saved = value));
        rendered.Find("[data-testid='structured-destination-configure']").Click();
        rendered.Find("[data-testid='structured-destination-mode']").Change(mode);
        if (mode == "generate")
        {
            rendered.Find("[data-testid='structured-destination-display-name']").Input("Feed");
            Assert.AreEqual("feed", rendered.Find("[data-testid='structured-destination-name']").GetAttribute("value"));
            rendered.Find("[data-testid='structured-destination-storage']").Change(api.Storage.Uid.ToString());
            rendered.Find("[data-testid='structured-destination-schema-name']").Input("feed-model");
        }
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"title":{"type":"string"}}}
            """);
        var source = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = schema.RootElement } };
        var sourceEditor = rendered.FindComponent<Stub<ReusableSchemaBindingEditor>>().Instance;
        await rendered.InvokeAsync(() => sourceEditor.Parameters.Get(editor => editor.ValueChanged).InvokeAsync(new(source, schema.RootElement)));
        rendered.Find("[data-field-path='/title']").Change(true);
        rendered.Find("[data-testid='structured-destination-preview']").Click();
        Assert.IsNotNull(api.Design);
        Assert.AreEqual(mode == "existing", api.Design.ExistingModel is not null);
        Assert.AreEqual("title", api.Design.Selection.Properties.Single().SourceName);
        Assert.IsEmpty(api.Writes);
        Assert.IsNull(saved);

        rendered.Find("[data-testid='structured-destination-apply']").Click();
        Assert.IsNotNull(saved);
        Assert.AreEqual(api.Space.Uid, saved.Destination.Uid);
        Assert.AreEqual(api.Revision.Uid, saved.Destination.ModelRevisionUid);
        Assert.AreEqual(api.Revision.EntitySets.Single().Uid, saved.EntitySetUid);
        CollectionAssert.AreEqual(mode == "existing" ? Array.Empty<string>() :
            new[] {"/api/schemas/structured-model/schema", "/api/schemas/feed-model/versions", "/api/data-spaces", "/api/data-spaces/feed/adopt"}, api.Writes);
    }

    internal sealed class DestinationApi : HttpMessageHandler
    {
        private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
        public StorageResource Storage { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = StorageResourceKinds.Storage, Uid = Guid.NewGuid(), ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "postgresql" }, Generation = 1,
            Definition = new() { DisplayName = "PostgreSQL", Type = null!, Configuration = Empty, Envelope = Empty }
        };
        public List<string> Writes { get; } = [];
        public StructuredModelPreviewRequest? Design { get; private set; }
        public DataSpaceResource Space { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = DataSpaceResourceKinds.DataSpace, Uid = Guid.NewGuid(), ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "feed" }, Definition = new("Feed", null!)
        };
        private static readonly SchemaVersionReference Reference = new()
        {
            Name = "feed-model", Version = "1.0.0", Namespace = ResourceNamespace.Default, ScopeRef = ResourceScopeRef.Instance
        };
        public DataSpaceModelRevision Revision { get; } = new(Guid.NewGuid(), "1.0.0",
            new("", SchemaFormatIds.CsdlJson, "4.01", Empty, "hash", Reference), [new(Guid.NewGuid(), "Records")], DateTimeOffset.UnixEpoch);
        private readonly SchemaResource schema = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = SchemaResourceKinds.Schema, Uid = Guid.NewGuid(), ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "feed-model" }, Generation = 1,
            Definition = new() { DisplayName = "Feed model", Format = SchemaFormatIds.CsdlJson, Dialect = "4.01", Content = Empty, SourceEvidence = Empty }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/schemas/structured-model/preview")
            {
                Design = await request.Content!.ReadFromJsonAsync<StructuredModelPreviewRequest>(cancellationToken);
                return Reply(new StructuredModelPreview(SchemaFormatIds.CsdlJson, "4.01", Design!.ExistingModel is null ? Empty : null,
                    new("", "Records", [new("title", "title", [])], new("Id", KeySupplyKind.GeneratedGuid, null)), [], Empty, "preview"));
            }
            if (request.Method == HttpMethod.Post) Writes.Add(path);
            return path switch
            {
                "/api/schemas" => Reply(new { value = Array.Empty<SchemaResource>() }),
                "/api/schemas/structured-model/schema" => Reply(schema),
                "/api/schemas/feed-model/versions" => Reply(new SchemaVersionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1, Kind = SchemaResourceKinds.SchemaVersion, Uid = Guid.NewGuid(), ScopeRef = ResourceScopeRef.Instance,
                    Metadata = new() { Name = "feed-model-published" }, SchemaUid = schema.Uid, SchemaName = schema.Name,
                    SchemaNamespace = ResourceNamespace.Default, SchemaGeneration = schema.Generation, Version = "1.0.0",
                    Format = SchemaFormatIds.CsdlJson, Dialect = "4.01", Content = Empty, DefinitionHash = "hash", PublishedAt = DateTimeOffset.UnixEpoch
                }),
                "/api/data-spaces" when request.Method == HttpMethod.Get => Reply(new { value = new[] { Space with { ModelRevisions = [Revision] } } }),
                "/api/data-spaces" or "/api/data-spaces/feed" => Reply(Space),
                "/api/data-spaces/feed/adopt" => Reply(Space with { ModelRevisions = [Revision] }),
                _ => throw new AssertFailedException("Unexpected API request: " + path)
            };
        }

        private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(value), Headers = { ETag = new("\"1\"") }
        };
    }
}
