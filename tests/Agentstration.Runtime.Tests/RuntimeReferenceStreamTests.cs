using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class RuntimeReferenceStreamTests
{
    [TestMethod]
    public async Task PublishesSafePrefixesAndResolvesAcrossEverySplit()
    {
        const string answer = "Open [[v:a1]] and repeat [[v:a1]].";
        for (var split = 0; split <= answer.Length; split++)
        {
            var reader = new RuntimeReferenceOutputReader((alias, _) =>
            {
                Assert.AreEqual("a1", alias);
                return Task.FromResult<string?>("https://example.test/record");
            });
            var left = await reader.ReadAsync(answer[..split], false, default);
            var right = await reader.ReadAsync(answer[split..], true, default);
            Assert.AreEqual("Open https://example.test/record and repeat https://example.test/record.", left + right);
            if (split == "Open [[".Length)
                Assert.AreEqual("Open ", left);
        }
    }

    [TestMethod]
    public async Task EscapedSourceSurvivesEverySplitWithoutCallingResolver()
    {
        const string source = @"[Link] and \[[v:literal]] plus [[d:/name]] and [";
        var wire = RuntimeReferenceStream.EscapeLiteral(source);
        for (var split = 0; split <= wire.Length; split++)
        {
            var reader = new RuntimeReferenceOutputReader((_, _) =>
                throw new AssertFailedException("Escaped text attempted to resolve a reference."));
            var left = await reader.ReadAsync(wire[..split], false, default);
            var right = await reader.ReadAsync(wire[split..], true, default);
            Assert.AreEqual(source, left + right);
        }
    }

    [TestMethod]
    public async Task ReservedNamespacesAndUnavailableValuesAreMasked()
    {
        var calls = 0;
        var reader = new RuntimeReferenceOutputReader((alias, _) =>
        {
            calls++;
            Assert.AreEqual("missing", alias);
            return Task.FromResult<string?>(null);
        });
        var result = await reader.ReadAsync("[[v:missing]] [[s:private]] [[p:internal]]", true, default);
        Assert.AreEqual("[unavailable] [unavailable] [unavailable]", result);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void BoundsUnfinishedReservedMarkers()
    {
        var reader = new RuntimeReferenceStream();
        Assert.AreEqual("safe ", reader.Read("safe [[v:").Single().Text);
        var rejected = Assert.ThrowsExactly<RuntimeGovernedOperationException>(() => reader.Read(new string('a', 600)));
        Assert.AreEqual("invalid_reference_marker", rejected.Code);
    }
}
