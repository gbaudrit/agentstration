using System.Net.Http.Json;

using static Agentstration.Management.Tests.BootstrapApplicationTestFixture;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task CancelledPlanKeepsEarlierTargetsAndDoesNotRunWorkspaceProfiles()
    {
        using var catalog = new PlanCatalog();
        await catalog.WriteAsync();
        var gate = new LoadTestGate { ResourceName = "plan-origin" };
        await using var factory = PlanFactory(catalog, gate);
        using var client = factory.CreateClient();
        var applications = FuturePlan();
        using var response = await client.PostAsJsonAsync("/api/bootstrap/profiles/preview", new BootstrapProfilePreviewRequest([], Applications: applications));
        response.EnsureSuccessStatusCode();
        var preview = (await response.Content.ReadFromJsonAsync<BootstrapCompositionPreview>())!;
        using var accepted = await client.PostAsJsonAsync("/api/bootstrap/applications", new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid(), Applications: applications));
        accepted.EnsureSuccessStatusCode();
        var application = (await accepted.Content.ReadFromJsonAsync<BootstrapApplicationResource>())!;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var cancelled = await client.PostAsync($"/api/bootstrap/applications/{application.Metadata.Name}/cancel", null);
            cancelled.EnsureSuccessStatusCode();
        }
        finally { gate.Release.TrySetResult(); }
        var done = await WaitForApplicationAsync(client, application.Metadata.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Cancelled, done.Definition.Status);
        Assert.IsTrue(done.Definition.Resources.Any(item => item.Profile == "instance"));
        Assert.IsFalse(done.Definition.Resources.Any(item => item.Profile == "workspace"));
    }

    [TestMethod]
    public async Task DeferredValidationFailureStopsThePlanAndPreservesItsEarlierResources()
    {
        using var catalog = new PlanCatalog();
        await catalog.WriteAsync();
        var file = System.IO.Path.Combine(catalog.Path, "workspace", "10.yaml");
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace("flowKind: workflow", "flowKind: unknown-kind", StringComparison.Ordinal));
        await using var factory = PlanFactory(catalog);
        using var client = factory.CreateClient();
        var applications = FuturePlan();
        using var response = await client.PostAsJsonAsync("/api/bootstrap/profiles/preview", new BootstrapProfilePreviewRequest([], Applications: applications));
        response.EnsureSuccessStatusCode();
        var preview = (await response.Content.ReadFromJsonAsync<BootstrapCompositionPreview>())!;
        Assert.IsTrue(preview.CanApply);
        Assert.IsTrue(preview.Applications.Single(item => item.Profile == "workspace").ValidationDeferred);
        using var accepted = await client.PostAsJsonAsync("/api/bootstrap/applications", new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid(), Applications: applications));
        accepted.EnsureSuccessStatusCode();
        var done = await WaitForApplicationAsync(client, (await accepted.Content.ReadFromJsonAsync<BootstrapApplicationResource>())!.Metadata.Name);
        Assert.AreEqual(BootstrapApplicationStatus.PartiallyApplied, done.Definition.Status);
        Assert.IsTrue(done.Definition.Resources.Any(item => item.Kind == "Tenant" && item.Disposition == BootstrapResourceDisposition.Create));
        Assert.IsTrue(done.Definition.Resources.Any(item => item.Kind == "Flow" && item.Disposition == BootstrapResourceDisposition.Failed));
        Assert.IsFalse(done.Definition.Resources.Any(item => item.Kind == "Entry"));
    }
}
