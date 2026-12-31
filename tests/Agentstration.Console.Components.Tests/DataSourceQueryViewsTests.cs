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
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed partial class DataSourceQueryViewsTests
{
    [TestMethod]
    [DataRow("en-US", "Latest published version")]
    [DataRow("fr-FR", "Dernière version publiée")]
    public async Task QueryDraftsAndNamedToolPublicationsReloadAcrossViews(string culture, string label)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        SetupCollectionInterop(context);
        using var handler = new QueryHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        context.Services.AddSingleton<IDataSourcesClient>(new DataSourcesApiClient(http));
        var state = new ConsoleContextState(new ContextProvider()); await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        var page = context.Render<DataSourceQueries>(p => p.Add(c => c.Source, handler.Source));
        page.WaitForElement("[data-testid=dataset-query-row]");
        Assert.AreEqual("default/only-alpha", page.Find("[data-testid=dataset-query-row] .copyable-value code").TextContent);
        Assert.Contains("Only alpha", page.Find("[data-testid=dataset-query-row] .collection-identity-cell a").TextContent);
        AssertScopeBesideIcon(page);
        await page.InvokeAsync(() => page.FindComponent<CollectionView<DataSourceQueryResource>>().Instance.SetNarrow(true));
        Assert.HasCount(1, page.FindAll("li[data-testid=dataset-query-row]"));
        Assert.AreEqual("default/only-alpha", page.Find("[data-testid=dataset-query-row] .copyable-value code").TextContent);
        AssertScopeBesideIcon(page);
        await page.Find("[data-testid=dataset-query-edit]").ClickAsync();
        page.WaitForElement("[data-testid=dataset-query-edit-json]");
        Assert.IsTrue(page.Find("[data-testid=dataset-query-edit-name]").HasAttribute("readonly"));
        await page.Find("[data-testid=dataset-query-edit-json]").ChangeAsync("{\"$filter\":\"dataset eq 'beta'\"}");
        Assert.DoesNotContain("beta", page.Find("[data-testid=data-source-query-configuration-summary]").TextContent, "The saved Summary must not display an unsaved JSON draft.");
        await page.Find("[data-testid=dataset-query-edit-save]").ClickAsync();
        Assert.AreEqual("dataset eq 'beta'", handler.Query.Definition.Query.GetProperty("$filter").GetString());
        await page.Find("[data-testid=dataset-query-publish-version]").ChangeAsync("B");
        await page.Find("[data-testid=dataset-query-publish]").ClickAsync();
        Assert.AreEqual("B", handler.PublishedVersion);
        page.Render(p => p.Add(c => c.ShowTools, true));
        Assert.HasCount(0, page.FindAll("[data-testid=dataset-query-tool-row]"), "The shared generic executor does not belong to this Data Source's exposures.");
        await page.Find("[data-testid=dataset-tool-query]").ChangeAsync(handler.Query.Uid.ToString());
        Assert.Contains(label, page.Markup);
        var versionSelection = page.Find("[data-testid=dataset-tool-query-version]");
        Assert.IsNotNull(page.Find($"label[for='{versionSelection.Id}']"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(versionSelection.GetAttribute("aria-describedby")));
        Assert.AreEqual("latest", page.Find("[data-testid=dataset-query-tool-mode]").GetAttribute("value"));
        await page.Find("[data-testid=dataset-query-tool-display-name]").InputAsync("Beta query tool");
        Assert.AreEqual("beta-query-tool", page.Find("[data-testid=dataset-query-tool-name]").GetAttribute("value"));
        await page.Find("[data-testid=dataset-query-tool-publish]").ClickAsync();
        Assert.IsNotNull(handler.Publication); Assert.IsNull(handler.Publication.QueryVersion);
        page.WaitForElement("[data-testid=dataset-query-tool-row]");
        await page.Find("[data-testid=dataset-tool-query-version]").ChangeAsync("A");
        await page.Find("[data-testid=dataset-query-tool-version]").ChangeAsync("2.0.0");
        await page.Find("[data-testid=dataset-query-tool-publish]").ClickAsync();
        Assert.AreEqual("A", handler.Publication.QueryVersion);
        page.Dispose();
        var reloaded = context.Render<DataSourceQueries>(p => p.Add(c => c.Source, handler.Source).Add(c => c.ShowTools, true));
        reloaded.WaitForElement("[data-testid=dataset-query-tool-row]");
        Assert.HasCount(1, reloaded.FindAll("[data-testid=dataset-query-tool-row]"));
        Assert.Contains("2.0.0", reloaded.Markup);
        Assert.IsNotNull(reloaded.Find("[data-testid=dataset-query-tool-row] a[href*='/tools/']"));
        Assert.IsNotNull(reloaded.Find("a[href^='/tools/sets/fixture-query-tools']"));
        var edit = reloaded.Find("[data-testid=dataset-query-tool-edit]");
        Assert.AreEqual("/tools/definitions/beta-query-tool?namespace=default&scopeRef=%2Finstance", edit.GetAttribute("href"));
        Assert.AreEqual(culture == "fr-FR" ? "Modifier" : "Edit", edit.TextContent);
        var destination = reloaded.Find("[data-testid=dataset-query-tool-row] .resource-name-link").GetAttribute("href");
        await reloaded.InvokeAsync(() => reloaded.FindComponent<CollectionView<DataSourceQueryToolPublication>>().Instance.SetNarrow(true));
        Assert.HasCount(1, reloaded.FindAll("li[data-testid=dataset-query-tool-row]"));
        Assert.AreEqual(destination, reloaded.Find("[data-testid=dataset-query-tool-row] .resource-name-link").GetAttribute("href"));
        Assert.AreEqual("default/agentstration.beta-query-tool.v2.0.0", reloaded.Find("[data-testid=dataset-query-tool-row] .copyable-value code").TextContent);
        Assert.Contains("2.0.0", reloaded.Find("[data-testid=dataset-query-tool-row] .collection-version").TextContent);
    }

    [TestMethod]
    public async Task ToolDefinitionsCannotBeEditedWithoutWritePermission()
    {
        using var context = new BunitContext();
        SetupCollectionInterop(context);
        using var handler = new QueryHandler { Publication = new("beta-query-tool", "Beta query tool", "1.0.0") };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        context.Services.AddSingleton<IDataSourcesClient>(new DataSourcesApiClient(http));
        var state = new ConsoleContextState(new ContextProvider(false)); await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        var page = context.Render<DataSourceQueries>(p => p.Add(c => c.Source, handler.Source).Add(c => c.ShowTools, true));
        page.WaitForElement("[data-testid=dataset-query-tool-row]");
        Assert.HasCount(1, page.FindAll("[data-testid=dataset-query-tool-row]"));
        Assert.HasCount(0, page.FindAll("[data-testid=dataset-query-tool-edit]"));
    }

    [TestMethod]
    public async Task DedicatedQueryCreationRendersStandardIdentityAndSelectsAllFields()
    {
        using var context = new BunitContext();
        SetupCollectionInterop(context);
        using var handler = new QueryHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IDataSourcesClient>(new DataSourcesApiClient(http));
        var state = new ConsoleContextState(new ContextProvider());
        await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        var page = context.Render<DataSourceQueryAuthoring>(parameters => parameters
            .Add(component => component.SourceName, handler.Source.Name)
            .Add(component => component.SourceScope, ResourceScopeRef.Instance.Value));
        var displayName = page.WaitForElement("[data-testid=query-display-name]");
        await displayName.InputAsync("Titles");
        Assert.AreEqual("titles", page.Find("[data-testid=query-name]").GetAttribute("value"));
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        Assert.HasCount(3, page.FindAll("[data-testid=query-fields] tbody tr td:first-of-type input[checked]"));
    }

    [TestMethod]
    public async Task QueryPreviewOffersTheSuccessfulStorePublicationAndPassesItsExactAcquisition()
    {
        using var context = new BunitContext();
        SetupCollectionInterop(context);
        using var handler = new QueryHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IDataSourcesClient>(new DataSourcesApiClient(http));
        var state = new ConsoleContextState(new ContextProvider());
        await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        var accepted = handler.StructuredAcquisition();
        handler.Acquisitions =
        [
            accepted,
            accepted with { Metadata = new() { Name = "failed" }, State = DataSourceAcquisitionState.Failed },
            accepted with { Metadata = new() { Name = "retired" }, ContentRetiredAt = accepted.CreatedAt },
            accepted with { Metadata = new() { Name = "retiring" }, ContentRetiringAt = accepted.CreatedAt },
            accepted with { Metadata = new() { Name = "wrong-source" }, DataSourceUid = Guid.NewGuid() },
            accepted with { Metadata = new() { Name = "wrong-scope" }, LogicalScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) },
            accepted with { Metadata = new() { Name = "without-store" }, Publication = accepted.Publication! with { Store = null } }
        ];
        var page = context.Render<DataSourceQueryAuthoring>(parameters => parameters
            .Add(component => component.SourceName, handler.Source.Name)
            .Add(component => component.SourceScope, ResourceScopeRef.Instance.Value));
        await page.WaitForElement("[data-testid=query-display-name]").InputAsync("Titles");
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        Assert.HasCount(3, page.FindAll("[data-testid=query-fields] tbody tr td:first-of-type input[role=switch][checked]"));
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        var selector = page.Find("[data-testid=query-acquisition]");
        Assert.IsFalse(selector.HasAttribute("disabled"));
        Assert.AreEqual(accepted.Name, selector.QuerySelectorAll("option").Single().GetAttribute("value"));
        await page.Find("[data-testid=query-preview-run]").ClickAsync();
        Assert.AreEqual(accepted.Name, handler.PreviewedAcquisition);
        Assert.Contains("Fixture result", page.Find("[data-testid=query-preview-result]").TextContent);
    }

    [TestMethod]
    public async Task ManagedQueryCanInspectPanelsAndPreviewMultipleTypedParametersOnTheCurrentDefinition()
    {
        using var handler = new QueryHandler(managed: true)
        {
            Exposure = new(true, new("agentstration.fixture-query.v1.0.0", ResourceScopeRef.Instance, ResourceNamespace.Default), "1.0.0")
            { ToolDisplayName = "Fixture Query Tool" }
        };
        var first = handler.StructuredAcquisition();
        handler.Acquisitions = [first, first with { Metadata = new() { Name = "second" } }];
        using var context = await AuthoringContextAsync(handler);
        var page = RenderQuery(context, handler);
        var summary = page.FindComponent<DataSourceQueryResourceSummary>();
        Assert.AreEqual(handler.Query.Uid, summary.Instance.Resource.Uid);
        Assert.HasCount(1, summary.FindComponents<ResourceIdentitySummary>());
        Assert.Contains(handler.Source.Definition.DisplayName, summary.Find("[data-testid=query-configuration-summary]").TextContent);
        var metrics = page.Find("[data-testid=query-overview] .resource-overview-metrics");
        Assert.AreEqual(handler.PublishedVersion, metrics.QuerySelector(".metric-card strong")?.TextContent);
        var toolLink = page.Find("[data-testid=query-overview] a.metric-card[href^='/tools/agentstration.fixture-query.v1.0.0']");
        var toolName = toolLink.QuerySelector("strong.metric-card-value-truncated");
        Assert.AreEqual("Fixture Query Tool", toolName?.TextContent);
        Assert.AreEqual("Fixture Query Tool", toolName?.GetAttribute("title"));
        Assert.Contains("scopeRef=%2Finstance", toolLink.GetAttribute("href")!);
        Assert.AreEqual(toolLink.GetAttribute("href"), page.Find(".resource-header a[href^='/tools/agentstration.fixture-query.v1.0.0']").GetAttribute("href"));
        DataSourceScreenTestSupport.Select(page, "definition/configuration");
        Assert.IsEmpty(page.FindAll("[data-testid=query-fields] [role=switch]"));
        Assert.IsEmpty(page.FindAll("[data-testid=query-fields] [data-testid=field-presentation]"));
        var odata = page.Find(".resource-details-section:not([hidden]) .panel-disclosure");
        Assert.IsNull(odata.Closest("fieldset[disabled]"));
        await odata.ClickAsync();
        Assert.AreEqual("true", odata.GetAttribute("aria-expanded"));

        DataSourceScreenTestSupport.Select(page, "preview");
        var preview = ".resource-details-section:not([hidden])";
        Assert.IsEmpty(page.FindAll($"{preview} select[disabled]"));
        Assert.AreEqual("", page.Find("[data-testid=query-preview-version]").GetAttribute("value"));
        await page.Find("[data-testid=query-acquisition]").ChangeAsync(first.Name);
        await page.Find("[data-testid=query-add-filter]").ClickAsync();
        await page.Find("[data-testid=query-filter-value]").InputAsync("A & B");
        await page.Find("[data-testid=query-add-filter]").ClickAsync();
        await page.FindAll("[data-testid=query-filter-field]")[1].ChangeAsync("Id");
        await page.FindAll("[data-testid=query-filter-value]")[1].InputAsync("invalid-uuid");
        await page.Find("[data-testid=query-preview-run]").ClickAsync();
        var failure = page.FindComponent<ContractFailurePanel>();
        Assert.Contains("Id", failure.Find(".contract-failure-summary").TextContent);
        Assert.IsEmpty(failure.FindAll(".contract-failure-body"));
        await failure.Find(".contract-failure-toggle").ClickAsync();
        Assert.Contains("00000000-0000-0000-0000-000000000000", failure.Find(".contract-failure-body").TextContent);
        Assert.IsNull(handler.Execution);

        var id = Guid.NewGuid().ToString();
        await page.FindAll("[data-testid=query-filter-value]")[1].InputAsync(id);
        await page.Find("[data-testid=query-add-sort]").ClickAsync();
        await page.Find("[data-testid=query-sort-direction]").ChangeAsync("desc");
        await page.Find("[data-testid=query-add-sort]").ClickAsync();
        await page.FindAll("[data-testid=query-sort-up]")[1].ClickAsync();
        await page.Find("[data-testid=query-preview-run]").ClickAsync();
        var execution = handler.Execution;
        Assert.IsNotNull(execution);
        Assert.AreEqual(first.Name, execution.AcquisitionId);
        Assert.IsNull(handler.ExecutionQuery, "The current definition uses draft preview.");
        CollectionAssert.AreEqual(new[] { "A & B", id }, execution.Filters!.Select(filter => filter.Value.GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { new DataSourceQueryOrder("subtitle"), new DataSourceQueryOrder("title", "desc") }, execution.Orderby!.ToArray());
        Assert.IsEmpty(page.FindComponents<ContractFailurePanel>());
        Assert.AreEqual("0", page.Find("[data-testid=query-preview-result] [role=region]").GetAttribute("tabindex"));
        var query = page.Find("[data-testid=query-preview-effective]").TextContent;
        StringAssert.StartsWith(query, "?$select=title&$filter=");
        Assert.Contains("A%20%26%20B", query);
        Assert.Contains("&$orderby=subtitle%20asc,title%20desc", query);

        await page.Find("[data-testid=query-preview-version]").ChangeAsync("1.0.1");
        Assert.IsEmpty(page.FindAll("[data-testid=query-preview-result]"));
        await page.Find("[data-testid=query-preview-run]").ClickAsync();
        Assert.Contains("version=1.0.1", handler.ExecutionQuery!);
        await page.Find("[data-testid=query-add-filter]").ClickAsync();
        await page.Find("[data-testid=query-add-sort]").ClickAsync();
        Assert.IsNotNull(page.Find("[data-testid=query-preview-result]"));
        Assert.Contains("These are the previous results.", page.Markup);
        Assert.Contains("version=1.0.1", handler.ExecutionQuery!);
    }

    [TestMethod]
    public async Task QueryPreviewKeepsApiDiagnosticsInTheExpandableFailurePanel()
    {
        using var handler = new QueryHandler(managed: true) { RejectPreview = true };
        handler.Acquisitions = [handler.StructuredAcquisition()];
        using var context = await AuthoringContextAsync(handler);
        var page = RenderQuery(context, handler);
        Assert.IsEmpty(page.FindAll("[data-testid=query-overview] a.metric-card"));
        DataSourceScreenTestSupport.Select(page, "preview");
        await page.Find("[data-testid=query-preview-run]").ClickAsync();
        var failure = page.FindComponent<ContractFailurePanel>();
        Assert.DoesNotContain("data_source_query_invalid", failure.Markup);
        Assert.DoesNotContain("fixture-query-request", failure.Markup);
        await failure.Find(".contract-failure-toggle").ClickAsync();
        var diagnostics = failure.Find(".contract-failure-technical").TextContent;
        Assert.Contains("data_source_query_invalid", diagnostics);
        Assert.Contains("fixture-query-request", diagnostics);
        await failure.Find(".contract-failure-toggle").ClickAsync();
        Assert.IsEmpty(failure.FindAll(".contract-failure-technical"));
    }

    [TestMethod]
    public async Task EditedQueryPublishesNextPatchFromTheDraftBarAndShowsAStandardToast()
    {
        using var handler = new QueryHandler();
        using var context = await AuthoringContextAsync(handler);
        var page = RenderQuery(context, handler);
        DataSourceScreenTestSupport.Select(page, "definition/configuration");
        Assert.AreEqual("1.0.2", page.Find("[data-testid=query-publish-version]").GetAttribute("value"));
        await page.Find("[data-testid=query-fields] tbody tr:nth-child(2) [data-testid=field-presentation]").ChangeAsync("reference");
        await page.Find("[data-testid=query-fields] tbody tr:first-child td:first-of-type input").ChangeAsync(false);
        Assert.IsEmpty(page.FindAll("[data-testid=query-fields] tbody tr:first-child [data-testid=field-presentation]"));
        await page.Find(".unsaved-changes-bar [data-testid=query-publish]").ClickAsync();
        Assert.AreEqual("1.0.2", handler.PublishedVersion);
        Assert.IsFalse(handler.Query.Definition.Fields!.First().Return);
        Assert.AreEqual("reference", handler.Query.Definition.Fields![1].Presentation);
        Assert.AreEqual("1.0.3", page.Find("[data-testid=query-publish-version]").GetAttribute("value"));
        Assert.Contains("1.0.2", page.Find("[data-testid=page-notification]").TextContent);
        Assert.IsEmpty(page.FindAll(".unsaved-changes-bar"));
    }

    private static async Task<BunitContext> AuthoringContextAsync(QueryHandler handler, ContextProvider? provider = null)
    {
        var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IDataSourcesClient>(_ => new DataSourcesApiClient(new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") }));
        var state = new ConsoleContextState(provider ?? new ContextProvider());
        await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        DataSourceScreenTestSupport.Configure(context);
        return context;
    }

    private static IRenderedComponent<DataSourceQueryAuthoring> RenderQuery(BunitContext context, QueryHandler handler) =>
        context.Render<DataSourceQueryAuthoring>(parameters => parameters
            .Add(component => component.QueryName, handler.Query.Name)
            .Add(component => component.QueryScope, ResourceScopeRef.Instance.Value));

    [TestMethod]
    [DataRow("en-US", "Current or exact Snapshot", "List authorized Snapshots")]
    [DataRow("fr-FR", "Snapshot courant ou exact", "Lister les Snapshots autorisés")]
    public async Task PublishedSnapshotSelectorsKeepDiscoveryAndFixedGrantsSeparate(string culture, string label, string history)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var handler = new QueryHandler(snapshot: true);
        using var context = await AuthoringContextAsync(handler);
        var page = RenderQuery(context, handler);
        DataSourceScreenTestSupport.Select(page, "preview");
        Assert.IsTrue(page.Find("[data-testid=query-preview-run]").HasAttribute("disabled"));
        await page.Find("[data-testid=query-preview-version]").ChangeAsync(handler.PublishedVersion);
        Assert.IsEmpty(page.FindAll("[data-testid=query-acquisition]"));
        Assert.Contains(label, page.Find("[data-testid=snapshot-policy-summary]").TextContent);
        Assert.Contains(history, page.Find("[data-testid=snapshot-tool-mode]").TextContent);
        await page.Find("[data-testid=snapshot-tool-mode]").ChangeAsync("fixed");
        Assert.IsNotNull(page.Find("[data-testid=snapshot-tool-fixed]"));
        await page.Find("[data-testid=snapshot-tool-mode]").ChangeAsync("discovery");
        Assert.IsEmpty(page.FindAll("[data-testid=snapshot-tool-fixed]"));
        await page.FindAll("button").Single(button => button.TextContent.Trim() == history).ClickAsync();
        await page.FindAll("button").Single(button => button.TextContent.Contains("snapshot-fixture", StringComparison.Ordinal)).ClickAsync();
        await page.Find("[data-testid=query-preview-run]").ClickAsync();
        Assert.AreEqual("snapshot-fixture", handler.Execution?.SnapshotId);
        Assert.AreEqual("direct", handler.Execution?.Contribution);
        Assert.AreEqual("artifact-fixture", handler.Execution?.ArtifactId);
        Assert.IsNull(handler.Execution?.AcquisitionId);
        Assert.Contains("1.0.0", page.Find("[data-testid=snapshot-evidence]").TextContent);
    }

    private static void AssertScopeBesideIcon(IRenderedComponent<DataSourceQueries> page)
    {
        Assert.HasCount(0, page.FindAll("[data-testid=dataset-query-row] .collection-identity-indicators"));
        Assert.HasCount(1, page.FindAll("[data-testid=dataset-query-row] .collection-icon-badges .resource-owner-icon"));
    }

    private static void SetupCollectionInterop(BunitContext context)
    {
        context.WithCollectionPresentation();
    }

    private sealed class ContextProvider(bool canWrite = true) : IConsoleContextProvider
    {
        private readonly Guid user = Guid.NewGuid();
        private readonly Guid tenant = Guid.NewGuid();
        private readonly Guid workspace = Guid.NewGuid();
        public bool CanReadRuns { get; set; } = true;

        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken ct)
        {
            var permissions = new HashSet<string> { "resources/read" };
            if (canWrite) permissions.UnionWith(["resources/write", "runs/execute"]);
            if (CanReadRuns) permissions.Add("runs/read");
            return Task.FromResult(new ConsoleContextSnapshot(
                user, "Operator", "/instance", ConsoleContextKind.Instance, tenant, "tenant", "Tenant", workspace, "workspace", "Workspace",
                permissions, [], []));
        }
    }
    private sealed class QueryHandler : HttpMessageHandler
    {
        public DataSourceResource Source { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "alerts" },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new() { DisplayName = "Alerts" }
        };
        public DataSourceQueryResource Query { get; private set; }
        public string PublishedVersion { get; private set; } = "A";
        public PublishDataSourceQueryToolRequest? Publication { get; set; }
        public IReadOnlyList<DataSourceAcquisitionResource> Acquisitions { get; set; } = [];
        public string? PreviewedAcquisition { get; private set; }
        public DataSourceQueryExecutionRequest? Execution { get; private set; }
        public bool RejectPreview { get; init; }
        public DataSourceQueryExposure Exposure { get; set; } = new(false, null, null);
        public string? ExecutionQuery { get; private set; }
        public List<DataSourceQueryProperties> Saves { get; } = [];
        public PublishDataSourceQueryRequest? Published { get; private set; }
        public List<DataSourceQueryExposureRequest> ExposureWrites { get; } = [];
        public List<string?> HistoryCursors { get; } = [];
        public HttpStatusCode? ContinuationFailure { get; set; }
        public string? ContinuationFailureCode { get; init; }
        public bool PaginateSnapshots { get; init; }
        public bool? PublishedSnapshot { get; set; }
        public bool ExposeFromCollection { get; init; }
        public Guid? PublicationOwner { get; init; }
        public int DefaultQueriesEnsured { get; private set; }
        private DataSourceSnapshotPolicy? initialSnapshot;
        private readonly Guid publicationUid = Guid.NewGuid();


        public DataSourceAcquisitionResource StructuredAcquisition()
        {
            var ns = Source.Namespace;
            var scope = ResourceScopeRef.Instance;
            var workspace = Guid.NewGuid();
            var uid = Guid.NewGuid();
            var storage = new StorageRevisionReference(new(scope, ns, "Storage", "fixture"), Guid.NewGuid(), 1, "binding");
            var target = new StorageContentRequest(storage, new(scope, Source.Address), new());
            return new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceAcquisition,
                Metadata = new() { Name = "successful" },
                Uid = uid,
                ScopeRef = ResourceScopeRef.Workspace(workspace),
                DataSourceName = Source.Name,
                DataSourceUid = Source.Uid,
                DataSourceNamespace = ns,
                DataSourceScopeRef = scope,
                DataSourceGeneration = 1,
                LogicalScopeRef = scope,
                State = DataSourceAcquisitionState.Succeeded,
                FlowRunId = "fixture-run",
                CorrelationId = "fixture",
                RequestHash = "fixture",
                TenantId = Guid.NewGuid(),
                WorkspaceId = workspace,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UnixEpoch,
                CompletedAt = DateTimeOffset.UnixEpoch,
                Publication = new(target, "publication", "version", 1, "digest")
                {
                    Store = new(new(scope, ns, "Store", "fixture"), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                        "publication", "digest", "model", "mapping", null, [])
                }
            };
        }

        public QueryHandler(bool managed = false, bool snapshot = false)
        {
            Query = new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceQuery,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = managed ? $"get-{Source.Uid:N}" : "only-alpha" },
                Governance = managed ? ResourceGovernance.Core("fixture") : ResourceGovernance.User,
                ScopeRef = ResourceScopeRef.Instance,
                Definition = new()
                {
                    DisplayName = "Only alpha",
                    Snapshot = snapshot ? new("news", "articles", 1, ["direct"], true, true)
                    { KnowledgeUid = Guid.NewGuid(), ProjectionUid = Guid.NewGuid(), Projection = "daily", Discovery = true } : null,
                    Fields = [new("title", Filter: true, Sort: true), new("subtitle", Sort: true), new("Id", Filter: true)],
                    Query = JsonSerializer.SerializeToElement(new { }),
                    Selection = new()
                    {
                        Source = new(Source.Name, Source.ScopeRef, Source.Namespace),
                        SourceUid = Source.Uid,
                        AcquisitionScope = ResourceScopeRef.Instance,
                        Contract = new(new StorageQueryProfilePin("odata/4.01", "1.0", "odata-options+json", "model"))
                    }
                }
            };
            initialSnapshot = Query.Definition.Snapshot;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            object body;
            if (path == "/api/datasources/" + Source.Name)
                body = Source;
            else if (path.EndsWith("/acquisitions", StringComparison.Ordinal))
                body = Acquisitions;
            else if (path == "/api/datasourcequeries/authoring")
            {
                var selection = Query.Definition.Selection;
                body = new DataSourceDocumentDescription(selection, "", Guid.Empty, "",
                    new(new(true, false, false, true, true, []), new(), [selection.Contract.Profile],
                        JsonSerializer.SerializeToElement(new { type = "object" }), "model"));
            }
            else if (path == "/api/datasourcequeries/preview")
            {
                var preview = (await request.Content!.ReadFromJsonAsync<DataSourceQueryPreviewRequest>(ct))!;
                DataSourceDocumentQueryResult? result = null;
                if (preview.Execution?.AcquisitionId is { } id)
                {
                    if (RejectPreview)
                    {
                        var rejected = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        { Content = JsonContent.Create(new { title = "data_source_query_invalid" }) };
                        rejected.Headers.Add("X-Correlation-ID", "fixture-query-request");
                        return rejected;
                    }
                    Execution = preview.Execution;
                    PreviewedAcquisition = id;
                    var acquisition = Acquisitions.Single(item => item.Name == id);
                    result = new(id, acquisition.Uid, "publication", preview.Definition.Selection.Contract,
                        new([new("record", "revision", JsonSerializer.SerializeToElement(new { title = "Fixture result" }))], []));
                }
                var effective = preview.Execution?.Filters?.Count == 2 ? JsonSerializer.SerializeToElement(new Dictionary<string, string>
                {
                    ["$select"] = "title",
                    ["$filter"] = $"(title eq 'A & B') and (Id eq {preview.Execution.Filters[1].Value.GetString()})",
                    ["$orderby"] = "subtitle asc,title desc"
                }) : preview.Definition.Query;
                body = new DataSourceQueryPreview(Shape(preview.Definition.Query), result, effective);
            }
            else if (path.EndsWith("/exposure", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Put)
                {
                    var written = (await request.Content!.ReadFromJsonAsync<DataSourceQueryExposureRequest>(ct))!;
                    ExposureWrites.Add(written);
                    Exposure = Exposure with { Enabled = written.Enabled };
                }
                body = Exposure;
            }
            else if (path.EndsWith("/snapshots", StringComparison.Ordinal))
            {
                var criteria = (await request.Content!.ReadFromJsonAsync<DataSourceSnapshotSearch>(ct))!;
                HistoryCursors.Add(criteria.Cursor);
                if (criteria.Cursor is not null && ContinuationFailure is { } failure)
                    return new HttpResponseMessage(failure)
                    {
                        Content = JsonContent.Create(new { title = "Discovery unavailable", code = ContinuationFailureCode })
                    };
                body = new
                {
                    nextCursor = PaginateSnapshots && criteria.Cursor is null ? "page-2" : null,
                    items = new[] { new { snapshotId = criteria.Cursor is null ? "snapshot-fixture" : "snapshot-next", producingVersion = "1.0.0",
                        publishedAt = DateTimeOffset.UnixEpoch, members = new[] { new { contribution = "direct", artifactId = "artifact-fixture" } } } }
                };
            }
            else if (path.EndsWith("/execute", StringComparison.Ordinal))
            {
                ExecutionQuery = request.RequestUri.Query;
                Execution = (await request.Content!.ReadFromJsonAsync<DataSourceQueryExecutionRequest>(ct))!;
                var acquisition = Query.Definition.Snapshot is null
                    ? Acquisitions.Single(item => item.Name == Execution.AcquisitionId) : StructuredAcquisition();
                body = new DataSourceQueryExecutionResult(new() { Query = new(Query.Name, Query.ScopeRef, Query.Namespace), QueryUid = Query.Uid },
                    Guid.NewGuid(), "definition", "contract", new(acquisition.Name, acquisition.Uid, "publication", Query.Definition.Selection.Contract,
                        new([new("record", "revision", JsonSerializer.SerializeToElement(new { title = "Fixture result" }))], [])), null)
                {
                    Snapshot = Query.Definition.Snapshot is null ? null : new("news", "1.1.0", "digest", "daily",
                        "snapshot-fixture", "1.0.0", "direct", "artifact-fixture", "publication", Guid.NewGuid(), null, null)
                };
            }
            else if (path.EndsWith("/tools/set", StringComparison.Ordinal))
                body = new ResourceReference("fixture-query-tools", ResourceScopeRef.Instance, ResourceNamespace.Default);
            else if (path.EndsWith("/tools", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Post)
                {
                    Publication = await request.Content!.ReadFromJsonAsync<PublishDataSourceQueryToolRequest>(ct);
                    body = new ResourceReference("agentstration.beta-query-tool.v" + Publication!.Version, ResourceScopeRef.Instance, ResourceNamespace.Default);
                }
                else
                {
                    List<DataSourceQueryToolPublication> publications = [new(
                        new("agentstration.datasource-query.v1.0.0", ResourceScopeRef.Instance, ResourceNamespace.Default),
                        Guid.Empty, "", "1.0.0", null, null, Generic: true, DisplayName: "Data Source Query")];
                    if (Publication is not null) publications.Add(new(
                        new("agentstration.beta-query-tool.v" + Publication.Version, ResourceScopeRef.Instance, ResourceNamespace.Default),
                        Query.Uid, Query.Name, Publication.Version, Publication.QueryVersion, null,
                        Definition: new("beta-query-tool", ResourceScopeRef.Instance, ResourceNamespace.Default)));
                    if (ExposeFromCollection && Exposure.Tool is { } managedTool)
                        publications.Add(new(managedTool, Query.Uid, Query.Name, "1.0.0", "A", null, Managed: true, Exposed: Exposure.Enabled));
                    body = publications;
                }
            }
            else if (path.EndsWith("/versions", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Post)
                {
                    Published = (await request.Content!.ReadFromJsonAsync<PublishDataSourceQueryRequest>(ct))!;
                    PublishedVersion = Published.Version;
                    PublishedSnapshot = null;
                }
                var publishedDefinition = PublishedSnapshot switch
                {
                    null => Query.Definition,
                    true => Query.Definition with { Snapshot = initialSnapshot },
                    false => Query.Definition with { Snapshot = null }
                };
                var version = new DataSourceQueryVersionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = DataSourceResourceKinds.DataSourceQueryVersion,
                    Metadata = new() { Name = "query-version" },
                    ScopeRef = Query.ScopeRef,
                    Uid = publicationUid,
                    QueryUid = PublicationOwner ?? Query.Uid,
                    QueryName = Query.Name,
                    QueryGeneration = 1,
                    Version = PublishedVersion,
                    Definition = publishedDefinition,
                    DefinitionDigest = "definition",
                    ContractDigest = "contract",
                    PublishedAt = DateTimeOffset.UnixEpoch,
                    Shape = Shape(Query.Definition.Query)
                };
                body = request.Method == HttpMethod.Post ? version : new[] { version, version with { Version = "A" },
                    version with { Version = "1.0.1", Uid = Guid.Empty, Definition = publishedDefinition with { Snapshot = PublishedSnapshot == true ? null : publishedDefinition.Snapshot } } };
            }
            else if (path == "/api/datasourcequeries/default")
            {
                DefaultQueriesEnsured++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            else if (path == "/api/datasourcequeries" && request.Method == HttpMethod.Post)
            {
                var created = (await request.Content!.ReadFromJsonAsync<DataSourceQueryResource>(ct))!;
                Saves.Add(created.Definition);
                body = created;
            }
            else if (path == "/api/datasourcequeries") body = new[] { Query };
            else
            {
                if (request.Method == HttpMethod.Put)
                {
                    var edited = (await request.Content!.ReadFromJsonAsync<DataSourceQueryProperties>(ct))!;
                    Saves.Add(edited);
                    Query = Query with { Definition = edited };
                }
                body = Query;
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType()) };
            response.Headers.ETag = new("\"query\""); return response;
        }

        private static DataSourceQueryShape Shape(JsonElement query)
        {
            var empty = JsonSerializer.SerializeToElement(new { });
            var schema = JsonSerializer.SerializeToElement(new { type = "string" });
            var uuid = JsonSerializer.SerializeToElement(new { type = "string", format = "uuid" });
            var row = JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = schema, subtitle = schema, Id = uuid } });
            return new(query, row, null, empty, empty, [new("title", schema, ["eq"], true), new("subtitle", schema, ["eq"], true), new("Id", uuid, ["eq"], false)])
            { MaterializedSchema = row };
        }
    }
}
