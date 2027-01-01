using System.Text.Json;
using Agentstration.Resources;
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

    [TestMethod]
    public async Task StructuredDeliveryKeepsEveryOccurrenceAcrossBatchBoundariesAndWithholdsPartialContracts()
    {
        var recipient = Guid.NewGuid();
        var transport = new PositionalTransport();
        var delivery = new RuntimeReferenceDelivery(null!, null!, transport);
        const string handle = "[[d:article/url]]";
        var input = JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Repeat("[[v:one]]", 63).ToArray(),
            tail = new { link = handle + " " + handle, literal = "\\" + handle, last = "[[v:one]]" }
        });
        Task<JsonElement?> RenderAsync(Guid reader) => delivery.RenderContractAsync(input, ResourceScopeRef.Instance,
            RuntimeAssignmentTargetKind.FlowRun, "flow", recipient, reader, _ => ValueTask.CompletedTask, default);
        Assert.IsNull(await RenderAsync(Guid.NewGuid()));
        Assert.IsEmpty(transport.Batches);
        var copy = await RenderAsync(recipient);
        Assert.HasCount(2, transport.Batches);
        Assert.HasCount(64, transport.Batches[0]);
        Assert.AreEqual(handle, transport.Batches[0][63]);
        CollectionAssert.AreEqual(new[] { handle, "[[v:one]]" }, transport.Batches[1]);
        var tail = copy!.Value.GetProperty("tail");
        Assert.AreEqual("64/63 2/0", tail.GetProperty("link").GetString());
        Assert.AreEqual(handle, tail.GetProperty("literal").GetString());
        Assert.AreEqual("2/1", tail.GetProperty("last").GetString());
        transport.DenyLast = true;
        Assert.IsNull(await RenderAsync(recipient));
        Assert.AreEqual(handle + " " + handle, input.GetProperty("tail").GetProperty("link").GetString());
    }

    private sealed class PositionalTransport : IRuntimeReferenceReadTransport
    {
        public bool IsConfigured => true;
        public int MaximumBatchSize => 64;
        public List<string[]> Batches { get; } = [];
        public bool DenyLast { get; set; }

        public Task<IReadOnlyList<string?>> ResolveAsync(ResourceScopeRef scope, RuntimeAssignmentTargetKind targetKind,
            string rootRunId, Guid recipient, IReadOnlyList<string> handles, CancellationToken cancellationToken)
        {
            Batches.Add(handles.ToArray());
            return Task.FromResult<IReadOnlyList<string?>>(handles.Select((_, index) =>
                DenyLast && handles.Count == 2 && index == 1 ? null : $"{handles.Count}/{index}").ToArray());
        }
    }
}
