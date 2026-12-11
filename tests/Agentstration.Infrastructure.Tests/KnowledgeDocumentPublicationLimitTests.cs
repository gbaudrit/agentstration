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
            var records = JsonSerializer.SerializeToElement(values.Select(value => new { value }));
            if (limit.Select(records, published.Count) is { } batch)
            {
                published.AddRange(batch.EnumerateArray().Select(record => record.GetProperty("value").GetInt32()));
                artifacts++;
            }
        }

        CollectionAssert.AreEqual(expectedValues, published.ToArray());
        Assert.AreEqual(expectedArtifacts, artifacts);
        var expectedWarning = maximum < 6 ? new KnowledgePublicationLimitWarning(6, expectedValues.Length, maximum) : null;
        Assert.AreEqual(expectedWarning, limit.GetWarning(published.Count));
    }
}
