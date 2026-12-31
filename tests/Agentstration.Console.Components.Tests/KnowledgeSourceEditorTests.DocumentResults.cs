using System.Text.Json;
using Agentstration.Knowledge.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Components.Pages;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSourceEditorTests
{
    [TestMethod]
    [DataRow("en-US", "Record 3", "Record 9")]
    [DataRow("fr-FR", "Ligne 3", "Ligne 9")]
    public async Task KnowledgeDocumentPageAndRecordLineageFollowTheCursor(
        string locale, string firstOrdinal, string secondOrdinal)
    {
        using var culture = new TestCultureScope(locale);
        var source = ProjectedSource();
        var calls = new List<KnowledgeDocumentQueryRequest>();
        var contribution = new KnowledgeContributionSelection("observations", Guid.NewGuid());
        var firstDocument = "first-" + new string('d', 180);
        var firstArtifact = "artifact-" + new string('a', 180);
        var client = new KnowledgeClientStub(source)
        {
            DocumentQuery = request =>
            {
                calls.Add(request);
                var first = request.Cursor is null;
                var document = first ? firstDocument : "second-document";
                var artifact = first ? firstArtifact : "second-artifact";
                return Task.FromResult(new KnowledgeAccessResult
                {
                    State = "ready",
                    SourceUid = source.Uid,
                    Contribution = contribution,
                    SnapshotId = "snapshot-7",
                    QueryProfile = new("odata/4.01", "1.0", "odata-options+json", "model-7"),
                    DocumentPage = new([new(document, "revision-7",
                        JsonSerializer.SerializeToElement(new { title = first ? "alpha" : "beta" }))], []),
                    Records = [new(document, artifact, first ? 2 : 8)],
                    NextCursor = first ? "cursor-2" : null
                });
            }
        };
        using var context = CreateContext(client);
        var page = context.Render<KnowledgeContentAccess>(p => p.Add(c => c.SourceName, source.Name)
            .Add(c => c.SupportsStructured, true));
        const string operation = "[data-testid=knowledge-retrieval-operation]";
        const string result = "[data-testid=knowledge-document-query-result]";
        const string lineage = "[data-testid=knowledge-record-lineage]";
        const string next = "[data-testid=knowledge-read-next]";
        await page.Find(operation).ChangeAsync("query_documents");
        await page.Find("[data-testid=knowledge-retrieval-run]").ClickAsync();
        Assert.AreEqual("{}", calls.Single().Query?.GetRawText());
        Assert.Contains("snapshot-7", page.Find("[data-testid=knowledge-retrieval-result]").TextContent);
        Assert.Contains("model-7", page.Find("[data-testid=knowledge-retrieval-result]").TextContent);
        VerifyPage(firstDocument, firstArtifact, "alpha", firstOrdinal);

        await page.Find(next).ClickAsync();
        Assert.HasCount(2, calls);
        Assert.AreEqual("cursor-2", calls[1].Cursor);
        Assert.AreEqual(contribution, calls[1].Contribution);
        Assert.IsNull(calls[1].Query);
        VerifyPage("second-document", "second-artifact", "beta", secondOrdinal);
        Assert.DoesNotContain(firstArtifact, page.Markup);
        Assert.DoesNotContain(firstDocument, page.Markup);
        Assert.IsEmpty(page.FindAll(next));
        await page.Find(operation).ChangeAsync("get_status");
        Assert.IsEmpty(page.FindAll(result + ", " + lineage));

        void VerifyPage(string document, string artifact, string title, string ordinal)
        {
            var documents = JsonSerializer.Deserialize<StorageDocumentPage>(page.Find(result).TextContent);
            Assert.IsNotNull(documents);
            var row = documents.Documents.Single();
            Assert.AreEqual(document, row.Id);
            Assert.AreEqual(title, row.Value.GetProperty("title").GetString());
            var record = page.FindAll(lineage).Single();
            Assert.Contains(ordinal, record.TextContent);
            var identities = record.QuerySelectorAll(".copyable-value code");
            Assert.HasCount(2, identities);
            Assert.AreEqual(document, identities[0].TextContent);
            Assert.AreEqual(document, identities[0].GetAttribute("title"));
            Assert.AreEqual(artifact, identities[1].TextContent);
            Assert.AreEqual(artifact, identities[1].GetAttribute("title"));
        }
    }
}
