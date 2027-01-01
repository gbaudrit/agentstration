using System.Net;
using System.Net.Http.Json;
using Agentstration.Runtime.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Runtime.Tests;

[TestClass]
public sealed class ReferencePolicyApiTests
{
    private const string Path = "/api/runtime/reference-policies";
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task WritesAreScopedAndConditionalAndSimulationDoesNotMutateTheCatalog()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        var ct = TestContext.CancellationToken;
        using var client = factory.CreateClient();
        var original = await client.GetFromJsonAsync<ReferencePolicySnapshot>(Path, ct);
        Assert.IsNotNull(original);
        Assert.IsTrue(original.IssuanceEnabled);
        Assert.IsTrue(original.Rules.Single(r => r.Rule.Id == "builtin.url").Activation.Enabled);
        var candidate = original.Local with { Rules = [new("crm-client", "Client IDs", @"\bCLI-\d{10}\b")] };
        var change = new ReferencePolicyChange(original.Scope, original.Revision, candidate);
        using var rejected = await client.PutAsJsonAsync(Path, change with { Scope = ResourceScopeRef.Workspace(Guid.NewGuid()) }, ct);
        Assert.AreEqual(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var update = await client.PutAsJsonAsync(Path, change, ct);
        update.EnsureSuccessStatusCode();
        var saved = await update.Content.ReadFromJsonAsync<ReferencePolicySnapshot>(ct);
        Assert.IsNotNull(saved);
        Assert.AreNotEqual(original.Revision, saved.Revision);
        using var stale = await client.PutAsJsonAsync(Path, change, ct);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var sample = new ReferenceSimulationRequest(original.Scope, "CLI-1234567890", ReferenceOrigin.UserMessages);
        using var simulation = await client.PostAsJsonAsync(Path + "/simulate", sample, ct);
        simulation.EnsureSuccessStatusCode();
        Assert.IsTrue(simulation.Headers.CacheControl?.NoStore == true);
        var report = await simulation.Content.ReadFromJsonAsync<ReferenceSimulationResult>(ct);
        Assert.AreEqual("[[v:1]]", report?.Output);
        Assert.AreEqual(saved.Revision, (await client.GetFromJsonAsync<ReferencePolicySnapshot>(Path, ct))!.Revision);
        using var forbidden = await client.PostAsJsonAsync(Path + "/simulate", sample with { Scope = ResourceScopeRef.Workspace(Guid.NewGuid()) }, ct);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var invalid = await client.PostAsJsonAsync(Path + "/simulate", sample with { Json = true }, ct);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.DoesNotContain(sample.Input, await invalid.Content.ReadAsStringAsync(ct));
    }

