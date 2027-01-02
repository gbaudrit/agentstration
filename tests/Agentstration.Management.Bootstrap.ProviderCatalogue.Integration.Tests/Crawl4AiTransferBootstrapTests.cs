extern alias crawl4ai;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Artifacts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools;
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
    public async Task EnrolledCrawl4AiPublishesFlowsAndDataSourceProfileWithExactReceipts()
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
                services.AddHttpClient("agentstration-aep-tools").ConfigurePrimaryHttpMessageHandler(() => extension.Server.CreateHandler());
                services.AddHttpClient("agentstration-aep-mcp-tools").ConfigurePrimaryHttpMessageHandler(() => extension.Server.CreateHandler());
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
        await enrollment.AssignAsync(actor, installation, instance, default);
        var trusted = (await enrollment.ListAsync(actor, default)).Single(value => value.Definition.InstanceId == installation);
        Assert.AreEqual(AepEnrollmentState.Available, trusted.Definition.State, trusted.Definition.Outcome);
        Assert.AreEqual(AepEnrollmentProvisioningState.NotRequested, trusted.Definition.ProvisioningState);

        var planner = services.GetRequiredService<BootstrapProfileManagementService>();
        var catalogue = await planner.BrowseAepCatalogueAsync(new(null, extensionId, InstanceId: installation), actor.PrincipalId, default);
        var flows = services.GetRequiredService<FlowService>();
        var transfer = await PublishFlowAsync("crawl4ai-transfer", "1.0.0", new("crawl4ai-web-transfer-chunk"), []);
        var transferRoutes = transfer.Value.Graph!.Steps.OfType<ToolRouteFlowStepDefinition>().ToArray();
        CollectionAssert.AreEqual(new[] { "content.read", "staged-artifact.write" }, transferRoutes.Select(route => route.Capability).ToArray());
        CollectionAssert.AreEqual(new[] { "crawl4ai-web-acquisition", "staged-artifacts-builtin" }, transferRoutes.Select(route => route.ToolSet.ResourceId).ToArray());
        Assert.IsTrue(transferRoutes.All(route => route.ToolSet.ScopeRef == instance && route.ToolSet.Version == "1.0.0"));

        StoredFlowVersion? artifactWrite;
        using (contexts.PushSystem())
            artifactWrite = await flows.GetVersionExactAsync(instance, new("artifact-storage-filesystem-write-builtin"), "1.0.0", default);
        Assert.IsNotNull(artifactWrite);
        var acquisition = await PublishFlowAsync("crawl4ai-acquisition", "1.1.0", new("crawl4ai-web-acquisition"), [transfer, artifactWrite]);
        var graph = acquisition.Value.Graph!;
        var repeat = graph.Steps.OfType<RepeatFlowStepDefinition>().Single();
        Assert.AreEqual(1000, repeat.MaximumIterations);
        var persist = graph.Steps.OfType<FlowCallStepDefinition>().Single();
        Assert.AreEqual(transfer.Value.FlowId.Value, repeat.Flow.ResourceId);
        Assert.AreEqual(artifactWrite.Value.FlowId.Value, persist.Flow.ResourceId);
        Assert.IsTrue(new[] { repeat.Flow, persist.Flow }.All(reference => reference.ScopeRef == instance
            && reference.Namespace == ResourceNamespace.Default && reference.VersionStrategy == FlowCallVersionStrategy.Exact && reference.Version == "1.0.0"));
        var acquisitionRoutes = graph.Steps.OfType<ToolRouteFlowStepDefinition>().ToArray();
        CollectionAssert.AreEqual(new[] { "web.crawl", "staged-artifact.create", "staged-artifact.seal", "content.delete" },
            acquisitionRoutes.Select(route => route.Capability).ToArray());
        Assert.IsTrue(acquisitionRoutes.All(route => route.ToolSet.ScopeRef == instance && route.ToolSet.Version == "1.0.0"));

        var toolManagement = services.GetRequiredService<ToolManagementService>();
        var nativeProfiles = services.GetRequiredService<DataSourceProfileService>();
        var providerName = trusted.Definition.RegistrationName!;
        const string profileName = "crawl4ai-web";
        var bindings = new (string Name, string Capability)[]
        {
            ("crawl", "web.crawl"), ("read", "content.read"), ("delete", "content.delete")
        };
        var ns = ResourceNamespace.Default;
        var providerAddress = new ScopedResourceAddress(instance, ns, ToolResourceKinds.ToolProvider, providerName);
        var profileAddress = new ScopedResourceAddress(instance, ns, DataSourceResourceKinds.DataSourceProfile, profileName);
        Dictionary<string, ScopedResourceAddress> toolAddresses = new(StringComparer.Ordinal);
        Dictionary<ScopedResourceAddress, BootstrapCompositionDependencyRevision> dependencies = new()
        {
            [new(instance, ns, FlowResourceKinds.Flow, acquisition.Value.FlowId.Value)] =
                new(acquisition.Value.ResourceUid!.Value, null, acquisition.ETag, acquisition.Value.Version)
        };
        var installationPin = catalogue.Profiles.First(value => value.Enrolled is not null).Enrolled!.Catalogue.Installation;
        Assert.AreEqual(installation, installationPin.InstanceId);
        Assert.IsNull(await toolManagement.GetProviderExactAsync(instance, providerName, ns, default));
        Assert.IsFalse((await toolManagement.ListToolsAsync(default)).Any(item => item.Value.Definition.Provider?.Name == providerName));
        foreach (var binding in bindings)
        {
            var contribution = "crawl4ai." + binding.Capability;
            var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 2)
            {
                MaterializeAepTool = new(installationPin, contribution) { EnableOnCreate = true }
            };
            var toolPreview = await planner.PreviewAsync(new([]) { DeclarativePlanOptions = options }, actor.PrincipalId, default);
            Assert.IsTrue(toolPreview.CanApply);
            var toolAction = toolPreview.DeclarativePlan!.Actions.Single(action => action.Resource?.Kind == ToolResourceKinds.Tool);
            Assert.AreEqual(BootstrapDeclarativeActionKind.Create, toolAction.Kind);
            Assert.Contains("aep-tool-enable-on-create", toolAction.Reasons);
            var toolAddress = new ScopedResourceAddress(instance, toolAction.Resource!.Value.Namespace, ToolResourceKinds.Tool,
                toolAction.Resource.Value.Name);
            Assert.IsNull(await toolManagement.GetToolExactAsync(instance, toolAddress.Name, ns, default));

            var createTool = new ApplyBootstrapProfilesRequest([], toolPreview.Digest, RequestId: Guid.NewGuid())
            {
                DeclarativePlanOptions = options
            };
            var application = await planner.StartAsync(createTool, actor.PrincipalId, default);
            var completed = await WaitForApplicationAsync(http, application.Name);
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, completed.Definition.Status, completed.Definition.Error);
            var activated = await toolManagement.GetToolExactAsync(instance, toolAddress.Name, ns, default);
            Assert.IsNotNull(activated);
            Assert.IsTrue(activated.Value.Definition.Enabled);
            Assert.AreEqual(contribution, activated.Value.Definition.ExternalId);
            var toolRevision = new BootstrapCompositionDependencyRevision(activated.Value.Uid, activated.Value.Generation, activated.ETag, null);
            Assert.AreEqual(toolRevision, completed.Definition.DeclarativeExecution!.Steps.Single(step => step.Id == toolAction.Id).Receipt?.Revision);
            toolAddresses.Add(binding.Name, toolAddress);
            dependencies.Add(toolAddress, toolRevision);
        }
        var provider = await toolManagement.GetProviderExactAsync(instance, providerName, ns, default);
        Assert.IsNotNull(provider);
        dependencies.Add(providerAddress, new(provider.Value.Uid, provider.Value.Generation, provider.ETag, null));

        var toolSetUnit = catalogue.Units.Single(value => value.Aep?.Version == "1.3.0");
        var toolSetBindings = toolAddresses.Select(pair => Select(pair.Key, pair.Value)).ToArray();
        var toolSetSelection = new BootstrapProfileSelection([])
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance, [], [toolSetUnit], [new(toolSetUnit, toolSetBindings)]),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1)
        };
        var toolSetPreview = await planner.PreviewAsync(toolSetSelection, actor.PrincipalId, default);
        Assert.IsTrue(toolSetPreview.CanApply, string.Join(", ", toolSetPreview.DeclarativePlan?.Issues.Select(issue => issue.Code) ?? []));
        var toolSetApplication = await planner.StartAsync(new ApplyBootstrapProfilesRequest([], toolSetPreview.Digest, RequestId: Guid.NewGuid())
        {
            Composition = toolSetSelection.Composition,
            DeclarativePlanOptions = toolSetSelection.DeclarativePlanOptions
        }, actor.PrincipalId, default);
        var toolSetDone = await WaitForApplicationAsync(http, toolSetApplication.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, toolSetDone.Definition.Status, toolSetDone.Definition.Error);
        var toolSetVersion = await services.GetRequiredService<ToolSetService>()
            .GetVersionExactAsync(instance, ns, "crawl4ai-web-acquisition", "1.0.0", default);
        Assert.IsNotNull(toolSetVersion);
        CollectionAssert.AreEquivalent(toolAddresses.Values.Select(address => dependencies[address].Uid).ToArray(),
            toolSetVersion.Value.Members.Select(member => member.ToolUid).ToArray());

        var unit = catalogue.Units.Single(value => value.Aep?.Version == "1.2.0");
        Assert.AreEqual(installation, unit.Aep!.Installation.InstanceId);
        ResourceManifestBindingSelection[] selections = [.. toolAddresses.Select(pair => Select(pair.Key, pair.Value)), Select("provider", providerAddress)];
        var profileSelection = new BootstrapProfileSelection([])
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance, [], [unit], [new(unit, selections)]),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1)
        };
        var preview = await planner.PreviewAsync(profileSelection, actor.PrincipalId, default);
        Assert.IsTrue(preview.CanApply, string.Join(", ", preview.DeclarativePlan?.Issues.Select(issue => issue.Code) ?? []));
        var profilePlan = preview.DeclarativePlan!;
        var createProfile = profilePlan.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Create);
        Assert.AreEqual(profileAddress, createProfile.Manifest?.Target);
        Assert.AreEqual(unit, createProfile.Manifest?.Catalog);
        var borrowedProfiles = profilePlan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Retain).ToArray();
        Assert.HasCount(dependencies.Count + 1, profilePlan.Actions);
        CollectionAssert.AreEquivalent(borrowedProfiles.Select(action => action.Id).ToArray(), createProfile.DependsOn.Distinct().ToArray());
        foreach (var borrowed in borrowedProfiles)
        {
            var address = new ScopedResourceAddress(borrowed.Owner!.Value, borrowed.Resource!.Value.Namespace,
                borrowed.Resource.Value.Kind, borrowed.Resource.Value.Name);
            var observedRevision = borrowed.ExpectedRevision;
            var expectedRevision = dependencies[address];
            Assert.AreEqual(expectedRevision, observedRevision);
        }
        Assert.IsNull(await nativeProfiles.GetAsync(ns, profileName, instance, default));
        var profileRequest = new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid())
        {
            Composition = profileSelection.Composition,
            DeclarativePlanOptions = profileSelection.DeclarativePlanOptions
        };
        var profileApplication = await planner.StartAsync(profileRequest, actor.PrincipalId, default);
        var profileDone = await WaitForApplicationAsync(http, profileApplication.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, profileDone.Definition.Status, profileDone.Definition.Error);
        var profileExecution = profileDone.Definition.DeclarativeExecution!;
        Assert.AreEqual(preview.Digest, profileExecution.ApprovedPlan.Fingerprint);
        var profileStep = profileExecution.Steps.Single(step => step.Id == createProfile.Id);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, profileStep.State, profileStep.Code);
        Assert.AreEqual(profileAddress, profileStep.Receipt?.Address);
        foreach (var borrowed in borrowedProfiles)
        {
            var retained = profileExecution.Steps.Single(step => step.Id == borrowed.Id);
            Assert.AreEqual(BootstrapDeclarativeStepState.Retained, retained.State, retained.Code);
            Assert.AreEqual(borrowed.ExpectedRevision, retained.Receipt?.Revision);
        }

        var storedProfile = await nativeProfiles.GetAsync(ns, profileName, instance, default);
        Assert.IsNotNull(storedProfile);
        Assert.AreEqual(storedProfile.Value.Uid, profileStep.Receipt?.Revision?.Uid);
        Assert.AreEqual(storedProfile.ETag, profileStep.Receipt?.Revision?.ETag);
        Assert.AreEqual("1.0.0", storedProfile.Value.ActiveVersion);
        var revision = await nativeProfiles.GetRevisionAsync(ns, profileName, "1.0.0", instance, default);
        Assert.IsNotNull(revision);
        var publication = profileStep.Receipt?.DataSourceProfilePublication;
        Assert.IsNotNull(publication);
        Assert.AreEqual(new ScopedResourceAddress(instance, ns, DataSourceResourceKinds.DataSourceProfileRevision, revision.Value.Name), publication.Address);
        Assert.AreEqual(new BootstrapCompositionDependencyRevision(revision.Value.Uid, revision.Value.Generation, revision.ETag, "1.0.0"), publication.Revision);
        Assert.AreEqual(instance, revision.Value.AcquisitionFlow.ScopeRef);
        Assert.AreEqual(acquisition.Value.FlowId.Value, revision.Value.AcquisitionFlow.Name);
        Assert.AreEqual(acquisition.Value.Version, revision.Value.AcquisitionFlow.Version);
        Assert.IsFalse(revision.Value.AcquisitionFlow.UsesActiveVersion);
        CollectionAssert.AreEquivalent(bindings.Select(binding => "crawl4ai." + binding.Capability).ToArray(),
            revision.Value.ToolBindings.Select(binding => binding.ExternalToolId).ToArray());
        foreach (var binding in revision.Value.ToolBindings)
        {
            Assert.AreEqual(dependencies[toolAddresses[binding.BindingName]].Uid, binding.ToolUid);
            Assert.AreEqual(dependencies[providerAddress].Uid, binding.ProviderUid);
        }
        var replay = await planner.StartAsync(profileRequest, actor.PrincipalId, default);
        Assert.AreEqual(profileDone.Uid, replay.Uid);
        Assert.AreEqual(profileDone.ETag, replay.ETag);

        var retainedPreview = await planner.PreviewAsync(profileSelection, actor.PrincipalId, default);
        Assert.IsTrue(retainedPreview.CanApply);
        Assert.AreEqual(BootstrapDeclarativeActionKind.Retain,
            retainedPreview.DeclarativePlan!.Actions.Single(action => action.Manifest?.Target == profileAddress).Kind);
        var edited = await nativeProfiles.PutAsync(ns, profileName, instance,
            storedProfile.Value.Definition with { Description = "Operator-edited draft" }, storedProfile.ETag, default);
        var conflict = await planner.PreviewAsync(profileSelection, actor.PrincipalId, default);
        Assert.IsFalse(conflict.CanApply);
        Assert.IsTrue(conflict.DeclarativePlan!.Issues.Any(issue => issue.Code == "bootstrap_plan_native_resource_unresolved"));
        Assert.AreEqual(edited.ETag, (await nativeProfiles.GetAsync(ns, profileName, instance, default))?.ETag);

        var workspace = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var workspaceInstallation = announcement with
        {
            InstanceId = Guid.NewGuid(),
            Endpoint = new Uri("https://crawl4ai-workspace.example.test")
        };
        timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _ = await enrollment.AnnounceAsync(workspaceInstallation,
            new(timestamp, AepEnrollmentProofs.Sign(workspaceInstallation, timestamp, key)), default);
        using (contexts.Push(actor))
            await enrollment.AssignEnrollmentOnlyAsync(actor, workspaceInstallation.InstanceId, workspace, default);

        var artifact = await flows.GetExactAsync(instance, new(ArtifactPlatformResourceProvisioner.StorageWriteFlowName), default);
        Assert.IsNotNull(artifact);
        await services.GetRequiredService<IResourceAccessPolicyService>().PutAsync(
            new(new(artifact.Value.Uid, instance, ns, FlowResourceKinds.Flow),
                [new(workspace, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);

        using var workspaceCaller = contexts.Push(actor);
        var startup = await services.GetRequiredService<BootstrapProfileCatalog>().LoadFromRootAsync(
            Path.Combine(AppContext.BaseDirectory, "NativeStartup"), "agentstration-documentation", default);
        var target = new BootstrapApplicationTarget(actor.TenantId, actor.WorkspaceId);
        await planner.ApplyStartupAepAsync(startup.StartupAep.Single(), workspace, target, actor.PrincipalId, default);
        var workspaceProfile = await nativeProfiles.GetAsync(ns, profileName, workspace, default);
        Assert.IsNotNull(workspaceProfile);
        var source = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            Metadata = new() { Name = "documentation-example" },
            ScopeRef = workspace,
            Definition = new()
            {
                DisplayName = "Documentation example",
                Profile = new(profileName),
                Enabled = true,
                Configuration = JsonSerializer.SerializeToElement(new { url = "https://example.test/", maximumDepth = 1, maximumPages = 2 })
            }
        }, default);
        Assert.AreEqual(workspaceProfile.Value.Uid, source.Value.ProfileUid);
        await planner.ApplyStartupAepAsync(startup.StartupAep.Single(), workspace, target, actor.PrincipalId, default);
        Assert.AreEqual(workspaceProfile.ETag, (await nativeProfiles.GetAsync(ns, profileName, workspace, default))?.ETag);

        static ResourceManifestBindingSelection Select(string name, ScopedResourceAddress address) =>
            new(name, new(Reference: new(address.ScopeRef, address.Namespace, address.Kind, address.Name)));

        async Task<StoredFlowVersion> PublishFlowAsync(string profileName, string releaseVersion, FlowId flowId, StoredFlowVersion[] prerequisites)
        {
            var choice = catalogue.Profiles.Single(value => value.Enrolled?.Name == profileName && value.Enrolled.Catalogue.Version == releaseVersion);
            var pin = choice.Enrolled!;
            Assert.AreEqual(installation, pin.Catalogue.Installation.InstanceId);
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
            var plan = preview.DeclarativePlan!;
            var create = plan.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Create);
            var address = new ScopedResourceAddress(instance, ResourceNamespace.Default, FlowResourceKinds.Flow, flowId.Value);
            Assert.AreEqual(address, create.Manifest?.Target);
            var retained = plan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Retain).ToArray();
            Assert.HasCount(prerequisites.Length + 1, plan.Actions);
            CollectionAssert.AreEquivalent(prerequisites.Select(value => value.Value.FlowId.Value).ToArray(), retained.Select(action => action.Resource?.Name).ToArray());
            CollectionAssert.AreEquivalent(retained.Select(action => action.Id).ToArray(), create.DependsOn.ToArray());
            foreach (var prerequisite in prerequisites)
            {
                var borrowed = retained.Single(action => action.Resource?.Name == prerequisite.Value.FlowId.Value);
                Assert.AreEqual(instance, borrowed.Owner);
                Assert.AreEqual(FlowResourceKinds.Flow, borrowed.Resource?.Kind);
                Assert.AreEqual(ResourceNamespace.Default, borrowed.Resource?.Namespace);
                Assert.IsNull(borrowed.Manifest);
                var observedRevision = borrowed.ExpectedRevision;
                var expectedRevision = new BootstrapCompositionDependencyRevision(prerequisite.Value.ResourceUid!.Value, null, prerequisite.ETag, prerequisite.Value.Version);
                Assert.AreEqual(expectedRevision, observedRevision);
            }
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
            var step = execution.Steps.Single(value => value.Id == create.Id);
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State, step.Code);
            Assert.AreEqual(address, step.Receipt?.Address);
            foreach (var dependency in retained)
            {
                var retainedStep = execution.Steps.Single(value => value.Id == dependency.Id);
                Assert.AreEqual(BootstrapDeclarativeStepState.Retained, retainedStep.State, retainedStep.Code);
                Assert.AreEqual(new ScopedResourceAddress(instance, ResourceNamespace.Default, FlowResourceKinds.Flow, dependency.Resource!.Value.Name),
                    retainedStep.Receipt?.Address);
                Assert.AreEqual(dependency.ExpectedRevision, retainedStep.Receipt?.Revision);
            }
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
                var published = (await flows.ListVersionsExactAsync(instance, flowId, default)).Single();
                Assert.AreEqual("1.0.0", published.Value.Version);
                return published;
            }
        }
    }

    private sealed class Crawl4AiTestMasterKeyProvider : IMasterKeyProvider
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public ValueTask<byte[]> GetKeyAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(key.ToArray());
    }
}
