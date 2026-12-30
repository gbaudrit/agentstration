using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSourceEditorTests
{
    [TestMethod]
    [DataRow("en-US", "Projection in progress")]
    [DataRow("fr-FR", "Projection en cours")]
    public async Task ProjectionShowsProgressAndRefreshesWhileTheStartRequestIsPending(string language, string label)
    {
        using var culture = new TestCultureScope(language);
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source);
        var completed = (await client.StartProjectionAsync(source.Namespace, source.Name, new())).Value;
        client.Projections.Clear();
        var completion = new TaskCompletionSource<ResourceSnapshot<KnowledgeProjectionResource>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ProjectionStarter = (request, token) =>
        {
            client.Projections.Add(completed with { State = KnowledgeProjectionState.Running, CompletedAt = null, IdempotencyKey = request.IdempotencyKey });
            return completion.Task.WaitAsync(token);
        };
        await using var context = CreateContext(client);
        var clock = new ProjectionClock();
        context.Services.AddSingleton<TimeProvider>(clock);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/data-projections/" + source.Name + "#projections");
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));
        var start = rendered.Find("[data-testid='knowledge-start-projection']").ClickAsync(new MouseEventArgs());
        rendered.WaitForAssertion(() => Assert.Contains(label, rendered.Find("[data-testid='knowledge-start-projection']").TextContent));
        Assert.IsNotNull(rendered.Find("[data-testid='knowledge-projection-progress'] progress"));
        Assert.IsTrue(rendered.Find("[data-testid='knowledge-start-projection']").HasAttribute("disabled"));
        await rendered.InvokeAsync(clock.Tick);
        rendered.WaitForAssertion(() => Assert.AreEqual(1, rendered.FindAll("[data-testid='knowledge-projection-row']").Count));
        Assert.AreEqual("_blank", rendered.Find("[data-testid='knowledge-projection-row'] a[href*='/flow-runs/']").GetAttribute("target"));
        Assert.AreEqual(2, client.ProjectionStarts); // Includes fixture preparation; polling must never start a second request.
        client.Projections[0] = completed;
        client.Snapshots = [ExistingSnapshot()];
        completion.SetResult(new(completed, "etag-completed"));
        await start;
        rendered.WaitForAssertion(() => Assert.AreEqual(0, rendered.FindAll("[data-testid='knowledge-projection-progress']").Count));
        Assert.IsFalse(rendered.Find("[data-testid='knowledge-start-projection']").HasAttribute("disabled"));
        DataSourceScreenTestSupport.Select(rendered, "snapshots");
        Assert.Contains(ExistingSnapshot().Snapshot.Name, rendered.Markup);
        await context.DisposeAsync();
        Assert.IsTrue(clock.TimerDisposed);
    }

    [TestMethod]
    [DataRow("en-US", "This Data Projection is disabled.", "The Data Projection was enabled.", "The Data Projection was disabled.")]
    [DataRow("fr-FR", "Cette projection de données est désactivée.", "La projection de données a été activée.", "La projection de données a été désactivée.")]
    public async Task ResolvedProjectionLocalizesReadinessAndActivationFeedback(string language, string reason, string enabled, string disabled)
    {
        using var culture = new TestCultureScope(language);
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source with
        {
            Definition = source.Definition with { Enabled = false },
            Composition = new()
            {
                DependencyHash = "resolved",
                ProjectionFlow = new("knowledge-projection-builtin", ResourceNamespace.Default, "1.0.0", true, ProjectionInputSchema, null, KnowledgeFlowContracts.Projection)
            }
        });
        await using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));
        const string toggle = "[data-testid=knowledge-source-enabled]";
        Assert.Contains(reason, rendered.Markup);
        Assert.DoesNotContain("KnowledgeSource is disabled.", rendered.Markup);
        await rendered.Find(toggle).ChangeAsync(true);
        Assert.Contains(enabled, rendered.Find(".form-alert-success").TextContent);
        Assert.DoesNotContain(reason, rendered.Markup);
        await rendered.Find(toggle).ChangeAsync(false);
        Assert.Contains(disabled, rendered.Find(".form-alert-success").TextContent);
        Assert.Contains(reason, rendered.Markup);
    }

    [TestMethod]
    [DataRow("en-US", "A pinned Data Source profile is out of date. Review the binding.")]
    [DataRow("fr-FR", "Un profil de source de données associé à une liaison n’est plus à jour. Vérifiez la liaison.")]
    public async Task ProjectionOverviewLocalizesReadinessCodesAndPreservesUnmappedDiagnostics(string language, string localized)
    {
        using var culture = new TestCultureScope(language);
        const string stale = "Pinned Data Source Profile dependency for binding 'reference' is stale.";
        const string staleCode = "knowledge_projection_data_source_profile_stale";
        const string unknown = "The provider reported a new condition.";
        const string legacy = "Readiness details from an older server.";
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source)
        {
            ReadinessOverride = new(false, true, null, [unknown, stale, legacy],
                DataSources:
                [
                    new("reference", null, null, false, stale, null) { IssueCode = staleCode },
                    new("provider", null, null, false, unknown, null) { IssueCode = "provider_condition_new" },
                    new("older", null, null, false, legacy, null)
                ])
            {
                IssueCodes = ["provider_condition_new", staleCode, null]
            }
        };
        await using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));

        Assert.AreEqual($"{unknown} · {localized} · {legacy}", rendered.WaitForElement(".metric-card small").TextContent.Trim());
        var bindings = rendered.Find("[data-testid=knowledge-input-bindings]");
        foreach (var expected in new[] { localized, unknown, legacy })
            Assert.Contains(expected, bindings.TextContent);
        Assert.DoesNotContain(stale, bindings.TextContent);
        Assert.DoesNotContain(staleCode, rendered.Markup);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProjectionOverviewKeepsOriginalTextWhenSummaryCodesAreMissingOrMisaligned(bool misaligned)
    {
        using var culture = new TestCultureScope("fr-FR");
        const string first = "Original readiness diagnostic.";
        const string second = "Another readiness diagnostic.";
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source)
        {
            ReadinessOverride = new(false, true, null, [first, second],
                DataSources: [new("reference", null, null, false, second, null)])
            {
                IssueCodes = misaligned ? ["knowledge_projection_data_source_profile_stale"] : []
            }
        };
        await using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));

        Assert.AreEqual($"{first} · {second}", rendered.WaitForElement(".metric-card small").TextContent.Trim());
        Assert.Contains(second, rendered.Find("[data-testid=knowledge-input-bindings]").TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "No matching acquisition", "no publishable content")]
    [DataRow("fr-FR", "Aucune acquisition correspondante", "aucun contenu publiable")]
    public async Task ProjectionLocalizesAcquisitionFailuresAndPreservesReferences(string language, string missing, string empty)
    {
        using var culture = new TestCultureScope(language);
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source);
        var failed = (await client.StartProjectionAsync(source.Namespace, source.Name, new())).Value with
        {
            State = KnowledgeProjectionState.Failed,
            FailureStage = KnowledgeProjectionStage.Acquisition,
            ErrorCode = "knowledge_projection_acquisition_missing",
            ErrorMessage = "Binding 'input-1' has no matching acquisition.",
            InputIssues = [new("optional", "knowledge_projection_acquisition_empty", "The acquisition has no content.")]
        };
        client.Projections.Clear();
        client.ProjectionStarter = (_, _) =>
        {
            client.Projections.Add(failed);
            return Task.FromResult(new ResourceSnapshot<KnowledgeProjectionResource>(failed, "etag"));
        };
        await using var context = CreateContext(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/data-projections/" + source.Name + "#projections");
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));
        const string start = "[data-testid=knowledge-start-projection]";
        await rendered.Find(start).ClickAsync(new MouseEventArgs());
        var summary = rendered.Find(".contract-failure-summary").TextContent;
        Assert.Contains(missing, summary);
        Assert.Contains("input-1", summary);
        var issue = rendered.Find("[data-testid=knowledge-projection-provenance] .inline-warning").TextContent;
        Assert.Contains(empty, issue);
        Assert.Contains("optional", issue);
        Assert.Contains("knowledge_projection_acquisition_empty", issue);

        client.Projections.Clear();
        failed = failed with
        {
            ErrorCode = "knowledge_projection_acquisition_empty",
            ErrorMessage = "Data Source acquisition 'sample-02' exposes no publishable artifacts.",
            InputIssues = []
        };
        await rendered.Find(start).ClickAsync(new MouseEventArgs());
        summary = rendered.Find(".contract-failure-summary").TextContent;
        Assert.Contains(empty, summary);
        Assert.Contains("sample-02", summary);
        Assert.DoesNotContain(missing, summary);
        Assert.IsFalse(rendered.Find(start).HasAttribute("disabled"));
    }

    [TestMethod]
    [DataRow("en-US", "Check the linked Data Source", "refresh timed out", "concurrent acquisition refresh is unavailable")]
    [DataRow("fr-FR", "Vérifiez la source de données liée", "délai d’actualisation de l’acquisition a expiré", "acquisition en cours est indisponible")]
    public async Task ProjectionLocalizesAcquisitionRefreshWithoutReplacingProviderDetails(string language, string failure, string timeout, string unavailable)
    {
        using var culture = new TestCultureScope(language);
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source);
        const string code = "data_source_acquisition_manifest_invalid";
        const string detail = "Provider detail for sample-02.";
        var failed = (await client.StartProjectionAsync(source.Namespace, source.Name, new())).Value with
        {
            State = KnowledgeProjectionState.Failed,
            FailureStage = KnowledgeProjectionStage.Acquisition,
            ErrorCode = code,
            ErrorMessage = "The required acquisition refresh failed.",
            InputIssues =
            [
                new("input-1", "knowledge_refresh_timeout", "The acquisition refresh timed out."),
                new("input-2", "knowledge_refresh_unavailable", "The concurrent refresh is unavailable."),
                new("input-3", code, detail),
                new("input-4", "knowledge_refresh_failed", "The required acquisition refresh failed.")
            ]
        };
        client.Projections.Clear();
        client.ProjectionStarter = (_, _) =>
        {
            client.Projections.Add(failed);
            return Task.FromResult(new ResourceSnapshot<KnowledgeProjectionResource>(failed, "etag"));
        };
        await using var context = CreateContext(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/data-projections/" + source.Name + "#projections");
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));
        await rendered.Find("[data-testid=knowledge-start-projection]").ClickAsync(new MouseEventArgs());
        Assert.Contains(failure, rendered.Find(".contract-failure-summary").TextContent);
        var issues = rendered.FindAll("[data-testid=knowledge-projection-provenance] .inline-warning");
        Assert.HasCount(4, issues);
        Assert.Contains(timeout, issues[0].TextContent);
        Assert.Contains(unavailable, issues[1].TextContent);
        Assert.Contains(detail, issues[2].TextContent);
        Assert.Contains(code, issues[2].TextContent);
        Assert.Contains("input-3", issues[2].TextContent);
        Assert.Contains(failure, issues[3].TextContent);
        Assert.Contains("knowledge_refresh_failed", issues[3].TextContent);
        Assert.IsFalse(rendered.Find("[data-testid=knowledge-start-projection]").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task FailedProjectionStillRefreshesHistoryAndAllowsAnExplicitRetry()
    {
        using var culture = new TestCultureScope("en-US");
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source);
        var failed = (await client.StartProjectionAsync(source.Namespace, source.Name, new())).Value with
        { State = KnowledgeProjectionState.Failed, ErrorCode = "processor_failed", ErrorMessage = "Processing failed." };
        client.Projections.Clear();
        client.ProjectionStarter = (_, _) =>
        {
            client.Projections.Add(failed);
            throw new HttpRequestException("The projection request failed.");
        };
        await using var context = CreateContext(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/data-projections/" + source.Name + "#projections");
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));
        await rendered.Find("[data-testid='knowledge-start-projection']").ClickAsync(new MouseEventArgs());
        rendered.WaitForAssertion(() => Assert.AreEqual(1, rendered.FindAll("[data-testid='knowledge-projection-row']").Count));
        Assert.Contains("Processing failed.", rendered.Find(".contract-failure-summary").TextContent);
        Assert.DoesNotContain("The projection request failed.", rendered.Markup);
        Assert.IsFalse(rendered.Find("[data-testid='knowledge-start-projection']").HasAttribute("disabled"));
        Assert.AreEqual(0, rendered.FindAll("[data-testid='knowledge-projection-progress']").Count);
        Assert.AreEqual(2, client.ProjectionStarts);
    }

    [TestMethod]
    public async Task ExistingProjectionRecoversFromRefreshFailureAndUpdatesAfterCompletion()
    {
        using var culture = new TestCultureScope("en-US");
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source);
        var completed = (await client.StartProjectionAsync(source.Namespace, source.Name, new())).Value;
        client.Projections[0] = completed with { State = KnowledgeProjectionState.Running, CompletedAt = null };
        await using var context = CreateContext(client);
        var clock = new ProjectionClock();
        context.Services.AddSingleton<TimeProvider>(clock);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/data-projections/" + source.Name + "#projections");
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));
        Assert.IsNotNull(rendered.Find("[data-testid='knowledge-projection-progress']"));
        client.RejectProjectionRefresh = true;
        var reads = client.ProjectionReads;
        await rendered.InvokeAsync(clock.Tick);
        rendered.WaitForAssertion(() => Assert.IsTrue(client.ProjectionReads > reads));
        rendered.WaitForAssertion(() => Assert.Contains("refresh", rendered.Find(".resource-details-content").TextContent.ToLowerInvariant()));
        client.RejectProjectionRefresh = false;
        client.Projections[0] = completed;
        await rendered.InvokeAsync(clock.Tick);
        rendered.WaitForAssertion(() => Assert.AreEqual(0, rendered.FindAll("[data-testid='knowledge-projection-progress']").Count));
        Assert.IsFalse(rendered.Find("[data-testid='knowledge-start-projection']").HasAttribute("disabled"));
        Assert.AreEqual(1, client.ProjectionStarts);
    }

    [TestMethod]
    public async Task FailedProjectionResponseDoesNotDisplayACompletionMessage()
    {
        using var culture = new TestCultureScope("en-US");
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source);
        var failed = (await client.StartProjectionAsync(source.Namespace, source.Name, new())).Value with
        { State = KnowledgeProjectionState.Failed, ErrorMessage = "Anonymization failed." };
        client.Projections.Clear();
        client.ProjectionStarter = (_, _) => { client.Projections.Add(failed); return Task.FromResult(new ResourceSnapshot<KnowledgeProjectionResource>(failed, "etag")); };
        await using var context = CreateContext(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/data-projections/" + source.Name + "#projections");
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(value => value.Name, source.Name));
        await rendered.Find("[data-testid='knowledge-start-projection']").ClickAsync(new MouseEventArgs());
        Assert.Contains("Anonymization failed.", rendered.Markup);
        Assert.DoesNotContain("The projection completed", rendered.Markup);
        Assert.IsFalse(rendered.Find("[data-testid='knowledge-start-projection']").HasAttribute("disabled"));
    }

    private sealed class ProjectionClock : TimeProvider
    {
        private ProjectionTimer? timer;
        public bool TimerDisposed => timer?.Disposed == true;
        public void Tick() => timer?.Tick();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => timer = new(callback, state);
        private sealed class ProjectionTimer(TimerCallback callback, object? state) : ITimer
        {
            public bool Disposed { get; private set; }
            public void Tick() { if (!Disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
