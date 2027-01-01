extern alias crawl4ai;
using System.Security.Cryptography;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using static Agentstration.Management.Tests.BootstrapApplicationTestFixture;
using Crawl4AiProgram = crawl4ai::Program;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task EnrolledCrawl4AiPublishesTheApprovedTransferFlowWithAnExactReceipt()
    {
        using var directory = new TemporaryDirectory();
        var keyFile = Path.Combine(directory.Path, "shared-key");
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        await File.WriteAllTextAsync(keyFile, key);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        await using var extension = new WebApplicationFactory<Crawl4AiProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Aep:EnrollmentMode", "SharedKeyFile");
            builder.UseSetting("Aep:SharedKeyFile:Path", keyFile);
            builder.UseSetting("Crawl4AI:AllowedDomains:0", "example.test");
            builder.UseSetting("Crawl4AI:ContentDirectory", Path.Combine(directory.Path, "content"));
        });
        const string extensionId = "Agentstration.Extensions.Crawl4AI";
        await using var core = LoadTestFactory(catalogPath: directory.Path).WithWebHostBuilder(builder =>
        {
            builder.UseSetting($"Agentstration:Extensions:{extensionId}:EnrollmentMode", "SharedKeyFile");
            builder.UseSetting($"Agentstration:Extensions:{extensionId}:SharedKeyFile:Path", keyFile);
            builder.UseSetting("Agentstration:Extensions:DiscoverOnStartup", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMasterKeyProvider>();
                services.AddSingleton<IMasterKeyProvider, Crawl4AiTestMasterKeyProvider>();
                services.AddHttpClient("agentstration-aep").ConfigurePrimaryHttpMessageHandler(() => extension.Server.CreateHandler());
                services.AddHttpClient("agentstration-aep-catalogue").ConfigurePrimaryHttpMessageHandler(() => extension.Server.CreateHandler());
            });
        });
        using var http = core.CreateClient();
        var actor = await core.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        await using var scope = core.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var contexts = services.GetRequiredService<IRequestContextScopeFactory>();
        using var caller = contexts.PushInstance(actor);
        var enrollment = services.GetRequiredService<AepEnrollmentService>();
        var installation = Guid.NewGuid();
        var announcement = new AepEnrollmentAnnouncement(installation, new(extensionId, "Crawl4AI", "0.1.0", null),
            new Uri("https://crawl4ai.example.test"), null, AepEnrollmentMethod.SharedKeyFile);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _ = await enrollment.AnnounceAsync(announcement, new(timestamp, AepEnrollmentProofs.Sign(announcement, timestamp, key)), default);
        var instance = ResourceScopeRef.Instance;
        await enrollment.AssignEnrollmentOnlyAsync(actor, installation, instance, default);
        var trusted = (await enrollment.ListAsync(actor, default)).Single(value => value.Definition.InstanceId == installation);
        Assert.AreEqual(AepEnrollmentState.Available, trusted.Definition.State, trusted.Definition.Outcome);
        Assert.AreEqual(AepEnrollmentProvisioningState.NotRequested, trusted.Definition.ProvisioningState);

        var planner = services.GetRequiredService<BootstrapProfileManagementService>();
        var catalogue = await planner.BrowseAepCatalogueAsync(new(null, extensionId, InstanceId: installation), actor.PrincipalId, default);
        var choice = catalogue.Profiles.Single();
        var pin = choice.Enrolled;
        Assert.IsNotNull(pin);
        Assert.AreEqual(installation, pin.Catalogue.Installation.InstanceId);
        Assert.AreEqual("crawl4ai-transfer", pin.Name);
        var summary = await planner.GetAepProfileAsync(choice, actor.PrincipalId, default);
        Assert.AreEqual(BootstrapProfileScope.Instance, summary.Scope);
        Assert.AreEqual(1, summary.ResourceCount);

        var selection = new BootstrapProfileSelection([])
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance,
                [new(pin.Version, summary.Digest) { Aep = pin }], []),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1)
        };
        var preview = await planner.PreviewAsync(selection, actor.PrincipalId, default);
        Assert.IsTrue(preview.CanApply, string.Join(", ", preview.DeclarativePlan?.Issues.Select(issue => issue.Code) ?? []));
        var action = preview.DeclarativePlan!.Actions.Single();
        Assert.AreEqual(BootstrapDeclarativeActionKind.Create, action.Kind);
        var flowId = new FlowId("crawl4ai-web-transfer-chunk");
        var address = new ScopedResourceAddress(instance, ResourceNamespace.Default, FlowResourceKinds.Flow, flowId.Value);
        Assert.AreEqual(address, action.Manifest?.Target);
        var flows = services.GetRequiredService<FlowService>();
        using (contexts.PushSystem())
            Assert.IsNull(await flows.GetExactAsync(instance, flowId, default));

        var request = new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid())
        {
            Composition = selection.Composition,
            DeclarativePlanOptions = selection.DeclarativePlanOptions
        };
        var application = await planner.StartAsync(request, actor.PrincipalId, default);
        var done = await WaitForApplicationAsync(http, application.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, done.Definition.Status, done.Definition.Error);
        var execution = done.Definition.DeclarativeExecution;
        Assert.IsNotNull(execution);
        Assert.AreEqual(preview.Digest, execution.ApprovedPlan.Fingerprint);
        Assert.AreEqual(pin, execution.ApprovedPlan.Profiles.Single().Aep!.Pin);
        var step = execution.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State, step.Code);
        Assert.AreEqual(address, step.Receipt?.Address);
        var replay = await planner.StartAsync(request, actor.PrincipalId, default);
        Assert.AreEqual(done.Uid, replay.Uid);
        Assert.AreEqual(done.ETag, replay.ETag);

        using (contexts.PushSystem())
        {
            var flow = await flows.GetExactAsync(instance, flowId, default);
            Assert.IsNotNull(flow);
            Assert.AreEqual(flow.Value.Uid, step.Receipt?.Revision?.Uid);
            Assert.AreEqual(flow.ETag, step.Receipt?.Revision?.ETag);
            Assert.AreEqual("1.0.0", flow.Value.ActiveVersion);
            var published = (await flows.ListVersionsExactAsync(instance, flowId, default)).Single().Value;
            Assert.AreEqual("1.0.0", published.Version);
            var routes = published.Graph!.Steps.OfType<ToolRouteFlowStepDefinition>().ToArray();
            CollectionAssert.AreEqual(new[] { "content.read", "staged-artifact.write" }, routes.Select(route => route.Capability).ToArray());
            CollectionAssert.AreEqual(new[] { "crawl4ai-web-acquisition", "staged-artifacts-builtin" }, routes.Select(route => route.ToolSet.ResourceId).ToArray());
            Assert.IsTrue(routes.All(route => route.ToolSet.ScopeRef == instance && route.ToolSet.Version == "1.0.0"));
            Assert.IsNull(await flows.GetExactAsync(instance, new("crawl4ai-web-acquisition"), default));
        }
    }

    private sealed class Crawl4AiTestMasterKeyProvider : IMasterKeyProvider
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public ValueTask<byte[]> GetKeyAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(key.ToArray());
    }
}
