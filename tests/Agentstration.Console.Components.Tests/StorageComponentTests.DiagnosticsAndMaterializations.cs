using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class StorageComponentTests
{
    [TestMethod]
    [DataRow("en-US", "Complete the required mappings", "The storage connection timed out.")]
    [DataRow("fr-FR", "Complétez les liaisons obligatoires", "La connexion au stockage a expiré.")]
    public void StorageDiagnosticsShowOrderedLocalizedCodesWithoutPrivateMessages(
        string locale, string mapping, string timeout)
    {
        using var culture = new TestCultureScope(locale);
        var diagnostics = Enumerable.Range(1, 17)
            .Select(i => new StorageDiagnostic($"storage_fixture_{i}", $"private-detail-{i}")).ToArray();
        diagnostics[0] = new("storage_mapping_incomplete", "private-detail-mapping");
        diagnostics[1] = new("storage_documents_timeout", "private-detail-timeout");
        var client = new StorageClient
        {
            Current = Resource() with
            {
                ObservedState = new(StorageAvailability.Stale, DateTimeOffset.UnixEpoch, null, diagnostics)
            }
        };
        using var context = Setup(client, canWrite: false);
        Navigate(context, client.Current);
        var screen = RenderDetails(context);
        screen.WaitForElement("[data-testid=storage-mapping]");
        SelectSection(context, "diagnostics");
        const string selector = ".resource-editor-view p > code";
        screen.WaitForAssertion(() => Assert.HasCount(16, screen.FindAll(selector)));
        var codes = screen.FindAll(selector);
        CollectionAssert.AreEqual(diagnostics.Take(16).Select(d => d.Code).ToArray(),
            codes.Select(code => code.TextContent).ToArray());
        Assert.Contains(mapping, codes[0].ParentElement!.TextContent);
        Assert.Contains(timeout, codes[1].ParentElement!.TextContent);
        Assert.DoesNotContain("private-detail-", screen.Markup);
        Assert.DoesNotContain("storage_fixture_17", screen.Markup);
        Assert.IsEmpty(screen.FindAll("[data-testid=storage-reconcile]"));
        Assert.AreEqual(0, client.Reconciles);
    }

    [TestMethod]
    [DataRow("en-US", true)]
    [DataRow("en-US", false)]
    [DataRow("fr-FR", true)]
    [DataRow("fr-FR", false)]
    public void MaterializationsDisambiguateNamesShowPublishedVersionAndRespectWriteAccess(
        string locale, bool canWrite)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new MaterializationCatalogHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var context = Setup(new StorageClient(), canWrite: canWrite);
        context.Services.AddSingleton<IDataMaterializationsClient>(new DataMaterializationsApiClient(http));
        var page = context.Render<DataMaterializations>();
        const string rows = "[data-testid=data-materialization-list] tbody tr";
        page.WaitForAssertion(() => Assert.HasCount(2, page.FindAll(rows)));
        foreach (var (space, title, version) in new[] { ("sales", "Sales mapping", "2.0.0"), ("archive", "Archived mapping", "1.0.0") })
        {
            var row = page.FindAll(rows).Single(r => r.TextContent.Contains(title, StringComparison.Ordinal));
            Assert.AreEqual($"{space}/records", row.QuerySelector(".collection-qualified-name code")!.TextContent);
            var owner = Uri.EscapeDataString(Scope.Value);
            var expected = $"/data-materializations/records?namespace={space}&scopeRef={owner}&context={owner}";
            Assert.AreEqual(expected + "#overview", row.QuerySelector(".resource-name-link")!.GetAttribute("href"));
            Assert.Contains(version, row.TextContent);
            Assert.DoesNotContain("0.1.0", row.TextContent);
            Assert.AreEqual(canWrite, row.QuerySelectorAll("a[href]").Any(a => a.GetAttribute("href") == expected + "#versions"));
        }
        Assert.AreEqual(canWrite, page.FindAll("a[href^='/data-materializations/new']").Count > 0);
        Assert.HasCount(1, handler.Requests);
        Assert.AreEqual("GET /api/data-materializations?skip=0&take=20", handler.Requests[0]);
    }

    private sealed class MaterializationCatalogHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = new { type = "string" } } });
            var selection = new StructuralSelection("", [new("title")]);
            var options = new ConversionOptions(JsonSchemaConverter.Draft202012, EntitySet: "Records");
            var converted = JsonSchemaConverter.Convert(schema, selection, options);
            DataMaterializationVersion Version(string value) => new(value, value,
                new("/source", SchemaFormatIds.JsonSchema, options.SourceDialect, schema, "source"),
                new("/target", SchemaFormatIds.CsdlJson, "4.01", converted.Csdl!.Value, value),
                selection, converted.Mapping!, "1", "test", "test", options, [], DateTimeOffset.UnixEpoch, "digest");
            DataMaterializationResource Item(string space, string label, string version) => new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataMaterializationKinds.DataMaterialization,
                Uid = Guid.NewGuid(),
                ScopeRef = Scope,
                Metadata = new() { Name = "records", Namespace = ResourceNamespace.Parse(space) },
                DisplayName = label,
                Versions = [Version("0.1.0"), Version(version)]
            };
            var result = new PagedResponse<DataMaterializationResource>(
                [Item("sales", "Sales mapping", "2.0.0"), Item("archive", "Archived mapping", "1.0.0")], null);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
}
