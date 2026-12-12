using Agentstration.Knowledge.Contracts;
using Agentstration.Web.Components.Pages;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSourceEditorTests
{
    [TestMethod]
    [DataRow("en-US", KnowledgeContentAvailability.Unknown, "Not checked")]
    [DataRow("fr-FR", KnowledgeContentAvailability.Unknown, "Non vérifiée")]
    [DataRow("en-US", KnowledgeContentAvailability.Retired, "Retired")]
    [DataRow("fr-FR", KnowledgeContentAvailability.Retired, "Retiré")]
    public void NativeStatusSeparatesPublicationStateFromContentAvailability(string cultureName, KnowledgeContentAvailability availability, string text)
    {
        using var culture = new TestCultureScope(cultureName);
        var client = new KnowledgeClientStub(ProjectedSource())
        {
            ContentStatus = new()
            {
                SourceUid = Guid.NewGuid(),
                State = "ready",
                CheckedAt = DateTimeOffset.UnixEpoch,
                ContentAvailability = availability
            }
        };
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeContentAccess>(parameters => parameters.Add(value => value.SourceName, "knowledge"));
        rendered.Find("[data-testid=knowledge-retrieval-operation]").Change("get_status");
        rendered.Find("[data-testid=knowledge-retrieval-run]").Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.Contains(text, rendered.Find("[data-testid=knowledge-content-availability]").TextContent);
            Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-content-status]"));
            Assert.Contains(cultureName == "fr-FR" ? "Publication prête" : "Publication ready",
                rendered.Find("[data-testid=knowledge-content-status]").TextContent);
        });
    }
    [TestMethod]
    [DataRow("en-US", "The OData query was rejected.", "No results match this query")]
    [DataRow("fr-FR", "La requête OData a été refusée.", "Aucun résultat pour cette requête")]
    public void StructuredQueryShowsStandardDiagnosticAndEmptyResult(string cultureName, string invalid, string empty)
    {
        using var culture = new TestCultureScope(cultureName);
        var calls = 0;
        var client = new KnowledgeClientStub(ProjectedSource())
        {
            DocumentQuery = _ => ++calls == 1
                ? Task.FromException<KnowledgeAccessResult>(new Agentstration.Web.Console.AgentstrationApiException("$filter is invalid.", "diagnostic")
                { ProblemType = "https://agentstration.dev/problems/invalid_query" })
                : Task.FromResult(new KnowledgeAccessResult { State = "empty", SourceUid = Guid.NewGuid(), SnapshotId = "snapshot-1" })
        };
        using var context = CreateContext(client);
        var page = context.Render<KnowledgeContentAccess>(parameters => parameters
            .Add(value => value.SourceName, "knowledge").Add(value => value.SupportsStructured, true));
        page.Find("[data-testid=knowledge-retrieval-operation]").Change("query_documents");
        page.Find("[data-testid=knowledge-retrieval-run]").Click();
        page.WaitForAssertion(() => Assert.Contains(invalid, page.Find(".contract-failure-details").TextContent));
        var details = page.Find(".contract-failure-toggle");
        Assert.AreEqual("false", details.GetAttribute("aria-expanded"));
        details.Click();
        Assert.Contains("invalid_query", page.Find(".contract-failure-body").TextContent);
        page.Find("[data-testid=knowledge-retrieval-run]").Click();
        page.WaitForAssertion(() =>
        {
            Assert.IsEmpty(page.FindAll(".contract-failure-details"));
            Assert.Contains(empty, page.Find("[data-testid=knowledge-retrieval-result]").TextContent);
        });
    }

}
