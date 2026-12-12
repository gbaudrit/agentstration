using System.Text;
using System.Text.Json;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge.Contracts;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class KnowledgeDocumentPublicationLimitTests
{
    [TestMethod]
    [DataRow(4, new[] { 8, 3, 7, 1 }, 2)]
    [DataRow(5, new[] { 8, 3, 7, 1, 6 }, 2)]
    [DataRow(6, new[] { 8, 3, 7, 1, 6, 2 }, 3)]
    public void SelectKeepsTheEarliestRecordsAcrossArtifactsAndCountsAllArrivals(
        int maximum, int[] expectedValues, int expectedArtifacts)
    {
        var limit = new KnowledgeDocumentPublicationLimit(maximum);
        int[][] arrivals = [[8, 3], [7, 1, 6], [2]];
        var published = new List<int>();
        var artifacts = 0;

        foreach (var values in arrivals)
        {
            var records = JsonSerializer.SerializeToUtf8Bytes(values.Select(value => new { value }));
            if (limit.Select(records, "", published.Count) is { } batch)
            {
                using var document = JsonDocument.Parse(batch);
                published.AddRange(document.RootElement.EnumerateArray().Select(record => record.GetProperty("value").GetInt32()));
                artifacts++;
            }
        }

        CollectionAssert.AreEqual(expectedValues, published.ToArray());
        Assert.AreEqual(expectedArtifacts, artifacts);
        var expectedWarning = maximum < 6 ? new KnowledgePublicationLimitWarning(6, expectedValues.Length, maximum) : null;
        Assert.AreEqual(expectedWarning, limit.GetWarning(published.Count));
    }

    [TestMethod]
    public void SelectTruncatesOnlyTheArraySelectedThroughAnEscapedPointer()
    {
        var limit = new KnowledgeDocumentPublicationLimit(1);
        var input = Encoding.UTF8.GetBytes("""{"a/b":{"~items":[{"value":8},{"value":3}]},"metadata":"keep"}""");

        var selected = limit.Select(input, "/a~1b/~0items", 0);

        Assert.IsNotNull(selected);
        using var document = JsonDocument.Parse(selected.Value);
        var root = document.RootElement;
        Assert.AreEqual("keep", root.GetProperty("metadata").GetString());
        Assert.AreEqual(8, root.GetProperty("a/b").GetProperty("~items").EnumerateArray().Single().GetProperty("value").GetInt32());
        Assert.AreEqual(new KnowledgePublicationLimitWarning(2, 1, 1), limit.GetWarning(1));
    }

    [TestMethod]
    public void SelectCountsASingleObjectAndSkipsTheNextObjectWhenFull()
    {
        var limit = new KnowledgeDocumentPublicationLimit(1);
        var input = Encoding.UTF8.GetBytes("""{"value":8}""");

        var first = limit.Select(input, "", 0);
        var second = limit.Select(input, "", 1);

        Assert.IsNotNull(first);
        CollectionAssert.AreEqual(input, first.Value.ToArray());
        Assert.IsNull(second);
        Assert.AreEqual(new KnowledgePublicationLimitWarning(2, 1, 1), limit.GetWarning(1));
    }
}