    [TestMethod]
    public async Task InstanceOverridesChangeTheHttpSimulationLimitWithoutRestart()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
            builder.UseSetting($"{ReferenceProcessingOptions.SectionName}:Limits:MaximumInputLength", "65536");
        });
        factory.UseKestrel(0);
        var ct = TestContext.CancellationToken;
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agentstration-Context", ResourceScopeRef.Instance.Value);
        var snapshot = await client.GetFromJsonAsync<ReferencePolicySnapshot>(Path, ct);
        Assert.IsNotNull(snapshot);
        Assert.AreEqual(ResourceScopeRef.Instance, snapshot.Scope);
        Assert.AreEqual(65536, snapshot.Limits.MaximumInputLength);
        var body = new string('é', 138_000);
        var sample = new ReferenceSimulationRequest(snapshot.Scope,
            $"<item><link>https://example.test/</link><description>{body}</description></item>", ReferenceOrigin.ToolResults);

        using var tooLarge = await client.PostAsJsonAsync(Path + "/simulate", sample, ct);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        var overrides = new Dictionary<ReferenceProcessingLimit, int> { [ReferenceProcessingLimit.MaximumInputLength] = 200000 };
        using var update = await client.PutAsJsonAsync(Path, new ReferencePolicyChange(snapshot.Scope, snapshot.Revision,
            snapshot.Local with { LimitOverrides = overrides }), ct);
        update.EnsureSuccessStatusCode();
        var saved = await update.Content.ReadFromJsonAsync<ReferencePolicySnapshot>(ct);
        Assert.IsNotNull(saved);
        Assert.AreEqual(200000, saved.Limits.MaximumInputLength);
        Assert.AreEqual(65536, saved.DeploymentLimits.MaximumInputLength);

        using var response = await client.PostAsJsonAsync(Path + "/simulate", sample, ct);
        response.EnsureSuccessStatusCode();
        var report = await response.Content.ReadFromJsonAsync<ReferenceSimulationResult>(ct);
        Assert.IsNotNull(report);
        Assert.HasCount(1, report.Matches);
        Assert.AreEqual($"<item><link>[[v:1]]</link><description>{body}</description></item>", report.Output);

        using var workspace = factory.CreateClient();
        var inherited = await workspace.GetFromJsonAsync<ReferencePolicySnapshot>(Path, ct);
        Assert.IsNotNull(inherited);
        Assert.AreEqual(200000, inherited.Limits.MaximumInputLength);
        using var denied = await workspace.PutAsJsonAsync(Path, new ReferencePolicyChange(inherited.Scope, inherited.Revision,
            inherited.Local with { LimitOverrides = overrides }), ct);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        using var reset = await client.PutAsJsonAsync(Path, new ReferencePolicyChange(saved.Scope, saved.Revision, snapshot.Local), ct);
        reset.EnsureSuccessStatusCode();
        using var exceedsResetLimit = await client.PostAsJsonAsync(Path + "/simulate", sample, ct);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, exceedsResetLimit.StatusCode);
    }

    [TestMethod]
    public async Task ExecutionOptionsIdentifyPoliciesThatCannotBeDisabled()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        var ct = TestContext.CancellationToken;
        using var client = factory.CreateClient();
        var original = await client.GetFromJsonAsync<ReferencePolicySnapshot>(Path, ct);
        Assert.IsNotNull(original);
        var modified = original.Local with { Policies = [new("builtin.url", true)] };
        using var saved = await client.PutAsJsonAsync(Path, new ReferencePolicyChange(original.Scope, original.Revision, modified), ct);
        saved.EnsureSuccessStatusCode();

        var catalog = await client.GetFromJsonAsync<ModelInputOverrideCatalog>(Path + "/execution-options", ct);
        Assert.IsNotNull(catalog);
        Assert.AreEqual(original.Scope, catalog.Scope);
        Assert.IsTrue(catalog.Options.Single(option => option.Id == "references").Required);
        Assert.IsTrue(catalog.Options.Single(option => option.Id == "builtin.url").Required);
        Assert.IsFalse(catalog.Options.Single(option => option.Id == "builtin.uuid").Required);
    }

    [TestMethod]
    public async Task LiveInstanceSwitchInvalidatesAReviewedChildRevisionWithoutLosingLocalChoices()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        var ct = TestContext.CancellationToken;
        using var client = factory.CreateClient();
        var child = await client.GetFromJsonAsync<ReferencePolicySnapshot>(Path, ct);
        Assert.IsNotNull(child);
        var service = factory.Services.GetRequiredService<IRuntimeReferencePolicies>();
        var root = await service.ReadAsync(ResourceScopeRef.Instance, ct);
        var suspended = await service.WriteAsync(root.Scope, root.Revision, root.Local with { IssuanceEnabled = false }, ct);
        var next = await service.ReadAsync(child.Scope, ct);
        Assert.IsFalse(next.IssuanceEnabled);
        Assert.IsTrue(child.IssuanceEnabled);
        Assert.AreNotEqual(child.Revision, next.Revision);
        await Assert.ThrowsExactlyAsync<ReferencePolicyException>(() =>
            service.WriteAsync(child.Scope, child.Revision, child.Local, ct));
        _ = await service.WriteAsync(root.Scope, suspended.Revision, root.Local, ct);
        Assert.IsTrue((await service.ReadAsync(child.Scope, ct)).IssuanceEnabled);
    }
}
