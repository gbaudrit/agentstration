using System.Net;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class DataSourceQueryViewsTests
{
    private const string PolicyForm = "[data-testid=query-snapshot-policy]";
    private const string MajorInput = PolicyForm + " input[inputmode=numeric]";

    [TestMethod]
    [DataRow("en-US", "", "Enter a major version greater than zero.")]
    [DataRow("fr-FR", "0", "Saisissez une version majeure supérieure à zéro.")]
    public async Task InvalidSnapshotMajorBlocksSaveAndPublishUntilCorrected(string locale, string invalid, string error)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new QueryHandler(snapshot: true);
        using var context = await AuthoringContextAsync(handler);
        var page = RenderQuery(context, handler);
        DataSourceScreenTestSupport.Select(page, "definition/configuration");

        await page.Find(MajorInput).InputAsync(invalid);
        Assert.AreEqual("true", page.Find(MajorInput).GetAttribute("aria-invalid"));
        var messageId = page.Find(MajorInput).GetAttribute("aria-describedby");
        Assert.IsNotNull(messageId);
        Assert.Contains(error, page.Find($"[id='{messageId}']").TextContent);
        Assert.IsTrue(page.Find("[data-testid=query-save-draft]").HasAttribute("disabled"));
        Assert.IsTrue(page.Find(".unsaved-changes-bar [data-testid=query-publish]").HasAttribute("disabled"));
        Assert.IsEmpty(handler.Saves);
        Assert.IsNull(handler.Published);

        DataSourceScreenTestSupport.Select(page, "overview");
        DataSourceScreenTestSupport.Select(page, "definition/configuration");
        Assert.AreEqual(invalid, page.Find(MajorInput).GetAttribute("value"));
        await page.Find(MajorInput).InputAsync("2");
        Assert.IsNull(page.Find(MajorInput).GetAttribute("aria-invalid"));
        await page.Find(".unsaved-changes-bar [data-testid=query-publish]").ClickAsync();
        Assert.AreEqual(2, handler.Saves.Single().Snapshot?.Major);
        Assert.IsNotNull(handler.Published);
        Assert.IsFalse(handler.Published.UpdateExposedTool);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CreationAndDuplicationRequireAValidSnapshotPolicy(bool duplicate)
    {
        using var handler = new QueryHandler(snapshot: true);
        using var context = await AuthoringContextAsync(handler);
        var page = context.Render<DataSourceQueryAuthoring>(parameters => parameters
            .Add(c => c.SourceName, handler.Source.Name)
            .Add(c => c.SourceScope, ResourceScopeRef.Instance.Value)
            .Add(c => c.DuplicateOf, duplicate ? handler.Query.Name : null));
        await page.Find("[data-testid=query-display-name]").InputAsync("Another query");
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        if (!duplicate) await page.Find("[data-testid=query-use-snapshots]").ChangeAsync(true);
        AngleSharp.Dom.IElement KnowledgeUid() => page.FindAll($"{PolicyForm} input[maxlength='36']")[0];
        await KnowledgeUid().InputAsync("unfinished UID");
        Assert.AreEqual("true", KnowledgeUid().GetAttribute("aria-invalid"));
        Assert.AreEqual("false", page.Find("[data-wizard-step=fields]").GetAttribute("data-step-complete"));
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        Assert.IsTrue(page.Find("[data-testid=query-create-submit]").HasAttribute("disabled"));
        Assert.IsEmpty(handler.Saves);
        if (!duplicate) return;

        await page.Find("[data-testid=creation-wizard-previous]").ClickAsync();
        var input = page.FindAll($"{PolicyForm} input[maxlength='36']")[0];
        Assert.AreEqual("unfinished UID", input.GetAttribute("value"));
        await input.InputAsync(handler.Query.Definition.Snapshot!.KnowledgeUid.ToString());
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        await page.Find("[data-testid=query-create-submit]").ClickAsync();
        Assert.AreEqual(handler.Query.Definition.Snapshot!.KnowledgeUid, handler.Saves.Single().Snapshot?.KnowledgeUid);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable, null, true)]
    [DataRow(HttpStatusCode.Forbidden, null, false)]
    [DataRow(HttpStatusCode.NotFound, null, false)]
    [DataRow(HttpStatusCode.UnprocessableEntity, "data_source_query_discovery_denied", false)]
    [DataRow(HttpStatusCode.UnprocessableEntity, "knowledge_snapshot_cursor_invalid", false)]
    [DataRow(HttpStatusCode.UnprocessableEntity, "data_source_query_snapshot_unavailable", false)]
    [DataRow(HttpStatusCode.UnprocessableEntity, "knowledge_snapshot_member_unavailable", false)]
    [DataRow(HttpStatusCode.UnprocessableEntity, "data_source_query_unavailable", false)]
    [DataRow(HttpStatusCode.UnprocessableEntity, "data_source_query_version_unavailable", false)]
    [DataRow(HttpStatusCode.UnprocessableEntity, "data_source_document_source_unavailable", false)]
    [DataRow(HttpStatusCode.UnprocessableEntity, "data_source_document_selection_forbidden", false)]
    public async Task HistoryRetryRetainsTheCursorOnlyAfterTemporaryFailure(HttpStatusCode failure, string? code, bool recover)
    {
        using var locale = new TestCultureScope("en-US");
        using var handler = new QueryHandler(snapshot: true)
        {
            ContinuationFailure = failure,
            ContinuationFailureCode = code,
            PaginateSnapshots = true,
        };
        using var context = await AuthoringContextAsync(handler);
        var page = RenderQuery(context, handler);
        DataSourceScreenTestSupport.Select(page, "preview");
        await page.Find("[data-testid=query-preview-version]").ChangeAsync(handler.PublishedVersion);
        const string discovery = "[data-testid=query-snapshot-discovery]";
        const string next = "[data-testid=query-snapshot-next]";
        await page.Find(discovery).ClickAsync();
        await page.Find(next).ClickAsync();
        Assert.IsNotEmpty(page.FindComponents<ContractFailurePanel>());
        CollectionAssert.AreEqual(new string?[] { null, "page-2" }, handler.HistoryCursors);
        Assert.AreEqual(recover, page.Markup.Contains("snapshot-fixture", StringComparison.Ordinal));
        Assert.AreEqual(recover, page.FindAll(next).Count == 1);

        handler.ContinuationFailure = null;
        await page.Find(recover ? next : discovery).ClickAsync();
        Assert.AreEqual(recover ? "page-2" : null, handler.HistoryCursors.Last());
        Assert.IsEmpty(page.FindComponents<ContractFailurePanel>());
        if (recover)
        {
            Assert.Contains("snapshot-next", page.Markup);
            Assert.IsEmpty(page.FindAll(next));
        }
        await page.Find("[data-testid=query-preview-version]").ChangeAsync("");
        Assert.DoesNotContain("snapshot-fixture", page.Markup);
        Assert.DoesNotContain("snapshot-next", page.Markup);
    }

    [TestMethod]
    public async Task HistoryDoesNotSurviveLossOfRunReadInTheSameContext()
    {
        using var handler = new QueryHandler(snapshot: true) { PaginateSnapshots = true };
        var provider = new ContextProvider();
        using var context = await AuthoringContextAsync(handler, provider);
        var page = RenderQuery(context, handler);
        DataSourceScreenTestSupport.Select(page, "preview");
        await page.Find("[data-testid=query-preview-version]").ChangeAsync(handler.PublishedVersion);
        const string discovery = "[data-testid=query-snapshot-discovery]";
        const string next = "[data-testid=query-snapshot-next]";
        await page.Find(discovery).ClickAsync();
        Assert.Contains("snapshot-fixture", page.Markup);
        Assert.HasCount(1, page.FindAll(next));

        var state = context.Services.GetRequiredService<ConsoleContextState>();
        var loaded = state.Current;
        Assert.IsNotNull(loaded);
        provider.CanReadRuns = false;
        await page.InvokeAsync(() => state.LoadAsync(CancellationToken.None));
        Assert.AreEqual(loaded.UserId, state.Current?.UserId);
        Assert.AreEqual(loaded.SelectedScopeRef, state.Current?.SelectedScopeRef);
        Assert.IsTrue(state.HasPermission("runs/execute"));
        Assert.IsEmpty(page.FindAll(discovery));
        Assert.IsEmpty(page.FindAll(next));
        Assert.DoesNotContain("snapshot-fixture", page.Markup);

        provider.CanReadRuns = true;
        await page.InvokeAsync(() => state.LoadAsync(CancellationToken.None));
        Assert.IsEmpty(page.FindAll(next));
        Assert.DoesNotContain("snapshot-fixture", page.Markup);
        await page.Find(discovery).ClickAsync();
        CollectionAssert.AreEqual(new string?[] { null, null }, handler.HistoryCursors);
    }

    [TestMethod]
    [DataRow(true, false, false, false)]
    [DataRow(false, false, false, true)]
    [DataRow(true, true, false, true)]
    [DataRow(false, false, true, false)]
    public async Task ManagedExposureMatchesTheLatestPublicationInListAndDetail(bool snapshot, bool exposed, bool differentOwner, bool visible)
    {
        using var handler = new QueryHandler(snapshot: true)
        {
            PublishedSnapshot = snapshot,
            ExposeFromCollection = true,
            PublicationOwner = differentOwner ? Guid.NewGuid() : null,
            Exposure = new(exposed, exposed ? new("fixture-tool", ResourceScopeRef.Instance, ResourceNamespace.Default) : null,
                exposed ? "older" : null, "older-contract")
        };
        var source = StructuredSource(handler.Source);
        using var context = await AuthoringContextAsync(handler);
        context.WithCollectionPresentation();
        const string detailToggle = "[data-testid=query-expose]";
        using (var page = RenderQuery(context, handler))
        {
            Assert.AreEqual(visible, page.FindAll(detailToggle).Count == 1);
            Assert.IsEmpty(page.FindAll("[data-testid=query-update-exposed-tool]"));
            DataSourceScreenTestSupport.Select(page, "preview");
            await page.Find("[data-testid=query-preview-version]").ChangeAsync("1.0.1");
            Assert.AreEqual(visible, page.FindAll(detailToggle).Count == 1);
        }

        var collection = context.Render<DataSourceQueries>(p => p.Add(c => c.Source, source));
        collection.WaitForElement("[data-testid=dataset-query-row]");
        const string listToggle = "[data-testid=dataset-query-expose]";
        Assert.AreEqual(visible, collection.FindAll(listToggle).Count == 1);
        if (visible)
        {
            var defaultsBeforeToggle = handler.DefaultQueriesEnsured;
            Assert.IsGreaterThan(0, defaultsBeforeToggle);
            await collection.Find(listToggle).ChangeAsync(!exposed);
            Assert.AreEqual(defaultsBeforeToggle, handler.DefaultQueriesEnsured);
            Assert.AreEqual(!exposed, handler.ExposureWrites.Single().Enabled);
            Assert.IsFalse(handler.ExposureWrites.Single().UpdateToLatest);
        }
        else Assert.IsEmpty(handler.ExposureWrites);
    }

    private static DataSourceResource StructuredSource(DataSourceResource source)
    {
        var scope = ResourceScopeRef.Instance;
        var ns = source.Namespace;
        var dataset = new DataSourceDatasetProperties(null, new(),
            new(new(new(scope, ns, "ConnectedServiceOperation", "fixture"), Guid.NewGuid(), 1, "digest"),
                JsonSerializer.SerializeToElement(new { })))
        {
            Structured = new(new(new(scope, ns, "Store", "sample"), Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid())
        };
        return source with { Definition = source.Definition with { Dataset = dataset } };
    }
}
