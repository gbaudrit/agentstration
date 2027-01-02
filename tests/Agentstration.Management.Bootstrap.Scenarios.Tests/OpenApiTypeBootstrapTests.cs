extern alias openapi;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Artifacts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.Tools;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using static Agentstration.Management.Tests.BootstrapApplicationTestFixture;
using OpenApiProgram = openapi::Program;
using OpenApiConnectedService = openapi::Agentstration.Extensions.OpenApi.OpenApiConnectedService;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    [DataRow(false, false, BootstrapProfileScope.Instance)]
    [DataRow(false, true, BootstrapProfileScope.Instance)]
    [DataRow(true, true, BootstrapProfileScope.Instance)]
    [DataRow(false, false, BootstrapProfileScope.Tenant)]
    [DataRow(false, false, BootstrapProfileScope.Workspace)]
    public async Task OpenApiCatalogueCreatesOrRetainsExactConnectedServiceTypes(bool upgrade, bool assignLegacyEndpoint,
        BootstrapProfileScope targetScope)
    {
        using var directory = new TemporaryDirectory();
        var keyFile = Path.Combine(directory.Path, "shared-key");
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        await File.WriteAllTextAsync(keyFile, key);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        const string extensionId = "Agentstration.Extensions.OpenApi";
        await using var extension = new WebApplicationFactory<OpenApiProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Aep:EnrollmentMode", "SharedKeyFile");
            builder.UseSetting("Aep:SharedKeyFile:Path", keyFile);
            builder.UseSetting("OpenApi:AllowedDomains:0", "example.test");
            if (upgrade)
                builder.ConfigureServices(services => services.PostConfigure<AepExtensionOptions>(options =>
                {
                    options.Capabilities.Remove(AepDeclarativeCatalogueProtocol.ConnectedServiceTypesCapability);
                    options.Capabilities.Remove(AepDeclarativeCatalogueProtocol.DataSourceProfilesCapability);
                    options.DataSourceProfileBundles.Add(openapi::Agentstration.Extensions.OpenApi.OpenApiDataSourceProfileBundle.Create());
                    options.DataSourceProfileBundles.Add(new("openapi-connected-services", "OpenAPI Connected Service operations", "1.0.0",
                        [OpenApiConnectedService.Flow, OpenApiConnectedService.AcquisitionFlow], RequiredTools: []));
                }));
        });
        await using var core = LoadTestFactory(catalogPath: directory.Path).WithWebHostBuilder(builder =>
        {
            builder.UseSetting($"Agentstration:Extensions:{extensionId}:EnrollmentMode", "SharedKeyFile");
            builder.UseSetting($"Agentstration:Extensions:{extensionId}:SharedKeyFile:Path", keyFile);
            builder.UseSetting("Agentstration:Extensions:DiscoverOnStartup", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMasterKeyProvider>();
                services.AddSingleton<IMasterKeyProvider, Crawl4AiTestMasterKeyProvider>();
                if (upgrade)
                {
                    services.AddScoped<AepDataSourceProfileBundleInstaller>();
                    services.AddSingleton<IAepEnrollmentResourceProvisioner, AepEnrollmentToolProvisioner>();
                    services.AddSingleton<IAepEnrollmentResourceProvisioner, AepEnrollmentBundleProvisioner>();
                    services.AddSingleton<IAepEnrollmentResourceProvisioner, AepEnrollmentConnectedServiceOperationTypeProvisioner>();
                    services.AddSingleton<IAepEnrollmentResourceProvisioner, AepEnrollmentConnectedServiceTypeProvisioner>();
                }
                foreach (var client in new[] { "agentstration-aep", "agentstration-aep-catalogue", "agentstration-aep-tools", "agentstration-aep-mcp-tools" })
                    services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => extension.Server.CreateHandler());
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
        var (owner, target, suffix) = targetScope switch
        {
            BootstrapProfileScope.Tenant => (ResourceScopeRef.Tenant(actor.TenantId), new BootstrapApplicationTarget(actor.TenantId), "-tenant"),
            BootstrapProfileScope.Workspace => (ResourceScopeRef.Workspace(actor.WorkspaceId), new BootstrapApplicationTarget(actor.TenantId, actor.WorkspaceId), "-workspace"),
            _ => (ResourceScopeRef.Instance, (BootstrapApplicationTarget?)null, "")
        };
        var ns = new ResourceNamespace(extensionId);
        var announcement = new AepEnrollmentAnnouncement(installation, new(extensionId, "OpenAPI", "0.1.0", null),
            new Uri("https://openapi.example.test"), null, AepEnrollmentMethod.SharedKeyFile);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _ = await enrollment.AnnounceAsync(announcement, new(timestamp, AepEnrollmentProofs.Sign(announcement, timestamp, key)), default);
        using var ownerScope = targetScope switch
        {
            BootstrapProfileScope.Tenant => contexts.PushTenant(actor.PrincipalId, actor.TenantId),
            BootstrapProfileScope.Workspace => contexts.Push(actor),
            _ => contexts.PushInstance(actor)
        };
        if (assignLegacyEndpoint)
            await enrollment.AssignAsync(actor, installation, owner, default);
        else
            await enrollment.AssignEnrollmentOnlyAsync(actor, installation, owner, default);
        var trusted = (await enrollment.ListAsync(actor, default)).Single(value => value.Definition.InstanceId == installation);
        Assert.AreEqual(AepEnrollmentState.Available, trusted.Definition.State, trusted.Definition.Outcome);

        var serviceTypes = services.GetRequiredService<ConnectedServiceTypeManagementService>();
        var operationTypes = services.GetRequiredService<ConnectedServiceOperationTypeManagementService>();
        var beforeService = await serviceTypes.GetExactAsync(owner, ns, "openapi", default);
        var beforeOperation = await operationTypes.GetExactAsync(owner, ns, "openapi-operation", default);
        Assert.AreEqual(upgrade, beforeService is not null);
        Assert.AreEqual(upgrade, beforeOperation is not null);
        var flows = services.GetRequiredService<FlowService>();
        Assert.AreEqual(upgrade, await flows.GetExactAsync(owner, new("openapi-operation-discovery", ns), default) is not null);
        Assert.AreEqual(upgrade, await flows.GetExactAsync(owner, new("openapi-operation-acquisition", ns), default) is not null);
        var store = services.GetRequiredService<IResourceStore>();
        ConnectedServiceOperationRevisionReference? savedOperation = null;
        if (upgrade)
        {
            var service = await services.GetRequiredService<ConnectedServiceManagementService>().CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ConnectedServiceResourceKinds.ConnectedService,
                Metadata = new() { Name = "existing-connection" },
                ScopeRef = owner,
                Definition = new()
                {
                    DisplayName = "Existing connection",
                    Type = new()
                    {
                        Type = new("openapi", owner, ns),
                        TypeUid = beforeService!.Value.Uid,
                        Version = "1.0.0",
                        SchemaDigest = beforeService.Value.Definition.Versions.Single().SchemaDigest
                    },
                    Options = JsonSerializer.SerializeToElement(new { candidatePaths = new[] { "/openapi.json" } }),
                    Bindings = [new() { InputId = "baseUrl", Kind = ConnectedServiceBindingKind.Literal,
                        Literal = JsonSerializer.SerializeToElement("https://example.test") }]
                }
            }, default);
            // Seed a returned operation as it would have been retained by discovery before the upgrade.
            var definition = JsonSerializer.SerializeToElement(new
            {
                contractUri = "https://example.test/openapi.json",
                contractDigest = new string('a', 64),
                server = "https://example.test",
                operationId = "getOrder",
                method = "GET",
                path = "/orders",
                readOnly = true
            });
            var now = DateTimeOffset.UtcNow;
            var operation = await store.PutExactAsync(owner, new ConnectedServiceOperationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ConnectedServiceResourceKinds.ConnectedServiceOperation,
                Metadata = new() { Name = "existing-operation" },
                ScopeRef = owner,
                Enabled = true,
                ObservedState = new() { Availability = ConnectedServiceOperationAvailability.Available, ObservedAt = now },
                Definition = new()
                {
                    DisplayName = "Existing operation",
                    Service = new() { Service = new(service.Value.Address, owner), ServiceUid = service.Value.Uid, Generation = service.Value.Generation },
                    Type = new()
                    {
                        Type = new("openapi-operation", owner, ns),
                        TypeUid = beforeOperation!.Value.Uid,
                        Version = "1.0.0",
                        SchemaDigest = beforeOperation.Value.Definition.Versions.Single().SchemaDigest
                    },
                    ExternalId = "getOrder",
                    Definition = definition,
                    DefinitionDigest = ConnectedServiceOperationTypeManagementService.SchemaDigest(definition),
                    Provenance = new()
                    {
                        Discovery = new(owner, ResourceNamespace.Default, ConnectedServiceResourceKinds.ConnectedServiceOperationDiscovery, "existing-discovery"),
                        DiscoveryUid = Guid.NewGuid(),
                        ManifestDigest = new string('a', 64),
                        DiscoveredAt = now
                    }
                }
            }, null, ifNoneMatch: true, default);
            savedOperation = new(new(owner, operation.Value.Namespace, operation.Value.Kind, operation.Value.Name),
                operation.Value.Uid, operation.Value.Generation, operation.Value.Definition.DefinitionDigest);
        }

        var planner = services.GetRequiredService<BootstrapProfileManagementService>();
        var catalogue = await planner.BrowseAepCatalogueAsync(new(target, extensionId, InstanceId: installation), actor.PrincipalId, default);
        var profile = catalogue.Profiles.Single(value => value.Enrolled?.Name == "openapi-connected-service-types" + suffix);
        var pin = profile.Enrolled!;
        Assert.AreEqual("1.3.0", pin.Catalogue.Version);
        var summary = await planner.GetAepProfileAsync(profile, actor.PrincipalId, default);
        var composition = new BootstrapVersionedComposition(BootstrapCompositionContract.Format, targetScope,
            [new(pin.Version, summary.Digest) { Aep = pin }], []);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 4);
        var preview = await planner.PreviewAsync(new([], target) { Composition = composition, DeclarativePlanOptions = options }, actor.PrincipalId, default);
        Assert.IsTrue(preview.CanApply, string.Join(" | ", preview.Resources.Select(row => $"{row.Kind}/{row.Name}: {row.Message}")
            .Concat(preview.Composition?.Dependencies?.Issues.Select(issue => issue.Code) ?? [])
            .Concat(preview.DeclarativePlan?.Issues.Select(issue => issue.Code) ?? [])));
        var actions = preview.DeclarativePlan!.Actions;
        Assert.HasCount(4, actions);
        Assert.IsTrue(actions.All(action => action.Kind == (upgrade ? BootstrapDeclarativeActionKind.Retain : BootstrapDeclarativeActionKind.Create)));
        var serviceAction = actions.Single(action => action.Resource?.Kind == ConnectedServiceResourceKinds.ConnectedServiceType);
        var operationAction = actions.Single(action => action.Resource?.Kind == ConnectedServiceResourceKinds.ConnectedServiceOperationType);
        Assert.Contains(operationAction.Id, serviceAction.DependsOn);
        Assert.Contains(actions.Single(action => action.Resource?.Name == "openapi-operation-acquisition").Id, operationAction.DependsOn);

        var request = new ApplyBootstrapProfilesRequest([], preview.Digest, target, RequestId: Guid.NewGuid())
        { Composition = composition, DeclarativePlanOptions = options };
        var application = await planner.StartAsync(request, actor.PrincipalId, default);
        var done = await WaitForApplicationAsync(http, application.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, done.Definition.Status,
            string.Join(" | ", done.Definition.DeclarativeExecution?.Steps.Select(step => $"{step.Id}: {step.Code}") ?? []));
        Assert.IsTrue(done.Definition.DeclarativeExecution!.Steps.All(step => step.Receipt?.Revision is not null));

        var serviceType = await serviceTypes.GetExactAsync(owner, ns, "openapi", default);
        var operationType = await operationTypes.GetExactAsync(owner, ns, "openapi-operation", default);
        Assert.IsNotNull(serviceType);
        Assert.IsNotNull(operationType);
        var discovery = serviceType.Value.Definition.Versions.Single().OperationDiscovery!;
        var acquisition = operationType.Value.Definition.Versions.Single().Acquisition!;
        Assert.AreEqual(operationType.Value.Uid, discovery.ProducedTypes.Single().TypeUid);
        foreach (var reference in new[] { discovery.Flow, acquisition.Flow })
        {
            var published = await flows.GetVersionExactAsync(owner, new(reference.Flow.Name, ns), reference.Version, default);
            Assert.IsNotNull(published);
            Assert.AreEqual(owner, reference.Flow.ScopeRef);
            Assert.AreEqual(published.Value.ResourceUid, reference.FlowUid);
            Assert.AreEqual(published.Value.DefinitionHash, reference.DefinitionHash);
        }
        if (savedOperation is not null)
        {
            Assert.AreEqual(beforeService!.Value.Uid, serviceType.Value.Uid);
            Assert.AreEqual(beforeService.ETag, serviceType.ETag);
            Assert.AreEqual(beforeOperation!.Value.Uid, operationType.Value.Uid);
            Assert.AreEqual(beforeOperation.ETag, operationType.ETag);
            var resolved = await services.GetRequiredService<ConnectedServiceOperationService>().ResolveAsync(savedOperation, owner, true, default);
            Assert.AreEqual(savedOperation.OperationUid, resolved.Operation.Uid);
            Assert.AreEqual(acquisition, resolved.Type.Acquisition);

            var unit = catalogue.Units.Single(candidate => candidate.Aep?.Version == "1.3.0"
                && candidate.Reference.Manifest.Kind == ConnectedServiceResourceKinds.ConnectedServiceType);
            var unitPreview = await planner.PreviewAsync(new([], target)
            {
                Composition = composition with { Profiles = [], UnitRoots = [unit] },
                DeclarativePlanOptions = options
            }, actor.PrincipalId, default);
            Assert.IsTrue(unitPreview.CanApply, string.Join(", ", unitPreview.DeclarativePlan?.Issues.Select(issue => issue.Code) ?? []));
            var dependencies = unitPreview.DeclarativePlan!.Actions.Where(action => action.Manifest is null).ToArray();
            Assert.HasCount(2, dependencies);
            Assert.AreEqual(operationType.Value.Uid, dependencies.Single(action => action.Resource?.Kind == ConnectedServiceResourceKinds.ConnectedServiceOperationType).ExpectedRevision?.Uid);
            Assert.AreEqual(discovery.Flow.FlowUid, dependencies.Single(action => action.Resource?.Kind == FlowResourceKinds.Flow).ExpectedRevision?.Uid);
        }
        var replay = await planner.StartAsync(request, actor.PrincipalId, default);
        Assert.AreEqual(done.Uid, replay.Uid);
        Assert.AreEqual(done.ETag, replay.ETag);

        if (assignLegacyEndpoint || targetScope != BootstrapProfileScope.Instance)
        {
            var profiles = services.GetRequiredService<DataSourceProfileService>();
            var previous = await profiles.GetAsync(ResourceNamespace.Default, "openapi-governed", owner, default);
            var previousVersion = await profiles.GetRevisionAsync(ResourceNamespace.Default, "openapi-governed", "1.0.0", owner, default);
            Assert.AreEqual(upgrade, previous is not null);
            var local = await services.GetRequiredService<BootstrapProfileCatalog>().LoadFromRootAsync(
                Path.Combine(AppContext.BaseDirectory, "NativeStartup"), "bootstrap-openapi", default);
            var recipe = local.StartupAep.Single();
            if (targetScope != BootstrapProfileScope.Instance)
            {
                using var instanceScope = contexts.PushInstance(actor);
                var artifact = await flows.GetExactAsync(ResourceScopeRef.Instance,
                    new(ArtifactPlatformResourceProvisioner.StorageWriteFlowName, ResourceNamespace.Default), default);
                Assert.IsNotNull(artifact);
                var policies = services.GetRequiredService<IResourceAccessPolicyService>();
                await policies.PutAsync(new(new(artifact.Value.Uid, ResourceScopeRef.Instance, ResourceNamespace.Default, FlowResourceKinds.Flow),
                    [new(owner, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);

                var scopedFlows = catalogue.Profiles.Single(value => value.Enrolled?.Name == "openapi-governed-flows" + suffix).Enrolled!;
                var scopedProfile = catalogue.Units.Single(value => value.Aep?.Version == "1.4.0" && value.Reference.Manifest.Kind == "DataSourceProfile");
                recipe = recipe with
                {
                    Publications = recipe.Publications.Select(step => step.Kind switch
                {
                    "profile" => step with { Name = scopedFlows.Name, Release = scopedFlows.Catalogue.Version, Digest = scopedFlows.Digest },
                    "DataSourceProfile" => step with { Release = scopedProfile.Aep!.Version, Version = scopedProfile.Reference.Manifest.Version, Digest = scopedProfile.ContentDigest },
                    _ => step
                }).ToArray()
                };
            }
            await planner.ApplyStartupAepAsync(recipe, owner, target, actor.PrincipalId, default);
            var governed = await profiles.GetAsync(ResourceNamespace.Default, "openapi-governed", owner, default);
            var release = await profiles.GetRevisionAsync(ResourceNamespace.Default, "openapi-governed", "1.0.0", owner, default);
            Assert.IsNotNull(governed);
            Assert.IsNotNull(release);
            Assert.AreEqual(governed.Value.Uid, release.Value.ProfileUid);
            Assert.AreEqual(owner, release.Value.AcquisitionFlow.ScopeRef);
            Assert.AreEqual("openapi.operation.invoke", release.Value.ToolBindings.Single().ExternalToolId);
            Assert.AreEqual("openapi.contract.discover", release.Value.DiscoveryToolBindings.Single().ExternalToolId);
            if (upgrade)
            {
                Assert.AreEqual(previous!.Value.Uid, governed.Value.Uid);
                Assert.AreEqual(previous.ETag, governed.ETag);
                Assert.AreEqual(previousVersion!.Value.Uid, release.Value.Uid);
                Assert.AreEqual(previousVersion.ETag, release.ETag);
            }
            await planner.ApplyStartupAepAsync(recipe, owner, target, actor.PrincipalId, default);
            Assert.AreEqual(governed.ETag, (await profiles.GetAsync(ResourceNamespace.Default, "openapi-governed", owner, default))?.ETag);
        }
    }
}
