using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSourceEditorTests
{
    [TestMethod]
    public async Task OnlyLeftCardsSelectPreviewAndDraftChangesMarkItStale()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new KnowledgeClientStub());
        var owner = new ConsoleContextState(new TransformationContextProvider());
        await owner.EnsureLoadedAsync(default);
        context.Services.AddSingleton(owner);
        context.Services.AddSingleton<IConsoleNavigationContext>(new KnowledgeNavigationContext("/instance"));
        context.Services.AddSingleton<ITransformationFunctionsClient>(new FunctionClientStub());
        var authoring = new PreviewClient();
        context.Services.AddSingleton<ISourceAuthoringClient>(authoring);
        var operation = new ConnectedServiceOperationRevisionReference(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "ConnectedServiceOperation", "operation"), Guid.NewGuid(), 1, "digest");
        var sample = new SourceSample("sample", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ResourceScopeRef.Instance,
            new(operation, JsonSerializer.SerializeToElement(new { })), SourceSampleState.Ready, DateTimeOffset.MinValue, DateTimeOffset.MaxValue,
            JsonSerializer.SerializeToElement(new { a = 1, b = 2 }));
        authoring.Sample = sample;
        IReadOnlyList<FlowCompositionCall> calls = [Call("/a"), Call("/b")];
        var rendered = context.Render<FlowSequenceEditor>(p => p.Add(c => c.Value, calls).Add(c => c.PreparedSample, sample)
            .Add(c => c.ValueChanged, next => calls = next));
        rendered.Find("[data-testid=source-preview-recalculate]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual(1, authoring.Replays));
        Assert.AreEqual("current", rendered.Find("[data-testid=flow-sequence-editor]").GetAttribute("data-preview-state"));
        rendered.FindAll("[data-testid=source-sequence-select]")[1].Click();
        var preview = rendered.Find("[data-testid=source-sequence-preview]");
        Assert.Contains("/b", preview.TextContent);
        Assert.IsEmpty(preview.QuerySelectorAll("select"));
        Assert.IsEmpty(preview.QuerySelectorAll("[data-testid=flow-sequence-up], [data-testid=flow-sequence-down]"));
        rendered.FindAll("[data-testid=flow-sequence-up]")[1].Click();
        rendered.Render(p => p.Add(c => c.Value, calls));
        Assert.AreEqual("/b", calls[0].Parameters.GetProperty("path").GetString());
        Assert.AreEqual("1", rendered.Find("[data-testid=source-sequence-preview]").GetAttribute("data-selected-position"));
        Assert.HasCount(1, rendered.FindAll("[data-testid=source-preview-stale]"));
        Assert.AreEqual("stale", rendered.Find("[data-testid=flow-sequence-editor]").GetAttribute("data-preview-state"));
        Assert.AreEqual(1, authoring.Replays);
        rendered.Find("[data-testid=source-preview-recalculate]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual(2, authoring.Replays));
        Assert.HasCount(1, rendered.FindAll("[data-testid=source-sequence-preview] [data-testid=source-value-inspector]"));
        authoring.Sample = sample with { Id = "expired", ExpiresAt = DateTimeOffset.MinValue };
        rendered.Render(p => p.Add(c => c.PreparedSample, authoring.Sample));
        Assert.IsEmpty(rendered.FindAll("[data-testid=source-sequence-preview] [data-testid=source-value-inspector]"));
        Assert.IsTrue(rendered.Find("[data-testid=source-preview-recalculate]").HasAttribute("disabled"));

        static FlowCompositionCall Call(string path) => new() { Function = new("select", "1.0.0", ResourceScopeRef.Instance), Parameters = JsonSerializer.SerializeToElement(new { path }) };
    }
    [TestMethod]
    public async Task CardBodySelectionChangesTheResultWithoutReplayingOrAcquiring()
    {
        using var context = await PreviewContextAsync();
        var authoring = new PreviewClient(); context.Services.AddSingleton<ISourceAuthoringClient>(authoring);
        var sample = PreviewSample(); authoring.Sample = sample;
        IReadOnlyList<FlowCompositionCall> calls = [PreviewCall("/a"), PreviewCall("/b")];
        var rendered = context.Render<FlowSequenceEditor>(p => p.Add(c => c.Value, calls).Add(c => c.PreparedSample, sample));
        rendered.Find("[data-testid=source-preview-recalculate]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual(1, authoring.Replays));
        // Click the whole card, not its small selection button.
        rendered.FindAll("[data-testid=flow-sequence-call]")[1].Click();
        Assert.AreEqual("2", rendered.Find("[data-testid=source-sequence-preview]").GetAttribute("data-selected-position"));
        Assert.Contains("/b", rendered.Find("[data-testid=source-value-inspector]").TextContent);
        rendered.FindAll("[data-testid=flow-sequence-call]")[0].Click();
        Assert.Contains("/a", rendered.Find("[data-testid=source-value-inspector]").TextContent);
        Assert.AreEqual(1, authoring.Replays);
    }

    [TestMethod]
    public async Task FailedPreviewKeepsTheSampleAndRetryUsesTheSameResponse()
    {
        using var context = await PreviewContextAsync();
        var authoring = new PreviewClient { Sample = PreviewSample(), ReplayFailure = new AgentstrationApiException("invalid transformation", "fixture", System.Net.HttpStatusCode.UnprocessableEntity) };
        context.Services.AddSingleton<ISourceAuthoringClient>(authoring);
        var rendered = context.Render<FlowSequenceEditor>(p => p.Add(c => c.PreparedSample, PreviewSample()).Add(c => c.Value, [PreviewCall("/a")]));
        rendered.Find("[data-testid=source-preview-recalculate]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual(1, authoring.Replays));
        Assert.IsFalse(rendered.Find("[data-testid=source-preview-recalculate]").HasAttribute("disabled"));
        Assert.Contains("raw response", rendered.Find("[data-testid=source-value-inspector]").TextContent);
        rendered.Find("[data-testid=source-preview-recalculate]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual(2, authoring.Replays));
        CollectionAssert.AreEqual(new[] { "sample", "sample" }, authoring.ReplaySamples);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RemountRestoresOnlyAnAuthorizedUnexpiredSample(bool revoked)
    {
        using var context = await PreviewContextAsync();
        var selections = new SourceSampleSelectionState(TimeProvider.System);
        context.Services.AddSingleton(selections);
        var authoring = new PreviewClient { Sample = PreviewSample() };
        context.Services.AddSingleton<ISourceAuthoringClient>(authoring);
        var first = context.Render<FlowSequenceEditor>(p => p.Add(c => c.SampleContextKey, "DataSource:nantes")
            .Add(c => c.PreparedSample, authoring.Sample));
        first.Dispose();
        if (revoked) authoring.ReadFailure = new AgentstrationApiException("forbidden", "fixture", System.Net.HttpStatusCode.Forbidden);
        var next = context.Render<FlowSequenceEditor>(p => p.Add(c => c.SampleContextKey, "DataSource:nantes"));
        next.WaitForAssertion(() => Assert.AreEqual(2, authoring.Gets));
        Assert.AreEqual(revoked, next.Find("[data-testid=source-preview-recalculate]").HasAttribute("disabled"));
        Assert.AreEqual(!revoked, next.FindAll("[data-testid=source-value-inspector]").Count == 1);
        var other = context.Render<FlowSequenceEditor>(p => p.Add(c => c.SampleContextKey, "DataSource:another"));
        Assert.IsTrue(other.Find("[data-testid=source-preview-recalculate]").HasAttribute("disabled"));
        Assert.AreEqual(2, authoring.Gets);
    }

    [TestMethod]
    public async Task PreparedPayloadIsNotDisplayedWithoutCurrentServerAuthorization()
    {
        using var context = await PreviewContextAsync();
        var authoring = new PreviewClient { ReadFailure = new AgentstrationApiException("forbidden", "fixture", System.Net.HttpStatusCode.Forbidden) };
        context.Services.AddSingleton<ISourceAuthoringClient>(authoring);
        var rendered = context.Render<FlowSequenceEditor>(p => p.Add(c => c.PreparedSample, PreviewSample()));
        rendered.WaitForAssertion(() => Assert.AreEqual(1, authoring.Gets));
        Assert.IsEmpty(rendered.FindAll("[data-testid=source-value-inspector]"));
        Assert.IsTrue(rendered.Find("[data-testid=source-preview-recalculate]").HasAttribute("disabled"));
        rendered.Render();
        Assert.AreEqual(1, authoring.Gets);
    }

    [TestMethod]
    public async Task ExpiredRememberedSampleDoesNotRestoreOrAcquireContent()
    {
        using var context = await PreviewContextAsync();
        var clock = new PreviewClock(); context.Services.AddSingleton<TimeProvider>(clock);
        context.Services.AddSingleton(new SourceSampleSelectionState(clock));
        var authoring = new PreviewClient { Sample = PreviewSample() with { ExpiresAt = clock.GetUtcNow().AddMinutes(15) } };
        context.Services.AddSingleton<ISourceAuthoringClient>(authoring);
        var first = context.Render<FlowSequenceEditor>(p => p.Add(c => c.SampleContextKey, "source").Add(c => c.PreparedSample, authoring.Sample));
        first.Dispose(); clock.Now = clock.Now.AddMinutes(16);
        var next = context.Render<FlowSequenceEditor>(p => p.Add(c => c.SampleContextKey, "source"));
        Assert.IsTrue(next.Find("[data-testid=source-preview-recalculate]").HasAttribute("disabled"));
        Assert.IsEmpty(next.FindAll("[data-testid=source-value-inspector]"));
        Assert.AreEqual(1, authoring.Gets);
    }
    private sealed class PreviewClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = TimeProvider.System.GetUtcNow();
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static SourceSample PreviewSample() => new("sample", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ResourceScopeRef.Instance,
        new(new(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "ConnectedServiceOperation", "operation"), Guid.NewGuid(), 1, "digest"), JsonSerializer.SerializeToElement(new { })),
        SourceSampleState.Ready, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, JsonSerializer.SerializeToElement("raw response"));
    private static FlowCompositionCall PreviewCall(string path) => new() { Function = new("select", "1.0.0", ResourceScopeRef.Instance), Parameters = JsonSerializer.SerializeToElement(new { path }) };
    private static async Task<BunitContext> PreviewContextAsync()
    {
        var context = CreateContext(new KnowledgeClientStub());
        var owner = new ConsoleContextState(new TransformationContextProvider()); await owner.EnsureLoadedAsync(default);
        context.Services.AddSingleton(owner);
        context.Services.AddSingleton<IConsoleNavigationContext>(new KnowledgeNavigationContext("/instance"));
        context.Services.AddSingleton<ITransformationFunctionsClient>(new FunctionClientStub());
        return context;
    }
    private sealed class PreviewClient : ISourceAuthoringClient
    {
        public int Replays { get; private set; }
        public int Gets { get; private set; }
        public SourceSample? Sample { get; set; }
        public Exception? ReplayFailure { get; set; }
        public Exception? ReadFailure { get; set; }
        public List<string> ReplaySamples { get; } = [];
        public Func<SourceSequenceRequest, Task<SourceSequenceAnalysis>>? Analyze { get; set; }
        public Task<SourceSequenceAnalysis> AnalyzeAsync(SourceSequenceRequest request, CancellationToken ct) => Analyze?.Invoke(request) ?? Task.FromResult(new SourceSequenceAnalysis(request.Calls, []));
        public Task<SourceSequencePreview> ReplayAsync(string id, ReplaySourceSampleRequest request, CancellationToken ct)
        {
            Replays++; ReplaySamples.Add(id);
            if (ReplayFailure is { } failure) { ReplayFailure = null; return Task.FromException<SourceSequencePreview>(failure); }
            return Task.FromResult(new SourceSequencePreview("fingerprint", [JsonSerializer.SerializeToElement(new { }), .. request.Calls.Select(c => c.Parameters.GetProperty("path"))]));
        }
        public Task<SourceSample> AcquireAsync(AcquireSourceSampleRequest request, CancellationToken ct) => throw new AssertFailedException("Preview must not acquire data.");
        public Task<SourceSample> GetAsync(string id, CancellationToken ct) { Gets++; return ReadFailure is { } failure ? Task.FromException<SourceSample>(failure) : Task.FromResult(Sample!); }
        public Task DeleteAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ConsumedSampleCandidate>> CandidatesAsync(ResourceReference source, CancellationToken ct) => throw new NotSupportedException();
        public Task<SourceSample> PrepareConsumedAsync(PrepareConsumedSampleRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<Agentstration.Knowledge.Contracts.PreparedKnowledgePreview> PrepareKnowledgeAsync(Agentstration.Knowledge.Contracts.PrepareKnowledgePreviewRequest request, CancellationToken ct) => throw new NotSupportedException();
    }
}
