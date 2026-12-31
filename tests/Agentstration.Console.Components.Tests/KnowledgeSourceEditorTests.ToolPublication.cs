using System.Net;
using System.Net.Http.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSourceEditorTests
{
    [TestMethod]
    [DataRow("en-US", "Publish a new Tool version", "Choose a different version")]
    [DataRow("fr-FR", "Publier une nouvelle version des Tools", "Choisissez une autre version")]
    public void ExistingKnowledgeToolsCanBeRepublishedWithoutLosingThePublishedExposure(string locale, string label, string warning)
    {
        using var culture = new TestCultureScope(locale);
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source, exposure: ExistingExposure());
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(value => value.Name, source.Name));
        DataSourceScreenTestSupport.Select(rendered, "tools");
        rendered.WaitForAssertion(() => Assert.AreEqual(label, rendered.Find("[data-testid=knowledge-publish-tools]").TextContent));
        Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-tool-exposure-version]"));
        rendered.Find("[data-testid=knowledge-publish-tools]").Click();
        Assert.AreEqual("1.0.1", rendered.Find("[data-testid=knowledge-tool-exposure-version]").GetAttribute("value"));
        rendered.Find("[data-testid=knowledge-tool-exposure-version]").Input(" ");
        Assert.IsTrue(rendered.Find("[data-testid=knowledge-confirm-publish-tools]").HasAttribute("disabled"));
        rendered.Find("[data-testid=knowledge-tool-exposure-version]").Input("1.0.0");
        Assert.IsTrue(rendered.Find("[data-testid=knowledge-confirm-publish-tools]").HasAttribute("disabled"));
        Assert.Contains(warning, rendered.Markup);
        rendered.Find("[data-testid=knowledge-tool-exposure-version]").Input(" 2.3.4 ");
        rendered.Find("[data-testid=knowledge-source-approval-option] input").Change(true);
        rendered.Find("[data-testid=knowledge-confirm-publish-tools]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual("2.3.4", client.PublishedExposureRequest?.Version));
        Assert.IsTrue(client.PublishedExposureRequest!.RequiresApproval);
        Assert.Contains("2.3.4", rendered.Find("[data-testid=knowledge-source-tool-exposure] .panel-header").TextContent);
        Assert.Contains("2.3.4", rendered.Find("[data-testid=page-notification]").TextContent);
        Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-tool-exposure-version]"));
        Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-tool-link]"));
        Assert.IsTrue(rendered.Find("[data-testid=knowledge-open-toolset]").GetAttribute("href")!.EndsWith("#versions", StringComparison.Ordinal));

        client.RejectExposurePublication = true;
        rendered.Find("[data-testid=knowledge-publish-tools]").Click();
        Assert.AreEqual("2.3.5", rendered.Find("[data-testid=knowledge-tool-exposure-version]").GetAttribute("value"));
        rendered.Find("[data-testid=knowledge-confirm-publish-tools]").Click();
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-tool-publication-dialog] .form-alert-danger")));
        Assert.Contains("2.3.4", rendered.Find("[data-testid=knowledge-source-tool-exposure] .panel-header").TextContent);
        Assert.AreEqual("2.3.5", rendered.Find("[data-testid=knowledge-tool-exposure-version]").GetAttribute("value"));
        Assert.IsFalse(rendered.Find("[data-testid=knowledge-confirm-publish-tools]").HasAttribute("disabled"));
    }

    [TestMethod]
    public void InheritedKnowledgeToolsStayVisibleWithoutPublicationControls()
    {
        using var context = CreateContext(new KnowledgeClientStub(ProjectedSource() with { ScopeRef = ResourceScopeRef.Instance }, exposure: ExistingExposure()));
        context.Services.AddSingleton<IConsoleNavigationContext>(new KnowledgeNavigationContext(DataSourceScope.Value));
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(value => value.Name, "agentstration-documentation"));
        DataSourceScreenTestSupport.Select(rendered, "tools");
        rendered.Find("[data-testid=knowledge-tools-published-tab]").Click();
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-tool-link]")));
        Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-publish-tools]"));
        Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-tool-exposure-version]"));
    }

    [TestMethod]
    public async Task ToolSetReturnsToTheExactKnowledgeSourceAndIgnoresAReplacement()
    {
        var source = ProjectedSource() with { ScopeRef = ResourceScopeRef.Instance };
        var annotations = new Dictionary<string, string>
        {
            ["agentstration.io/knowledge-source"] = source.Name,
            ["agentstration.io/knowledge-source-uid"] = source.Uid.ToString("D"),
            ["agentstration.io/knowledge-source-scope"] = ResourceScopeRef.Instance.Value
        };
        var toolSet = new ToolSetResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolSet,
            Metadata = new() { Name = source.Name + ".access", Annotations = annotations },
            ScopeRef = DataSourceScope,
            Definition = new() { DisplayName = source.Definition.DisplayName }
        };
        using var context = CreateContext(new KnowledgeClientStub(source));
        context.Services.AddSingleton<IConsoleNavigationContext>(new KnowledgeNavigationContext(DataSourceScope.Value));

        var href = await KnowledgeToolNavigation.SourceHrefAsync(context.Services, toolSet, CancellationToken.None);
        Assert.AreEqual($"/data-projections/{source.Name}?namespace=default&scopeRef=%2Finstance&context={Uri.EscapeDataString(DataSourceScope.Value)}&toolsView=published#tools", href);

        using var replacementContext = CreateContext(new KnowledgeClientStub(source with { Uid = Guid.NewGuid() }));
        Assert.IsNull(await KnowledgeToolNavigation.SourceHrefAsync(replacementContext.Services, toolSet, CancellationToken.None));
    }

    [TestMethod]
    public async Task PublishedToolActionsReuseTheStandardPreviewAndReadTheExactTool()
    {
        using var culture = new TestCultureScope("en-US");
        var source = ProjectedSource();
        var ns = ResourceNamespace.Parse("published-tools");
        var tool = new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            Metadata = new() { Name = "published-search", Namespace = ns },
            ScopeRef = DataSourceScope,
            Uid = Guid.NewGuid(),
            Definition = new()
            {
                DisplayName = "Published search",
                ExternalId = "published-search",
                Enabled = true,
                Discovery = new() { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch },
                Schema = new()
                {
                    Input = System.Text.Json.JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new { snapshotId = new { type = "string" } }
                    }),
                    Output = System.Text.Json.JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new { matches = new { type = "array" } }
                    })
                }
            }
        };
        var exposure = ExistingExposure();
        var reference = new ResourceReference(tool.Name, DataSourceScope, ns);
        var client = new KnowledgeClientStub(source, exposure: exposure with
        {
            Operations = [exposure.Operations.Single() with { Tool = reference }]
        });
        using var handler = new PublishedToolPreviewHandler(tool);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = CreateContext(client).WithResourceListContext(new()
        {
            Scope = DataSourceScope.Value,
            Permissions = new HashSet<string> { AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.RunsExecute }
        });
        context.Services.AddSingleton<IToolsClient>(new ToolsApiClient(http));
        await context.Services.GetRequiredService<ConsoleContextState>().EnsureLoadedAsync(CancellationToken.None);

        var rendered = context.Render<KnowledgeSourceDetails>(p => p.Add(v => v.Name, source.Name));
        DataSourceScreenTestSupport.Select(rendered, "tools");
        rendered.WaitForElement("[data-testid=knowledge-tools-published-tab]").Click();
        Assert.IsNull(handler.RequestedTool);
        Assert.HasCount(1, rendered.FindAll(".knowledge-tools .collection-actions-menu"));
        Assert.IsEmpty(rendered.FindAll(".knowledge-tools .collection-actions-menu a[href$='#overview']"));
        var title = rendered.Find(".knowledge-tools a.resource-name-link[data-testid=knowledge-tool-link]");
        Assert.Contains("/tools/" + tool.Name, title.GetAttribute("href")!);
        Assert.HasCount(1, rendered.FindAll(".knowledge-tools .collection-actions-menu a[href$='#execution']"));

        rendered.Find("[data-testid=knowledge-tool-preview]").Click();
        rendered.WaitForAssertion(() =>
        {
            var preview = rendered.FindComponent<ToolResourcePreview>();
            Assert.AreEqual(ScopedResourceAddress.Create(DataSourceScope, ns, ToolResourceKinds.Tool, tool.Name), preview.Instance.Address);
            Assert.AreEqual(tool.Name, handler.RequestedTool?.Segments.Last());
            Assert.Contains(Uri.EscapeDataString(DataSourceScope.Value), handler.RequestedTool!.Query);
            Assert.Contains("namespace=published-tools", handler.RequestedTool.Query);
            Assert.Contains("snapshotId", preview.Find(".tool-contract").TextContent);
            Assert.Contains("matches", preview.FindAll(".tool-contract")[1].TextContent);
        });
        rendered.Find(".resource-preview-heading button").Click();
        Assert.IsEmpty(rendered.FindComponents<ToolResourcePreview>());
        Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-tool-link]"));
    }

    private sealed class PublishedToolPreviewHandler(ToolResource tool) : HttpMessageHandler
    {
        public Uri? RequestedTool { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedTool = request.RequestUri;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(tool) };
            response.Headers.ETag = new("\"tool-preview\"");
            return Task.FromResult(response);
        }
    }

    [TestMethod]
    [DataRow("en-US", "51 results", "21 results", "Next")]
    [DataRow("fr-FR", "51 résultats", "21 résultats", "Suivant")]
    public void ToolTabsPageTheirFullFilteredLists(string locale, string allResults, string filteredResults, string next)
    {
        using var culture = new TestCultureScope(locale);
        var source = ProjectedSource();
        var tools = Enumerable.Range(1, 51).Select(index => new KnowledgeToolProposal
        {
            Route = $"sample-{index:D2}",
            DefinitionName = $"sample-tool-{index:D2}",
            Operation = KnowledgeSourceOperation.Search,
            DisplayName = $"Sample Tool {index:D2}",
            Description = "Sample capability",
            InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }),
            ContractDigest = "sample-contract",
            Change = index > 30 ? "modified" : "unchanged"
        }).ToArray();
        var exposure = ExistingExposure();
        var operation = exposure.Operations.Single();
        var proposal = new KnowledgeSourceToolProposal
        {
            SourceUid = source.Uid,
            SourceGeneration = source.Generation,
            Digest = "sample-proposal",
            ToolSetName = exposure.ToolSet.Name,
            Ready = true,
            Tools = tools
        };
        var client = new KnowledgeClientStub(source, exposure: exposure with
        {
            Operations = tools.Select(tool => operation with
            {
                Proposal = tool,
                Route = tool.Route,
                Tool = new ResourceReference(tool.DefinitionName)
            }).ToArray()
        })
        {
            ToolProposal = proposal
        };
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(p => p.Add(v => v.Name, source.Name));
        DataSourceScreenTestSupport.Select(rendered, "tools");

        const string proposedRow = "[data-testid=knowledge-proposed-tool]";
        const string publishedLink = "[data-testid=knowledge-tool-link]";
        const string pagerStatus = ".collection-pager [role=status]";
        const string nextPage = ".collection-pager button:last-child";
        const string search = ".knowledge-tools input[type=search]";

        rendered.WaitForAssertion(() => Assert.HasCount(20, rendered.FindAll(proposedRow)));
        Assert.AreEqual(allResults, rendered.Find(pagerStatus).TextContent);
        Assert.AreEqual(next, rendered.Find(nextPage).TextContent.Trim());
        rendered.Find(".collection-page-number[aria-label='Page 3']").Click();
        Assert.HasCount(11, rendered.FindAll(proposedRow));

        client.ToolProposal = proposal with { Tools = tools[..21] };
        rendered.Find("[data-testid=knowledge-refresh-tools]").Click();
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll(proposedRow)));
        Assert.Contains("Sample Tool 21", rendered.Find(proposedRow).TextContent);
        Assert.AreEqual(filteredResults, rendered.Find(pagerStatus).TextContent);

        client.ToolProposal = proposal;
        rendered.Find("[data-testid=knowledge-refresh-tools]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual(allResults, rendered.Find(pagerStatus).TextContent));
        Assert.Contains("Sample Tool 21", rendered.Find(proposedRow).TextContent);
        rendered.Find(".knowledge-tools-toolbar select").Change("modified");
        Assert.HasCount(20, rendered.FindAll(proposedRow));
        Assert.Contains("Sample Tool 31", rendered.Find(proposedRow).TextContent);
        Assert.AreEqual(filteredResults, rendered.Find(pagerStatus).TextContent);
        rendered.Find(nextPage).Click();
        Assert.Contains("Sample Tool 51", rendered.Find(proposedRow).TextContent);
        rendered.Find(".collection-pager select").Change("50");
        Assert.HasCount(21, rendered.FindAll(proposedRow));

        rendered.Find("[data-testid=knowledge-tools-published-tab]").Click();
        Assert.HasCount(50, rendered.FindAll(publishedLink));
        Assert.AreEqual(allResults, rendered.Find(pagerStatus).TextContent);
        rendered.Find(nextPage).Click();
        Assert.AreEqual("Sample Tool 51", rendered.Find(publishedLink).TextContent);
        rendered.Find(search).Input("sample-01");
        Assert.AreEqual("Sample Tool 01", rendered.Find(publishedLink).TextContent);
        rendered.Find(search).Input("no-matching-tool");
        Assert.IsEmpty(rendered.FindAll(publishedLink));
        Assert.IsEmpty(rendered.FindAll(".collection-pager"));
    }

    [TestMethod]
    [DataRow("en-US", "knowledge_projection_acquisition_missing", "No successful acquisition with artifacts", "Run an acquisition")]
    [DataRow("fr-FR", "knowledge_projection_acquisition_missing", "Aucune acquisition réussie avec des artefacts", "Lancez une acquisition")]
    [DataRow("en-US", "knowledge_projection_acquisition_stale", "exceeds the maximum age", "Run a new acquisition")]
    [DataRow("fr-FR", "knowledge_projection_acquisition_stale", "dépasse l’âge maximal", "Lancez une nouvelle acquisition")]
    [DataRow("en-US", "knowledge_projection_data_source_disabled", "This Data Source is disabled", "Enable it")]
    [DataRow("fr-FR", "knowledge_projection_data_source_disabled", "Cette Data Source est désactivée", "Activez-la")]
    public void ToolProposalShowsLocalizedReasonAndExactSourceOnce(string locale, string code, string reason, string action)
    {
        using var culture = new TestCultureScope(locale);
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source, exposure: ExistingExposure());
        const string diagnostic = "Private server diagnostic with a different source name.";
        var issue = new KnowledgeProposalIssue(code,
            new ResourceReference("reference", ResourceScopeRef.Instance, ResourceNamespace.Parse("investigation")), Guid.NewGuid());
        var tool = new KnowledgeToolProposal
        {
            Route = "invoices.query_documents",
            DefinitionName = "documentation.access.invoices.query-documents",
            Operation = KnowledgeSourceOperation.StructuredQuery,
            DisplayName = "Invoice query",
            Description = "Query published invoice records",
            InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }),
            ContractDigest = "structure-contract",
            Change = "unavailable",
            Issue = diagnostic,
            IssueDetail = issue
        };
        client.ToolProposal = new()
        {
            SourceUid = source.Uid,
            SourceGeneration = source.Generation,
            Digest = "proposal-a",
            ToolSetName = source.Name + ".access",
            Ready = false,
            Tools = [tool],
            Issues = [diagnostic, diagnostic],
            IssueDetails = [issue, issue]
        };

        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(p => p.Add(v => v.Name, source.Name));
        DataSourceScreenTestSupport.Select(rendered, "tools");
        var warning = rendered.WaitForElement("[data-testid=knowledge-proposal-issue]");
        Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-proposal-issue]"));
        Assert.Contains("/instance/investigation/DataSource/reference", warning.TextContent);
        Assert.Contains(reason, warning.TextContent);
        Assert.Contains(action, warning.TextContent);
        Assert.Contains(code, warning.TextContent);
        Assert.DoesNotContain(diagnostic, rendered.Markup);
        Assert.DoesNotContain(reason, rendered.Find("[data-testid=knowledge-proposed-tool]").TextContent);
        Assert.AreEqual(warning.Id, rendered.Find("[data-testid=knowledge-tool-preview]").GetAttribute("aria-describedby"));
        Assert.IsTrue(rendered.Find("[data-testid=knowledge-publish-tools]").HasAttribute("disabled"));

        // An optional binding can block only a single Tool without blocking publication.
        client.ToolProposal = client.ToolProposal with { Ready = true, Issues = [], IssueDetails = [] };
        rendered.Find("[data-testid=knowledge-refresh-tools]").Click();
        rendered.WaitForAssertion(() => Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-proposal-issue]")));
        var row = rendered.Find("[data-testid=knowledge-proposed-tool]").TextContent;
        Assert.Contains(reason, row);
        Assert.Contains("/instance/investigation/DataSource/reference", row);
        Assert.Contains(code, row);
        Assert.DoesNotContain(diagnostic, rendered.Markup);
        Assert.IsFalse(rendered.Find("[data-testid=knowledge-tool-preview]").HasAttribute("aria-describedby"));
    }

    [TestMethod]
    [DataRow("en-US", "This operation is unavailable", "Resolve the conflict")]
    [DataRow("fr-FR", "Cette opération est indisponible", "Résolvez le conflit")]
    public void LegacyToolProposalPreservesCodesAndHidesFreeText(string locale, string unavailable, string conflict)
    {
        using var culture = new TestCultureScope(locale);
        var source = ProjectedSource();
        const string diagnostic = "Data Source 'private-reference' has no successful acquisition with artifacts.";
        const string code = "knowledge_source_tool_set_conflict";
        var client = new KnowledgeClientStub(source, exposure: ExistingExposure())
        {
            ToolProposal = new()
            {
                SourceUid = source.Uid,
                SourceGeneration = source.Generation,
                Digest = "proposal-a",
                ToolSetName = source.Name + ".access",
                Ready = false,
                Issues = [diagnostic, code]
            }
        };
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(p => p.Add(v => v.Name, source.Name));
        DataSourceScreenTestSupport.Select(rendered, "tools");
        rendered.WaitForAssertion(() => Assert.HasCount(2, rendered.FindAll("[data-testid=knowledge-proposal-issue]")));
        var warnings = rendered.FindAll("[data-testid=knowledge-proposal-issue]");
        Assert.Contains(unavailable, warnings[0].TextContent);
        Assert.IsNull(warnings[0].QuerySelector("code"));
        Assert.Contains(conflict, warnings[1].TextContent);
        Assert.AreEqual(code, warnings[1].QuerySelector("code")?.TextContent);
        Assert.DoesNotContain("private-reference", rendered.Markup);
    }

    [TestMethod]
    [DataRow("en-US", "Refresh proposed Tools", "Added")]
    [DataRow("fr-FR", "Actualiser les Tools proposés", "Ajouté")]
    public void ToolProposalRefreshIsIndependentOfPublishedExposureAndPublicationCarriesReviewedDigest(string locale, string refresh, string added)
    {
        using var culture = new TestCultureScope(locale);
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source, exposure: ExistingExposure());
        var tool = new Agentstration.Knowledge.Contracts.KnowledgeToolProposal
        {
            Route = "invoices.query_documents",
            DefinitionName = "documentation.access.invoices.query-documents",
            Operation = Agentstration.Knowledge.Contracts.KnowledgeSourceOperation.StructuredQuery,
            DisplayName = "Invoice query",
            Description = "Query published invoice records",
            Contribution = new("invoices", source.Uid),
            Profile = new("odata/4.01", "1.0", "odata-options+json", "declared-model-digest"),
            DataSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object", properties = new { invoiceNumber = new { type = "string" } } }),
            InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }),
            ContractDigest = "structure-contract"
        };
        client.ToolProposal = new() { SourceUid = source.Uid, SourceGeneration = source.Generation, Digest = "proposal-a", ToolSetName = source.Name + ".access", Ready = true, Tools = [tool] };
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(p => p.Add(v => v.Name, source.Name));
        DataSourceScreenTestSupport.Select(rendered, "tools");
        rendered.WaitForAssertion(() => Assert.AreEqual(refresh, rendered.Find("[data-testid=knowledge-refresh-tools]").TextContent));
        var proposed = rendered.Find("[data-testid=knowledge-proposed-tool]").TextContent;
        Assert.Contains(added, proposed);
        Assert.Contains("invoices", proposed);
        Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-tool-link]"));
        Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-proposed-tool] .collection-actions-menu"));
        rendered.Find("[data-testid=knowledge-tool-preview]").Click();
        var contract = rendered.Find("[data-testid=knowledge-tool-proposal-preview]").TextContent;
        Assert.Contains(source.Uid.ToString(), contract);
        Assert.Contains("declared-model-digest", contract);
        Assert.Contains("invoiceNumber", contract);
        Assert.Contains(locale == "fr-FR" ? "Contribution fixée" : "Fixed contribution", contract);
        rendered.Find(".resource-preview-heading button").Click();
        Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-tool-proposal-preview]"));
        rendered.Find("[data-testid=knowledge-tools-published-tab]").Click();
        Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-tool-link]"));
        Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-proposed-tool]"));
        rendered.Find("[data-testid=knowledge-tools-proposed-tab]").Click();
        Assert.IsNull(client.PublishedExposureRequest);
        var calls = client.ProposalCalls;
        client.ToolProposal = client.ToolProposal with { Digest = "proposal-b", Tools = [tool with { Change = "modified", DisplayName = "Changed coverage" }] };
        rendered.Find("[data-testid=knowledge-refresh-tools]").Click();
        rendered.WaitForAssertion(() => Assert.IsGreaterThan(calls, client.ProposalCalls));
        Assert.Contains("Changed coverage", rendered.Find("[data-testid=knowledge-proposed-tool]").TextContent);
        Assert.Contains("1.0.0", rendered.Find("[data-testid=knowledge-source-tool-exposure] .panel-header").TextContent);
        Assert.Contains(locale == "fr-FR" ? "Tools proposés actualisés." : "Proposed Tools refreshed.", rendered.Find("[data-testid=page-notification]").TextContent);
        Assert.IsNull(client.PublishedExposureRequest);
        rendered.Find("[data-testid=knowledge-publish-tools]").Click();
        rendered.Find("[data-testid=knowledge-confirm-publish-tools]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual("proposal-b", client.PublishedExposureRequest?.ProposalDigest));
    }

}
