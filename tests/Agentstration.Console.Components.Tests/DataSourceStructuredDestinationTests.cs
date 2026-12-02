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
        context.Services.AddSingleton<IDataMaterializationsClient>(new DataMaterializationsApiClient(http));
        context.ComponentFactories.AddStub<ReusableSchemaBindingEditor>();
        StructuredIngestionDesign? saved = null;
        var rendered = context.Render<DataSourceStructuredDestination>(parameters => parameters
            .Add(component => component.OwnerScope, ResourceScopeRef.Instance)
            .Add(component => component.OwnerNamespace, ResourceNamespace.Default)
            .Add(component => component.OwnerName, "rss")
            .Add(component => component.Storages, [api.Storage])
            .Add(component => component.SampleContent, "<div data-testid='mock-source-sample'></div>")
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
        rendered.Find("[data-testid='structured-destination-preview']").Click();
        Assert.IsNotNull(api.Design);
        Assert.AreEqual(mode == "existing", api.Design.Draft.Target is not null);
        Assert.AreEqual("title", api.PreviousPreview!.Selection!.Properties.Single().SourceName);
        var sourcePanel = rendered.Find("[data-testid='materialization-source-panel']");
        Assert.IsNotNull(sourcePanel.QuerySelector("[data-source-pointer='/title']"));
        StringAssert.Contains(sourcePanel.QuerySelector("[aria-current='true']")!.TextContent, "Root object");
        Assert.IsNotNull(sourcePanel.QuerySelector("[data-testid='mock-source-sample']"));
        var rulesPanel = rendered.Find("[data-testid='materialization-rules-panel']");
        Assert.IsNotNull(rulesPanel.QuerySelector("[data-testid='structured-materialization-node']"));
        StringAssert.Contains(rulesPanel.TextContent, "Single record");
        var targetPanel = rendered.Find("[data-testid='materialization-target-panel']");
        Assert.IsNotNull(targetPanel.QuerySelector("[data-testid='structured-destination-mode']"));
        StringAssert.Contains(targetPanel.QuerySelector("[data-testid='materialization-target-tree']")!.TextContent, "Generated key");
        Assert.IsEmpty(api.Writes);
        Assert.IsNull(saved);

        rendered.FindAll("button").Single(button => button.TextContent.Trim() == "Customize mapping").Click();
        Assert.IsNotNull(rendered.Find("[data-testid='materialization-rules-panel'] [data-field-path='/title']"));
        rendered.Find("[data-testid='structured-destination-apply']").Click();
        Assert.IsNotNull(saved);
        Assert.AreEqual(api.Space.Uid, saved.Destination.Uid);
        Assert.AreEqual(api.Revision.Uid, saved.Destination.ModelRevisionUid);
        Assert.AreEqual(api.Revision.EntitySets.Single().Uid, saved.EntitySetUid);
        Assert.IsNotNull(saved.Materialization);
        Assert.AreEqual(mode == "existing", api.Confirmation?.ExistingSpace is not null);
        Assert.AreEqual(mode == "generate", api.Confirmation?.SharedSchema is not null);
        CollectionAssert.AreEqual(new[] { "/api/data-materializations/confirm" }, api.Writes);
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
        public DataMaterializationPreviewRequest? Design { get; private set; }
        public DataMaterializationPreview? PreviousPreview { get; private set; }
        public ConfirmDataMaterializationRequest? Confirmation { get; private set; }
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
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/data-materializations/preview")
            {
                Design = await request.Content!.ReadFromJsonAsync<DataMaterializationPreviewRequest>(cancellationToken);
                var source = Design!.Draft.Source.Inline!;
                var options = new ConversionOptions(JsonSchemaConverter.Draft202012);
                var recommended = JsonSchemaConverter.Recommend(source.Content, options);
                var selection = Design.Draft.Selection ?? recommended.Recommended!;
                var converted = JsonSchemaConverter.Convert(source.Content, selection, options);
                PreviousPreview = new(new("/source", source.Format, source.Dialect, source.Content, "source"),
                    new("/target", SchemaFormatIds.CsdlJson, "4.01", converted.Csdl!.Value, "target"), recommended,
                    selection, converted.Mapping, options, [], "test", "preview");
                return Reply(PreviousPreview);
            }
            if (request.Method == HttpMethod.Post) Writes.Add(path);
            if (path == "/api/data-materializations/confirm")
            {
                Confirmation = await request.Content!.ReadFromJsonAsync<ConfirmDataMaterializationRequest>(cancellationToken);
                return Reply(new StructuredIngestionDesign(new(new(ResourceScopeRef.Instance, Space.Namespace, Space.Kind, Space.Name),
                    Space.Uid, Revision.Uid), Revision.EntitySets.Single().Uid)
                {
                    Materialization = new(new(ResourceScopeRef.Instance, ResourceNamespace.Default, DataMaterializationKinds.DataMaterialization,
                        Confirmation!.Publication.Name), Guid.NewGuid(), Confirmation.Publication.Version, Confirmation.Publication.ExpectedFingerprint)
                });
            }
            return path switch
            {
                "/api/schemas" => Reply(new { value = Array.Empty<SchemaResource>() }),
                "/api/data-materializations" => Reply(new { value = Array.Empty<DataMaterializationResource>() }),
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
