using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class DataSourceQueryViewsTests
{
    [TestMethod]
    [DataRow("en-US", "Latest published version")]
    [DataRow("fr-FR", "Dernière version publiée")]
    public async Task QueryPublicationChoicesPinExactRetainedAcquisition(string locale, string latest)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new QueryHandler();
        using var context = await AuthoringContextAsync(handler);
        context.WithCollectionPresentation();
        var valid = handler.StructuredAcquisition();
        DataSourceAcquisitionResource Other(string name) =>
            valid with { Uid = Guid.NewGuid(), Metadata = new() { Name = name } };
        DataSourceAcquisitionResource[] acquisitions =
        [
            Other("failed") with { State = DataSourceAcquisitionState.Failed },
            Other("retiring") with { ContentRetiringAt = valid.CreatedAt },
            Other("retired") with { ContentRetiredAt = valid.CreatedAt },
            Other("no-store") with { Publication = valid.Publication! with { Store = null } },
            Other("wrong-scope") with { LogicalScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) },
            valid
        ];
        var page = context.Render<DataSourceQueries>(p => p.Add(c => c.Source, handler.Source)
            .Add(c => c.Acquisitions, acquisitions).Add(c => c.ShowTools, true));
        const string query = "[data-testid=dataset-tool-query]";
        const string version = "[data-testid=dataset-tool-query-version]";
        const string publish = "[data-testid=dataset-query-tool-publish]";
        var uid = handler.Query.Uid.ToString();
        page.WaitForElement(query);
        Assert.HasCount(2, page.FindAll(query + " option"));
        var only = page.Find($"{query} option[value='{uid}']");
        Assert.Contains("Only alpha", only.TextContent);
        Assert.Contains("default/only-alpha", only.TextContent);
        Assert.IsEmpty(page.FindAll(version));
        await page.Find(query).ChangeAsync(uid);
        var versions = page.WaitForElement(version);
        Assert.AreEqual(latest, versions.QuerySelector("option[value='']")!.TextContent.Trim());
        Assert.IsNotNull(page.Find($"label[for='{versions.Id}']"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(versions.GetAttribute("aria-describedby")));
        Assert.AreEqual("A", versions.QuerySelector("option[value='A']")!.TextContent.Trim());
        await versions.ChangeAsync("A");
        await page.Find("[data-testid=dataset-query-tool-display-name]").InputAsync("Beta query tool");
        await page.Find("[data-testid=dataset-query-tool-mode]").ChangeAsync("exact");
        var retained = page.FindAll("select").Single(select => select.QuerySelector($"option[value='{valid.Uid}']") is not null);
        var options = retained.QuerySelectorAll("option");
        Assert.HasCount(2, options);
        Assert.AreEqual("", options[0].GetAttribute("value"));
        Assert.AreEqual(valid.Name, options[1].TextContent);
        Assert.AreEqual(valid.Uid.ToString(), options[1].GetAttribute("value"));
        Assert.IsTrue(page.Find(publish).HasAttribute("disabled"));
        await retained.ChangeAsync(valid.Uid.ToString());
        Assert.IsFalse(page.Find(publish).HasAttribute("disabled"));
        await page.Find(publish).ClickAsync();
        Assert.AreEqual("A", handler.Publication?.QueryVersion);
        Assert.AreEqual(new DataSourceQueryAcquisitionPin(valid.Name, valid.Uid), handler.Publication?.Acquisition);
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task PublishedSnapshotMemberIsExplicitAndClearsPriorPreview(string locale)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new QueryHandler(snapshot: true);
        using var context = await AuthoringContextAsync(handler);
        context.WithCollectionPresentation();
        var page = RenderQuery(context, handler);
        var summary = page.FindComponent<DataSourceQueryConfigurationSummary>();
        Assert.HasCount(2, summary.FindAll(".configuration-key"));
        var source = summary.Find("a.resource-name-link");
        Assert.AreEqual(handler.Source.Definition.DisplayName, source.TextContent.Trim());
        Assert.Contains("/data-sources/alerts?", source.GetAttribute("href")!);
        Assert.Contains("#queries", source.GetAttribute("href")!);
        Assert.AreEqual("title, subtitle, Id", summary.Find(".configuration-value").TextContent.Trim());
        DataSourceScreenTestSupport.Select(page, "preview");
        const string member = "[data-testid=snapshot-member]";
        const string run = "[data-testid=query-preview-run]";
        Assert.IsEmpty(page.FindAll(member));
        Assert.IsTrue(page.Find(run).HasAttribute("disabled"));
        await page.Find("[data-testid=query-preview-version]").ChangeAsync(handler.PublishedVersion);
        var selector = page.WaitForElement(member);
        var options = selector.QuerySelectorAll("option");
        Assert.HasCount(2, options);
        Assert.AreEqual("", options[0].GetAttribute("value"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(options[0].TextContent));
        Assert.AreEqual("direct", options[1].TextContent);
        Assert.AreEqual("direct", options[1].GetAttribute("value"));
        await selector.ChangeAsync("direct");
        await page.Find(run).ClickAsync();
        Assert.AreEqual("direct", handler.Execution?.Contribution);
        Assert.IsNull(handler.Execution?.AcquisitionId);
        Assert.Contains("direct", page.Find("[data-testid=snapshot-evidence]").TextContent);
        var result = page.Find("[data-testid=query-preview-result]");
        Assert.AreEqual("title", result.QuerySelector("th[scope=col]")!.TextContent.Trim());
        Assert.AreEqual("Fixture result", result.QuerySelector("tbody td")!.TextContent.Trim());
        await page.Find(member).ChangeAsync("");
        Assert.IsEmpty(page.FindAll("[data-testid=query-preview-result], [data-testid=snapshot-evidence]"));
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task SavedQueryExecutionShowsResolvedDocumentAndClearsOnVersionChange(string locale)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new QueryHandler(snapshot: true);
        using var context = await AuthoringContextAsync(handler);
        context.WithCollectionPresentation();
        var page = context.Render<DataSourceQueries>(p => p.Add(c => c.Source, handler.Source));
        await page.WaitForElement("[data-testid=dataset-query-edit]").ClickAsync();
        const string version = "[data-testid=dataset-query-run-version]";
        const string output = "[data-testid=dataset-query-result]";
        await page.WaitForElement(version).ChangeAsync("A");
        await page.Find("[data-testid=dataset-query-run]").ClickAsync();
        var rendered = page.WaitForElement(output);
        Assert.AreEqual("A", QueryHelpers.ParseQuery(handler.ExecutionQuery!)["version"].ToString());
        var result = JsonSerializer.Deserialize<DataSourceQueryExecutionResult>(rendered.TextContent);
        Assert.IsNotNull(result);
        Assert.AreEqual(handler.Query.Uid, result.Query.QueryUid);
        Assert.AreEqual("successful", result.Result.AcquisitionId);
        var document = result.Result.Page.Documents.Single();
        Assert.AreEqual("record", document.Id);
        Assert.AreEqual("Fixture result", document.Value.GetProperty("title").GetString());
        await page.Find(version).ChangeAsync("");
        Assert.IsEmpty(page.FindAll(output));
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task AcquisitionDocumentsFilterProfilesAndReplaceEachResultPage(string locale)
    {
        using var culture = new TestCultureScope(locale);
        using var fixture = new QueryHandler();
        var acquisition = fixture.StructuredAcquisition();
        using var handler = new CollectionDocumentHandler(acquisition);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        context.Services.AddSingleton<IDataSourcesClient>(new DataSourcesApiClient(http));
        var state = new ConsoleContextState(new ContextProvider());
        await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        var page = context.Render<DataSourceAcquisitionDocuments>(p => p.Add(c => c.Acquisition, acquisition));
        const string output = "[data-testid=dataset-document-result]";
        const string next = "[data-testid=dataset-document-query-next]";
        var profile = page.WaitForElement("[data-testid=dataset-document-query-profile]");
        var option = profile.QuerySelectorAll("option").Single();
        Assert.AreEqual("odata/4.01 / 1.0 · odata-options+json", option.TextContent.Trim());
        Assert.AreEqual("0", option.GetAttribute("value"));
        Assert.IsNotNull(page.Find($"label[for='{profile.Id}']"));
        await profile.ChangeAsync("0");
        await page.Find("[data-testid=dataset-document-query-run]").ClickAsync();
        Assert.AreEqual(handler.Profile, handler.Requests.Single().Profile);
        Assert.AreEqual("{}", handler.Requests.Single().Query?.GetRawText());
        var first = JsonSerializer.Deserialize<StorageDocumentPage>(page.WaitForElement(output).TextContent);
        Assert.IsNotNull(first);
        Assert.AreEqual("row-alpha", first.Documents.Single().Id);
        Assert.AreEqual("alpha", first.Documents.Single().Value.GetProperty("title").GetString());
        await page.Find(next).ClickAsync();
        Assert.HasCount(2, handler.Requests);
        Assert.AreEqual("cursor-2", handler.Requests[1].Cursor);
        Assert.AreEqual(handler.Profile, handler.Requests[1].Profile);
        Assert.IsNull(handler.Requests[1].Query);
        var second = JsonSerializer.Deserialize<StorageDocumentPage>(page.Find(output).TextContent);
        Assert.IsNotNull(second);
        Assert.AreEqual("row-beta", second.Documents.Single().Id);
        Assert.DoesNotContain("row-alpha", page.Find(output).TextContent);
        Assert.IsEmpty(page.FindAll(next));
        await page.Find("[data-testid=dataset-document-query-payload]").InputAsync("{\"$top\":2}");
        Assert.IsEmpty(page.FindAll(output));
    }

    private sealed class CollectionDocumentHandler(DataSourceAcquisitionResource acquisition) : HttpMessageHandler
    {
        public StorageQueryProfilePin Profile { get; } = new("odata/4.01", "1.0", "odata-options+json", "model");
        public List<DataSourceDocumentQueryRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath ==
                $"/api/datasourceacquisitions/{acquisition.Name}/documents/capabilities")
            {
                var selection = new DataSourceDocumentSelection
                {
                    Source = new(acquisition.DataSourceName, acquisition.DataSourceScopeRef, acquisition.DataSourceNamespace),
                    SourceUid = acquisition.DataSourceUid,
                    AcquisitionScope = ResourceScopeRef.Instance,
                    AcquisitionId = acquisition.Name,
                    AcquisitionUid = acquisition.Uid,
                    Mode = "exact",
                    Contract = new(Profile)
                };
                var other = Profile with { ModelDigest = "other-model" };
                var description = new DataSourceDocumentDescription(selection, acquisition.Name, acquisition.Uid, "publication",
                    new(new(true, false, false, true, true, [new(Profile.Id, Profile.Version, Profile.Encoding)]),
                        new(QueryProfiles: [Profile.Id]), [other, Profile],
                        JsonSerializer.SerializeToElement(new { type = "object" }), "model"));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(description) };
            }
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath !=
                $"/api/datasourceacquisitions/{acquisition.Name}/documents/query")
                return new(HttpStatusCode.NotFound);
            var query = (await request.Content!.ReadFromJsonAsync<DataSourceDocumentQueryRequest>(ct))!;
            Requests.Add(query);
            var title = query.Cursor is null ? "alpha" : "beta";
            var result = new DataSourceDocumentQueryResult(acquisition.Name, acquisition.Uid, "publication", new(Profile),
                new([new("row-" + title, "revision", JsonSerializer.SerializeToElement(new { title }))], []),
                query.Cursor is null ? "cursor-2" : null);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }
}
