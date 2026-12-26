using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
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
    [DataRow(true)]
    [DataRow(false)]
    public void SavedMappingOpensDirectlyOnThePinnedVersion(bool readOnly)
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        using var api = new DestinationApi();
        using var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new("http://localhost/") };
        Configure(context, http);

        var saved = api.SeedPinnedMapping();
        var rendered = context.Render<DataSourceStructuredDestination>(parameters => parameters
            .Add(component => component.OwnerScope, ResourceScopeRef.Instance)
            .Add(component => component.Value, saved)
            .Add(component => component.ReadOnly, readOnly));

        rendered.WaitForAssertion(() =>
        {
            var mapping = rendered.Find("[data-testid='materialization-mapping']");
            Assert.Contains("default/feed", mapping.TextContent);
            Assert.Contains("records · 1.0.0", mapping.QuerySelector("a")!.TextContent);
            Assert.Contains("title", mapping.QuerySelector("[data-testid='materialization-rules-panel']")!.TextContent);
            Assert.Contains("SavedRecords", mapping.QuerySelector("[data-testid='materialization-target-panel']")!.TextContent);
            Assert.DoesNotContain("LatestRecords", mapping.TextContent);
            Assert.HasCount(readOnly ? 0 : 1, mapping.QuerySelectorAll("[data-testid='structured-destination-configure']"));
            Assert.IsEmpty(rendered.FindAll("[data-testid='structured-destination-editor']"));
            Assert.DoesNotContain("Inspect mapping", rendered.Markup);
            Assert.IsEmpty(api.Writes);
        });
    }

    [TestMethod]
    [DataRow("existing", false)]
    [DataRow("generate", false)]
    [DataRow("existing", true)]
    [DataRow("generate", true)]
    [DataRow("reuse", false)]
    [DataRow("reuse", true)]
    public async Task PreviewHasNoSideEffectsAndConfirmPinsTheAdoptedModel(string mode, bool includeUnavailable)
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        using var api = new DestinationApi();
        using var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new("http://localhost/") };
        Configure(context, http);
        context.ComponentFactories.AddStub<ReusableSchemaBindingEditor>();
        StructuredIngestionDesign? saved = null;
        var rendered = context.Render<DataSourceStructuredDestination>(parameters => parameters
            .Add(component => component.OwnerScope, ResourceScopeRef.Instance)
            .Add(component => component.OwnerNamespace, ResourceNamespace.Default)
            .Add(component => component.OwnerName, "rss")
            .Add(component => component.Storages, includeUnavailable
                ? [api.Storage with { Uid = Guid.NewGuid(), ObservedState = new(StorageAvailability.Stale, DateTimeOffset.UnixEpoch, null, []) }, api.Storage]
                : [api.Storage])
            .Add(component => component.SampleContent, "<div data-testid='mock-source-sample'></div>")
            .Add(component => component.ValueChanged, value => saved = value));

        async Task PreviewAsync()
        {
            rendered.Find("[data-testid='structured-destination-configure']").Click();
            if (includeUnavailable)
                StringAssert.Contains(rendered.Find("[role=status]").TextContent, "Some Storage resources are unavailable");
            rendered.Find("[data-testid='structured-destination-mode']").Change(mode);
            if (mode != "existing")
            {
                rendered.Find("[data-testid='structured-destination-display-name']").Input("Feed");
                Assert.AreEqual("feed", rendered.Find("[data-testid='structured-destination-name']").GetAttribute("value"));
                var storage = rendered.FindAll("[data-testid='structured-destination-storage'] option:not([value=''])").Single();
                rendered.Find("[data-testid='structured-destination-storage']").Change(storage.GetAttribute("value"));
                if (mode == "generate")
                    rendered.Find("[data-testid='structured-destination-schema-name']").Input("feed-model");
                else
                {
                    var picker = rendered.FindComponent<StructuredModelSchemaPicker>();
                    picker.FindAll("select")[0].Change(api.Schema.Uid.ToString());
                    picker.FindAll("select")[1].Change("1.0.0");
                    Assert.Contains("Records", picker.FindAll("select")[2].TextContent);
                }
            }
            var schema = JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"title":{"type":"string"}}}
                """);
            var source = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = schema } };
            var sourceEditor = rendered.FindComponent<Stub<ReusableSchemaBindingEditor>>().Instance;
            await rendered.InvokeAsync(() => sourceEditor.Parameters.Get(editor => editor.ValueChanged).InvokeAsync(new(source, schema)));
            rendered.Find("[data-testid='structured-destination-preview']").Click();
        }

        await PreviewAsync();
        Assert.IsNotNull(api.Design);
        Assert.AreEqual(mode != "generate", api.Design.Draft.Target is not null);
        if (mode == "reuse")
        {
            Assert.AreEqual(api.Revision.Model.Source, api.Design.Draft.Target!.Reference);
            Assert.AreEqual(api.Revision.EntitySets.Single().Name, api.Design.Draft.EntitySet);
        }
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
        if (mode == "generate")
        {
            rendered.Find("[data-testid='structured-destination-cancel']").Click();
            Assert.IsEmpty(rendered.FindAll("[data-testid='structured-destination-editor']"));
            Assert.IsEmpty(api.Writes);
            Assert.IsNull(saved);
            await PreviewAsync();
        }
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

    [TestMethod]
    public async Task CustomMappingKeepsTheFocusHandlerThroughBothPreviewTransitions()
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        using var api = new DestinationApi();
        using var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new("http://localhost/") };
        Configure(context, http);
        context.ComponentFactories.AddStub<ReusableSchemaBindingEditor>();
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"title":{"type":"string"},"guid":{"type":"string"}}}
            """);
        var source = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = schema } };
        var mapping = JsonSchemaConverter.Convert(schema, new("", [new("title")]), new(JsonSchemaConverter.Draft202012)).Mapping;
        var saved = new StructuredIngestionDesign(new(new(ResourceScopeRef.Instance, api.Space.Namespace, api.Space.Kind, api.Space.Name),
            api.Space.Uid, api.Revision.Uid), api.Revision.EntitySets.Single().Uid, source, JsonSerializer.SerializeToElement(mapping, JsonSerializerOptions.Web));
        var rendered = context.Render<DataSourceStructuredDestination>(parameters => parameters
            .Add(component => component.OwnerScope, ResourceScopeRef.Instance)
            .Add(component => component.Value, saved));

        await rendered.Find("[data-testid='structured-destination-configure']").ClickAsync();
        const string editor = "[data-testid='structured-destination-editor']";
        const string field = "[data-field-path='/guid']";
        Assert.IsFalse(rendered.Find(field).HasAttribute("checked"));
        Assert.IsTrue(rendered.Find(editor).HasAttribute("data-preview-enabled"));
        foreach (var selected in new[] { true, false })
        {
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.PendingPreview = pending.Task;
            var change = rendered.Find(field).ChangeAsync(selected);
            rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Find(editor).HasAttribute("disabled")));
            Assert.IsFalse(rendered.Find(editor).HasAttribute("data-preview-enabled"));
            Assert.AreEqual(selected, rendered.Find(field).HasAttribute("checked"));
            pending.SetResult();
            await change;
            Assert.IsFalse(rendered.Find(editor).HasAttribute("disabled"));
            Assert.AreEqual(selected, rendered.Find(field).HasAttribute("checked"));
            Assert.HasCount(selected ? 1 : 0, rendered.FindAll("input[aria-label='Target name for guid']"));
            Assert.AreEqual(1, context.JSInterop.Invocations.Count(call => call.Identifier == "agentstrationDataSources.bindMappingFocus"));
        }
        Assert.IsEmpty(api.Writes);
    }

    private static void Configure(BunitContext context, HttpClient http)
    {
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IStoresClient>(new StoresApiClient(http));
        context.Services.AddSingleton<ISchemasClient>(new SchemasApiClient(http));
        context.Services.AddSingleton<IStructuredModelsClient>(new StructuredModelsApiClient(http));
        context.Services.AddSingleton<IDataMaterializationsClient>(new DataMaterializationsApiClient(http));
        context.JSInterop.SetupVoid("agentstrationDataSources.bindMappingFocus", _ => true).SetVoidResult();
    }

    internal sealed class DestinationApi : HttpMessageHandler
    {
        private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
        public StorageResource Storage { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Uid = Guid.NewGuid(),
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "postgresql" },
            Generation = 1,
            Definition = new() { DisplayName = "PostgreSQL", Type = null!, Configuration = Empty, Envelope = Empty }
        };
        public List<string> Writes { get; } = [];
        private DataMaterializationResource? pinned;
        public Task? PendingPreview { get; set; }
        public DataMaterializationPreviewRequest? Design { get; private set; }
        public DataMaterializationPreview? PreviousPreview { get; private set; }
        public ConfirmDataMaterializationRequest? Confirmation { get; private set; }
        public StoreResource Space { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreResourceKinds.Store,
            Uid = Guid.NewGuid(),
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "feed" },
            Definition = new("Feed", null!)
        };
        private static readonly SchemaVersionReference Reference = new()
        {
            Name = "feed-model",
            Version = "1.0.0",
            Namespace = ResourceNamespace.Default,
            ScopeRef = ResourceScopeRef.Instance
        };
        public StoreModelRevision Revision { get; } = new(Guid.NewGuid(), "1.0.0",
            new("", SchemaFormatIds.CsdlJson, "4.01", Empty, "hash", Reference), [new(Guid.NewGuid(), "Records")], DateTimeOffset.UnixEpoch);

        public SchemaResource Schema { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            Uid = Guid.NewGuid(),
            ScopeRef = Reference.ScopeRef,
            Metadata = new() { Name = Reference.Name },
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Shared feed",
                Format = SchemaFormatIds.CsdlJson,
                Dialect = "4.01",
                Content = JsonSchemaConverter.Convert(
                    JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"title":{"type":"string"}}}"""),
                    new("", [new("title")]), new(JsonSchemaConverter.Draft202012, EntitySet: "Records")).Csdl!.Value
            }
        };

        public StructuredIngestionDesign SeedPinnedMapping()
        {
            var content = JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = new { type = "string" } } });
            var selection = new StructuralSelection("", [new("title")]);
            DataMaterializationVersion Version(string version, string entitySet)
            {
                var options = new ConversionOptions(JsonSchemaConverter.Draft202012, EntitySet: entitySet);
                var converted = JsonSchemaConverter.Convert(content, selection, options);
                return new(version, version,
                    new("/source", SchemaFormatIds.JsonSchema, options.SourceDialect, content, "source"),
                    new("/target", SchemaFormatIds.CsdlJson, "4.01", converted.Csdl!.Value, version),
                    selection, converted.Mapping!, "1", "test", "test", options, [], DateTimeOffset.UnixEpoch, "digest");
            }
            pinned = new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataMaterializationKinds.DataMaterialization,
                Uid = Guid.NewGuid(),
                ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "records" },
                DisplayName = "Records",
                Versions = [Version("2.0.0", "LatestRecords"), Version("1.0.0", "SavedRecords")]
            };
            return new(new(new(ResourceScopeRef.Instance, Space.Namespace, Space.Kind, Space.Name), Space.Uid, Revision.Uid),
                Revision.EntitySets.Single().Uid)
            {
                Materialization = new(new(ResourceScopeRef.Instance, pinned.Namespace, pinned.Kind, pinned.Name), pinned.Uid, "1.0.0", "1.0.0")
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/data-materializations/preview")
            {
                if (PendingPreview is { } pending) await pending.WaitAsync(cancellationToken);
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
            if (request.Method != HttpMethod.Get && !(request.Method == HttpMethod.Post && path == "/api/store-profiles/compatible-types"))
                Writes.Add(path);
            if (path == "/api/data-materializations/confirm")
            {
                Confirmation = await request.Content!.ReadFromJsonAsync<ConfirmDataMaterializationRequest>(cancellationToken);
                var publication = Confirmation!.Publication;
                var preview = PreviousPreview!;
                pinned = new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = DataMaterializationKinds.DataMaterialization,
                    Uid = Guid.NewGuid(),
                    ScopeRef = ResourceScopeRef.Instance,
                    Metadata = new() { Name = publication.Name },
                    DisplayName = publication.DisplayName,
                    Versions = [new(publication.Version, publication.ExpectedFingerprint, preview.Source, preview.Target!,
                        preview.Selection!, preview.Mapping!, "1", "test", preview.ConverterVersion, preview.Options,
                        preview.Diagnostics, DateTimeOffset.UnixEpoch, "digest")]
                };
                return Reply(new StructuredIngestionDesign(new(new(ResourceScopeRef.Instance, Space.Namespace, Space.Kind, Space.Name),
                    Space.Uid, Revision.Uid), Revision.EntitySets.Single().Uid)
                {
                    Materialization = new(new(ResourceScopeRef.Instance, pinned.Namespace, pinned.Kind, pinned.Name),
                        pinned.Uid, publication.Version, publication.ExpectedFingerprint)
                });
            }
            return path switch
            {
                "/api/store-profiles/compatible-types" => Reply(new StoreProfileTypeOption[]
                {
                    new(new("fixture-documents", "1.0.0", "digest"), "Documents", JsonSerializer.SerializeToElement(new { }),
                        [new("check_model", "asc.documents/1", "1.0.0")])
                }),
                "/api/schemas" => Reply(new { value = new[] { Schema } }),
                "/api/schemas/feed-model/versions" => Reply(new
                {
                    value = new[] { new SchemaVersionResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1, Kind = SchemaResourceKinds.SchemaVersion, Uid = Guid.NewGuid(),
                        ScopeRef = Schema.ScopeRef, Metadata = new() { Name = "feed-model-1" },
                        SchemaUid = Schema.Uid, SchemaName = Schema.Name, SchemaNamespace = ResourceNamespace.Default,
                        SchemaGeneration = Schema.Generation, Version = Reference.Version, Format = Schema.Definition.Format,
                        Dialect = Schema.Definition.Dialect, Content = Schema.Definition.Content, DefinitionHash = "hash",
                        PublishedAt = DateTimeOffset.UnixEpoch
                    } }
                }),
                _ when request.Method == HttpMethod.Get && pinned is { } stored && path == $"/api/data-materializations/{stored.Name}" => Reply(stored),
                "/api/data-materializations" => Reply(new { value = Array.Empty<DataMaterializationResource>() }),
                "/api/stores" when request.Method == HttpMethod.Get => Reply(new { value = new[] { Space with { ModelRevisions = [Revision] } } }),
                "/api/stores" or "/api/stores/feed" => Reply(Space),
                "/api/stores/feed/adopt" => Reply(Space with { ModelRevisions = [Revision] }),
                _ => throw new AssertFailedException("Unexpected API request: " + path)
            };
        }

        private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(value),
            Headers = { ETag = new("\"1\"") }
        };
    }
}
