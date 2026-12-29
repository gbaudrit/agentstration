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
