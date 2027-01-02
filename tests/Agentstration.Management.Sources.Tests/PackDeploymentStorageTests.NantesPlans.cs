using System.Collections.Concurrent;
using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows.Application;
using Agentstration.Identity;
using Agentstration.Identity.Api;
using Agentstration.Identity.Api.Api;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Api.Api;
using Agentstration.Runtime.Core;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.AspNetCoreIdentity;
using Agentstration.Stores;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    public Task InspectCanonicalNantesDeclarativePlansWithNativeHandlersOffline() =>
        InspectCanonicalNantesPlansAsync(provisionHindsight: false);

    [TestMethod]
    public Task ProvisionedHindsightUnblocksCanonicalNantesWorkspacePlansOffline() =>
        InspectCanonicalNantesPlansAsync(provisionHindsight: true);

    [TestMethod]
    public Task EmbeddedHindsightCatalogueCompletesCanonicalNantesWorkspaceApplicationsOffline() =>
        InspectCanonicalNantesPlansAsync(provisionHindsight: true, useEmbeddedCatalogue: true, reviewVariant: true);

    [TestMethod]
    public Task CanonicalNantesWorkspaceCorpusIsProducedAndReadIndependentlyOffline() =>
        InspectCanonicalNantesPlansAsync(provisionHindsight: true, useEmbeddedCatalogue: true, exerciseCorpus: true);

    [TestMethod]
    public Task ShippedNantesBootstrapDeploysBothVariantsFromTheLocalCatalogue() =>
        InspectCanonicalNantesPlansAsync(provisionHindsight: true, useEmbeddedCatalogue: true, direct: true);

    private async Task InspectCanonicalNantesPlansAsync(bool provisionHindsight, bool useEmbeddedCatalogue = false,
        bool exerciseCorpus = false, CancellationTokenSource? interruptionAfterWorkspace = null, bool reviewVariant = false,
        string? upgradeArchive = null, bool driftBeforeUpgradeActivation = false, PackArchiveFixture? removalArchive = null,
        string? lifecycleArchive = null, bool direct = false)
    {
        const string directProfile = "rss-2-0-complete";
        var sourceProfile = direct ? Path.Combine(RssTransformationTestData.ProfilesPath, directProfile) : null;
        var path = removalArchive?.Path ?? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_CANONICAL_PACK");
        if (!direct && string.IsNullOrEmpty(path)) Assert.Inconclusive("Set AGENTSTRATION_TEST_NANTES_CANONICAL_PACK to the frozen Nantes archive.");
        var token = TestContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("agentstration-nantes-plans-");
        try
        {
            var cataloguePath = Path.Combine(root.FullName, "catalogue");
            if (sourceProfile is not null)
            {
                var target = Directory.CreateDirectory(Path.Combine(cataloguePath, directProfile)).FullName;
                foreach (var file in Directory.EnumerateFiles(sourceProfile, "*.yaml"))
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
            var clock = new TestClock();
            var useOfflineDiscovery = provisionHindsight || Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_DISCOVERY_FIXTURE") == "1";
            var useOfflineStore = provisionHindsight || Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_STORAGE_FIXTURE") == "1";
            var useOfflineDocuments = provisionHindsight || Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_DOCUMENT_FIXTURE") == "1";
            var requireStoreReceipt = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_STORE_RECEIPT") == "1";
            Assert.IsTrue(!useOfflineDocuments || useOfflineDiscovery && useOfflineStore);
            Assert.IsTrue(!requireStoreReceipt || useOfflineDocuments);
            var web = exerciseCorpus ? WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = root.FullName,
                EnvironmentName = "Testing"
            }) : null;
            IHostApplicationBuilder builder = web ?? (IHostApplicationBuilder)Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = root.FullName,
                EnvironmentName = "Testing",
                DisableDefaults = true
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agentstration:Bootstrap:DiscoveryTimeout"] = useOfflineDiscovery ? "00:00:30" : "00:00:02",
                ["Agentstration:Bootstrap:Path"] = cataloguePath,
                ["Agentstration:Bootstrap:Parameters:NantesFoundryChatModel"] = "fixture-tool-chat",
                ["Agentstration:Bootstrap:Parameters:NantesFoundryClassificationModel"] = "fixture-json-classifier"
            });
            var services = builder.Services;
            if (web is not null)
            {
                web.WebHost.UseTestServer();
                web.Logging.SetMinimumLevel(LogLevel.Warning);
                web.Configuration["Agentstration:AwpWorkerTrust:Enabled"] = "true";
                web.Configuration["Agentstration:AwpWorkerTrust:InstanceId"] = AwpTestWorker.InstanceId;
                services.AddIdentityApi(web.Configuration, web.Environment);
                services.AddSingleton<AwpWorkerIdentityService>();
                services.AddSingleton<NantesCorpusFixture>();
            }
            if (useOfflineDocuments)
            {
                builder.Configuration["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = NantesOfflineDocumentTransport.SecretCallback.AbsoluteUri;
                services.AddSingleton<NantesOfflineDocumentTransport>();
            }
            services.AddSingleton(new LocalBootstrapOptions
            {
                TenantName = "nantes-qualification",
                TenantDisplayName = "Nantes qualification",
                WorkspaceName = "nantes-a",
                WorkspaceDisplayName = "Nantes A",
                GrantPlatformAdministrator = true
            });
            services.AddSingleton<TimeProvider>(clock);
            services.AddAgentstration(root.FullName, enableHostedServices: false);
            if (interruptionAfterWorkspace is not null)
                services.Replace(ServiceDescriptor.Singleton<IWorkspaceProvisioner>(provider =>
                    new NantesWorkspaceInterruption(provider.GetRequiredService<WorkspacePlatformResourceProvisioner>(), interruptionAfterWorkspace)));
            services.AddHttpContextAccessor();
            services.AddAgentstrationLocalIdentity($"Data Source={Path.Combine(root.FullName, "identity.db")}", Path.Combine(root.FullName, "identity-keys"));
            services.AddAgentstrationModelProviders(builder.Configuration);
            services.AddAgentstrationModelManagement();
            if (exerciseCorpus)
            {
                services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(provider => provider.GetRequiredService<NantesCorpusFixture>()));
                services.Replace(ServiceDescriptor.Singleton<IHttpContentFetcher>(provider => provider.GetRequiredService<NantesCorpusFixture>()));
            }
            var modelInventory = new NantesModelInventory(TestContext);
            services.Replace(ServiceDescriptor.Singleton<IModelProviderDiscovery>(modelInventory));
            services.Replace(ServiceDescriptor.Singleton<IModelProviderCapabilitiesResolver>(modelInventory));
            services.AddSingleton<IHttpMessageHandlerBuilderFilter, NoNantesNetwork>();
            if (provisionHindsight)
                services.AddSingleton(new NantesOfflineHindsightTransport(useEmbeddedCatalogue));
            if (useEmbeddedCatalogue)
            {
                services.Replace(ServiceDescriptor.Singleton<IMasterKeyProvider, NantesHindsightMasterKey>());
                services.AddSingleton<AepEnrollmentSettingsService>();
                services.AddSingleton<AepEnrollmentService>();
            }
            if (useOfflineStore)
            {
                services.AddSingleton<NantesOfflineStorageProtocol>();
                services.AddSingleton<NantesOfflineModelValidation>();
                services.Replace(ServiceDescriptor.Singleton<IStoreProviderValidation>(provider =>
                    provider.GetRequiredService<NantesOfflineModelValidation>()));
            }
            if (useOfflineDiscovery)
            {
                services.AddSingleton<NantesOfflineDiscovery>();
                services.Replace(ServiceDescriptor.Singleton<IConnectedServiceOperationDiscoveryFlowGateway>(provider =>
                    provider.GetRequiredService<NantesOfflineDiscovery>()));
            }
            var vault = new MetadataOnlyVault();
            services.AddSingleton<ISecretVaultProvider>(vault);
            services.AddSingleton<ExtensionConfigurationService>();
            services.AddSingleton<IExtensionConfigurationService>(provider => provider.GetRequiredService<ExtensionConfigurationService>());
            services.AddSingleton<IExtensionConfigurationSynchronizer>(provider => provider.GetRequiredService<ExtensionConfigurationService>());
            services.AddSingleton<BootstrapProfileCatalog>();
            services.AddSingleton<SourceBootstrapProfileLoader>();
            services.AddSingleton<BootstrapApplicationLock>();
            services.AddScoped<BootstrapModelDependencies>();
            services.AddScoped<DeclarativeBootstrapService>();
            services.AddScoped<BootstrapProfileManagementService>();
            using var host = web is not null ? (IHost)web.Build() : ((HostApplicationBuilder)builder).Build();
            await using var nativeScope = host.Services.CreateAsyncScope();
            var native = nativeScope.ServiceProvider;
            var planner = native.GetRequiredService<BootstrapProfileManagementService>();
            var store = native.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            await native.GetRequiredService<InstallationMetadata>().InitializeAsync(token);
            await native.GetRequiredService<FlowService>().InitializeAsync(token);
            await native.GetRequiredService<FlowRunService>().InitializeAsync(token);
            var actor = await native.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(token);
            var app = host as WebApplication;
            if (app is not null)
            {
                using (native.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
                {
                    await native.GetRequiredService<RuntimeRunService>().InitializeAsync(token);
                    await native.GetRequiredService<RuntimeWorkerAssignmentService>().InitializeAsync(token);
                }
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseRateLimiter();
                app.MapAwpWorkerEndpoints();
                app.MapAwpRuntimeWorkerEndpoints();
                await app.StartAsync(token);
                await using var preflightWorker = await AwpTestWorker.StartAsync(native, app.GetTestServer().CreateHandler(), clock);
            }
            var owner = ResourceScopeRef.Workspace(actor.WorkspaceId);
            var tenant = ResourceScopeRef.Tenant(actor.TenantId);
            var destination = new BootstrapApplicationTarget(actor.TenantId, actor.WorkspaceId);
            using var caller = native.GetRequiredService<CurrentRequestContext>().Push(actor);
            vault.AllowFixtureStatus = useEmbeddedCatalogue;
            var hindsight = useEmbeddedCatalogue ? await ProvisionEmbeddedNantesHindsightAsync(native, tenant, actor, token) : null;
            PackAvailableVersion? retained = null;
            BootstrapPinnedProfile nantes;
            BootstrapPinnedProfile built;
            var archiveDigest = removalArchive?.Digest ?? NantesArchiveDigest;
            if (direct)
            {
                var view = await planner.GetAsync(actor.PrincipalId, token);
                var profile = view.Catalog.Profiles.Single(item => item.Name == directProfile);
                Assert.IsTrue(profile.Valid, profile.Error);
                Assert.IsNull(profile.BundledPackProfile);
                Assert.IsTrue(profile.RequiresDeclarativePlan);
                Assert.HasCount(2, profile.Infrastructure!.Variants);
                built = nantes = new(profile.Version, profile.Digest, LocalProfile: profile.Name);
            }
            else
            {
                var imports = native.GetRequiredService<PackImportService>();
                await using var stream = File.OpenRead(path!);
                var imported = await imports.ImportArchiveAsync(stream, removalArchive is null ? NantesArchiveName : Path.GetFileName(path!),
                    removalArchive?.Digest ?? NantesArchiveDigest, token);
                retained = (await imports.ListRetainedVersionsAsync(imported.Proof.Archive.Identity, 10, null, token)).Items.Single();
                nantes = Select(retained, "nantes");
                built = await SeedNantesBuildAsync(store, native.GetRequiredService<IPackArtifactStore>(), path!, owner, nantes, TimeProvider.System, token);
            }
            var loader = native.GetRequiredService<BootstrapCompositionLoader>();
            await using var a = await loader.LoadAsync(Composition(built), destination, token, variant: "ollama");
            await using var b = await loader.InspectWorkspacePlanAsync(Composition(nantes), tenant, "foundry", token);
            var profileA = a.Profiles.Single(profile => direct ? profile.Summary.Name == directProfile : profile.CompositionRevision?.Pack is not null);
            var profileB = b.Profiles.Single(profile => direct ? profile.Summary.Name == directProfile : profile.CompositionRevision?.Pack is not null);
            if (direct)
            {
                Assert.IsNull(profileA.CompositionRevision!.Pack);
                Assert.IsNull(profileB.CompositionRevision!.Pack);
            }
            var ollamaProviderName = direct ? "nantes-ollama" : "bootstrap-ollama";
            var deniedTenant = await CheckNantesBorrowedDependenciesAsync(native, actor, owner, tenant, profileA, profileB, token, ollamaProviderName);
            await ConfigureNantesNativePrerequisitesAsync(native, tenant, ollamaProviderName, token);
            await ConfigureNantesServiceTypesAsync(native, tenant, Path.Combine(root.FullName, "catalogue"),
                includeLocalStorage: removalArchive is not null || lifecycleArchive is not null, token);
            if (useOfflineDiscovery)
                await native.GetRequiredService<NantesOfflineDiscovery>().ConfigureAsync(native, profileA, token);
            TestContext.WriteLine($"Deterministic operation discovery fixture: {(useOfflineDiscovery ? "on" : "off")}. PostgreSQL descriptor and CSDL fixture: {(useOfflineStore ? "on" : "off")}.");
            var maintenanceComposition = upgradeArchive is null && removalArchive is null && lifecycleArchive is null ? null : Composition(nantes) with
            { Profiles = [nantes, Select(retained!, "qualification-marker")] };
            var existing = new BootstrapProfileSelection(direct ? [directProfile] : [], Target: destination, Inputs: MaintenanceInputs("qwen3:1.7b"),
                Bindings: direct ? [NantesProviderBinding(ollamaProviderName, directProfile)] : null)
            {
                Composition = direct ? null : maintenanceComposition ?? Composition(built),
                Variant = "ollama",
                DeclarativePlanOptions = direct ? null : new(BootstrapDeclarativeSelectionMode.Explicit, 64)
            };
            var future = new BootstrapProfileSelection([], Inputs: MaintenanceInputs("fixture-tool-chat"),
                Bindings: direct ? [NantesProviderBinding("foundry", directProfile)] : null)
            {
                Composition = maintenanceComposition ?? Composition(nantes),
                Variant = "foundry",
                DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 64,
                    new(actor.TenantId, "nantes-b", "Nantes B"))
            };
            if (provisionHindsight && !useEmbeddedCatalogue)
            {
                foreach (var selection in new[] { existing, future })
                {
                    var before = await planner.PreviewAsync(selection, actor.PrincipalId, token);
                    Assert.IsFalse(before.DeclarativePlan!.CanApprove);
                    if (selection.Target is not null)
                        Assert.IsTrue(before.Composition!.Dependencies!.Issues.Any(IsHindsightReferenceIssue));
                    else
                    {
                        var agent = before.DeclarativePlan.Actions.Single(action => action.Resource?.Name == "nantes-veille-memoire");
                        Assert.IsTrue(before.DeclarativePlan.Issues.Any(issue =>
                            issue.ActionId == agent.Id && issue.Code == "bootstrap_plan_dependency_unresolved"));
                    }
                    var refusal = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
                        planner.StartAsync(new([], before.Digest, selection.Target, RequestId: Guid.NewGuid())
                        {
                            Composition = selection.Composition,
                            Variant = selection.Variant,
                            DeclarativePlanOptions = selection.DeclarativePlanOptions
                        }, actor.PrincipalId, token));
                    Assert.AreEqual("bootstrap_plan_blocked", refusal.Message);
                }
            }
            if (provisionHindsight && !useEmbeddedCatalogue)
            {
                vault.AllowFixtureStatus = true;
                hindsight = await ProvisionNantesHindsightAsync(native, tenant, actor.PrincipalId, token);
            }
            if (hindsight is not null)
            {
                var physical = StoreProfileManagementService.Reference(hindsight.Value).Address;
                using var outsider = native.GetRequiredService<IRequestContextScopeFactory>().PushTenant(actor.PrincipalId, deniedTenant);
                Assert.IsNull(await store.GetExactAsync<StoreProfileVersionResource>(physical, token));
            }
            var previewACalls = modelInventory.CallCount;
            var existingPreview = await planner.PreviewAsync(existing, actor.PrincipalId, token);
            if (useEmbeddedCatalogue) modelInventory.AssertOnlyCalledSince(previewACalls, ollamaProviderName, "A preview");
            ReportPlan("A/Ollama", existingPreview);
            var previewBCalls = modelInventory.CallCount;
            var futurePreview = await planner.PreviewAsync(future, actor.PrincipalId, token);
            if (useEmbeddedCatalogue) modelInventory.AssertOnlyCalledSince(previewBCalls, "foundry", "B preview");
            ReportPlan("B/Foundry", futurePreview);
            var expectedRoots = removalArchive is not null ? 37 : maintenanceComposition is null ? 33 : 34;
            Assert.HasCount(expectedRoots, existingPreview.Composition!.Roots);
            foreach (var plan in new[] { existingPreview.DeclarativePlan!, futurePreview.DeclarativePlan! }.Where(plan => plan.CanApprove))
                Assert.HasCount(direct ? 0 : expectedRoots, plan.Actions.Where(action => action.ExpectedPack is not null));
            Assert.AreEqual("nantes-b", futurePreview.DeclarativePlan!.Target.PlannedWorkspace?.Name);
            Assert.IsNull(await native.GetRequiredService<IIdentityStore>().FindWorkspaceByNameAsync(actor.TenantId, "nantes-b", token));
            if (hindsight is not null)
            {
                AssertNantesHindsightProof(existingPreview, hindsight);
                AssertNantesHindsightProof(futurePreview, hindsight);
                TestContext.WriteLine("A/Ollama and B/Foundry retain the same exact Instance Hindsight publication in their approved-plan candidates.");
            }
            vault.AllowFixtureStatus = useOfflineDocuments;
            if (interruptionAfterWorkspace is not null)
            {
                await AssertNantesConcurrentRecoveryAsync(existing, existingPreview, future, futurePreview, native, clock,
                    actor, interruptionAfterWorkspace, token);
                return;
            }
            var applyACalls = modelInventory.CallCount;
            var appliedA = await CheckNantesApprovedExecutionAsync("A/Ollama", existing, existingPreview, native, clock, actor.PrincipalId, useOfflineDiscovery, token);
            if (useEmbeddedCatalogue) modelInventory.AssertOnlyCalledSince(applyACalls, ollamaProviderName, "A apply and replay");
            var applyBCalls = modelInventory.CallCount;
            var appliedB = await CheckNantesApprovedExecutionAsync("B/Foundry", future, futurePreview, native, clock, actor.PrincipalId, useOfflineDiscovery, token);
            if (useEmbeddedCatalogue) modelInventory.AssertOnlyCalledSince(applyBCalls, "foundry", "B apply and replay");
            if (removalArchive is not null)
            {
                Assert.IsNotNull(appliedA);
                Assert.IsNotNull(appliedB);
                await AssertNantesOrderedRemovalAsync(native, actor, clock, appliedA, appliedB, expectSiblingDrafts: true, token);
                return;
            }
            if (upgradeArchive is not null)
            {
                Assert.IsNotNull(appliedA);
                Assert.IsNotNull(appliedB);
                await AssertNantesArchiveUpgradeAsync(native, actor, clock, existing, appliedA, appliedB, upgradeArchive,
                    driftBeforeUpgradeActivation, token);
                return;
            }
            if (reviewVariant)
                await AssertNantesVariantReviewAsync(native, actor, existing, appliedA!, appliedB!, token);
            (RequestContext A, RequestContext B)? corpusReaders = null;
            if (hindsight is not null)
            {
                Assert.IsNotNull(appliedA);
                Assert.IsNotNull(appliedB?.CreatedWorkspace?.WorkspaceId);
                Assert.AreEqual(owner, appliedA.ApprovedPlan.Target.ExistingScope);
                Assert.AreNotEqual(actor.WorkspaceId, appliedB.CreatedWorkspace.WorkspaceId);
                Assert.AreNotEqual(appliedA.ApplicationId, appliedB.ApplicationId);
                if (useEmbeddedCatalogue)
                {
                    var workspaceB = appliedB.CreatedWorkspace.WorkspaceId!.Value;
                    if (direct)
                    {
                        using var system = native.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
                        var modelNamespace = new ResourceNamespace("agentstration.nantes");
                        foreach (var (workspace, selection) in new[] { (owner, existing), (ResourceScopeRef.Workspace(workspaceB), future) })
                            foreach (var model in new[] { "nantes-tool-chat", "nantes-json-classifier" })
                            {
                                var stored = await store.GetExactAsync<ModelProfileResource>(new(workspace, modelNamespace, ModelResourceKinds.ModelProfile, model), token);
                                Assert.AreEqual(selection.Bindings!.Single().Target, stored?.Value.Definition.Provider);
                            }
                    }
                    var readers = await CreateNantesReadersAsync(native, actor.TenantId, actor.WorkspaceId, workspaceB, token, exerciseCorpus);
                    await AssertEmbeddedNantesCompletionAsync(appliedA, hindsight.Value, store, native, readers.A, workspaceB, token);
                    await AssertEmbeddedNantesCompletionAsync(appliedB, hindsight.Value, store, native, readers.B, actor.WorkspaceId, token);
                    corpusReaders = readers;
                    TestContext.WriteLine("Each Nantes reader opened its own Agent and Store in its assigned Workspace.");
                }
            }
            if (native.GetService<NantesOfflineStorageProtocol>() is { } storage)
                TestContext.WriteLine($"Offline PostgreSQL descriptor responses={storage.DescriptorResponses}, native PostgreSQL model checks={native.GetRequiredService<NantesOfflineModelValidation>().Checks}.");
            if (native.GetService<NantesOfflineDocumentTransport>() is { } documents)
                TestContext.WriteLine($"Offline PostgreSQL document bindings={documents.Bindings}, native ASC model descriptions={documents.Descriptions}.");
            if (useOfflineDiscovery && useOfflineStore)
            {
                var scopes = native.GetRequiredService<IRequestContextScopeFactory>();
                var publishedQueries = useOfflineDocuments ? native.GetRequiredService<DataSourceQueryToolService>() : null;
                await AssertNantesDataSourceReceiptsAsync(appliedA, store, publishedQueries, scopes, actor, token);
                await AssertNantesDataSourceReceiptsAsync(appliedB, store, publishedQueries, scopes, actor, token);
            }
            if (requireStoreReceipt && !direct)
            {
                var scopes = native.GetRequiredService<IRequestContextScopeFactory>();
                var deployments = native.GetRequiredService<PackDeploymentService>();
                await AssertNantesStoreReceiptAsync(appliedA, store, deployments, scopes, actor, archiveDigest, token);
                await AssertNantesStoreReceiptAsync(appliedB, store, deployments, scopes, actor, archiveDigest, token);
            }
            if (app is not null && corpusReaders is { } readersForCorpus)
            {
                await using var worker = await AwpTestWorker.StartAsync(native, app.GetTestServer().CreateHandler(), clock,
                    assignmentTimeout: exerciseCorpus || lifecycleArchive is not null ? TimeSpan.FromMinutes(2) : null);
                if (lifecycleArchive is not null)
                    await AssertNantesLifecycleAsync(native, actor, clock, existing, appliedA!, appliedB!, readersForCorpus,
                        lifecycleArchive, token);
                else
                    await AssertNantesCorporaAsync(native, readersForCorpus.A, readersForCorpus.B, token);
            }
            if (reviewVariant)
                await AssertNantesVariantSuccessorsAsync(native, actor, existing, appliedA!, appliedB!, clock, token);
        }
        finally { root.Delete(recursive: true); }

        IReadOnlyList<BootstrapInputSelection>? MaintenanceInputs(string model) => removalArchive is null ? null :
            [new("qualification-marker", "Agentstration:Bootstrap:Parameters:NantesQualificationUpgradeModel", "literal",
                JsonSerializer.SerializeToElement(model))];
    }

    private async Task<BootstrapDeclarativeExecution?> CheckNantesApprovedExecutionAsync(string name, BootstrapProfileSelection selection, BootstrapCompositionPreview preview,
        IServiceProvider native, TestClock clock, Guid actor, bool useOfflineDiscovery, CancellationToken token)
    {
        var management = native.GetRequiredService<BootstrapProfileManagementService>();
        var approval = NantesApproval(selection, preview);
        if (!preview.DeclarativePlan!.CanApprove)
        {
            var refusal = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => management.StartAsync(approval, actor, token));
            Assert.AreEqual("bootstrap_plan_blocked", refusal.Message);
            TestContext.WriteLine($"{name} exact approval was refused before journal creation.");
            return null;
        }
        Assert.IsTrue(preview.CanApply);
        var application = await management.StartAsync(approval, actor, token);
        Assert.IsNotNull(application.Definition.DeclarativeExecution);
        Assert.IsTrue(await management.ProcessNextAsync(token));
        var before = await management.GetApplicationAsync(application.Metadata.Name, actor, token);
        Assert.IsNotNull(before);
        var firstFence = before.Definition.DeclarativeExecution!.Fence;
        clock.Advance();
        clock.Advance();
        clock.Advance();
        var restarted = ActivatorUtilities.CreateInstance<BootstrapProfileManagementService>(native, new BootstrapApplicationLock());
        var result = await DrainAsync(restarted);
        if (useOfflineDiscovery && result.Definition is { Status: BootstrapApplicationStatus.Interrupted, DeclarativeExecution: { } blocked }
            && blocked.Steps.Any(step => step.State == BootstrapDeclarativeStepState.Uncertain
                && blocked.ApprovedPlan.Actions.Any(action => action.Id == step.Id && action.Resource?.Kind == "ConnectedServiceOperationDiscovery")))
        {
            var resumed = await restarted.ResumeDeclarativeAsync(application.Metadata.Name, new(preview.Digest), actor, token);
            Assert.IsNotNull(resumed);
            TestContext.WriteLine($"{name} requested native reconciliation of its interrupted discovery.");
            result = await DrainAsync(restarted);
        }
        var execution = result.Definition.DeclarativeExecution!;
        var receipts = execution.Steps.Where(step => step.Receipt is not null).ToArray();
        Assert.HasCount(receipts.Length, receipts.Select(step => step.Key).Distinct());
        if (selection.DeclarativePlanOptions?.PlannedWorkspace is { } planned)
        {
            Assert.IsNotNull(execution.CreatedWorkspace);
            Assert.AreEqual(planned.TenantId, execution.CreatedWorkspace.TenantId);
            Assert.AreEqual(execution.ReservedWorkspaceUid, execution.CreatedWorkspace.WorkspaceId);
        }
        var owner = ResourceScopeRef.Workspace((execution.CreatedWorkspace ?? selection.Target)!.WorkspaceId!.Value);
        foreach (var receipt in receipts.Where(step => step.State == BootstrapDeclarativeStepState.Committed).Select(step => step.Receipt!))
        {
            if (receipt.Address is { } address) Assert.AreEqual(owner, address.ScopeRef);
            if (receipt.Derived is { } derived) Assert.IsTrue(derived.Outputs.All(output => output.Address.ScopeRef == owner));
        }
        if (result.Definition.Status != BootstrapApplicationStatus.Succeeded && execution.ApprovedPlan.PackDeployments is { Count: > 0 })
        {
            using var system = native.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var deployment = await native.GetRequiredService<PackDeploymentService>().GetAsync(owner,
                execution.ApprovedPlan.PackDeployments!.Single().Archive.Identity, token);
            Assert.IsNull(deployment?.Value.Definition.Active);
        }
        if (before.Definition.Status == BootstrapApplicationStatus.Running)
            Assert.IsGreaterThan(firstFence, execution.Fence);
        var replay = await restarted.StartAsync(approval, actor, token);
        Assert.AreEqual(application.Uid, replay.Uid);
        Assert.AreEqual(result.ETag, replay.ETag);
        TestContext.WriteLine($"{name} native application {result.Definition.Status}; receipts={receipts.Length}, derived receipts={receipts.Count(step => step.Receipt!.Derived is not null)}; producer steps requiring attention:");
        foreach (var step in execution.Steps.Where(step => step.Code is not null))
            TestContext.WriteLine($"Journal: {step.Id} {step.State} {step.Code}");
        return execution;

        async Task<BootstrapApplicationResource> DrainAsync(BootstrapProfileManagementService worker)
        {
            for (var remaining = preview.DeclarativePlan.Actions.Count + 1; remaining > 0; remaining--)
            {
                var checkpoint = await worker.GetApplicationAsync(application.Metadata.Name, actor, token);
                Assert.IsNotNull(checkpoint);
                if (checkpoint.Definition.Status != BootstrapApplicationStatus.Running || !await worker.ProcessNextAsync(token)) break;
            }
            var checkpointed = await worker.GetApplicationAsync(application.Metadata.Name, actor, token);
            Assert.IsNotNull(checkpointed);
            return checkpointed;
        }
    }

    private static async Task AssertNantesDataSourceReceiptsAsync(BootstrapDeclarativeExecution? execution,
        IResourceStore store, DataSourceQueryToolService? publishedQueries, IRequestContextScopeFactory scopes,
        RequestContext actor, CancellationToken token)
    {
        Assert.IsNotNull(execution);
        var target = execution.CreatedWorkspace?.WorkspaceId ?? execution.ApprovedPlan.Target.ExistingScope?.TargetId;
        Assert.IsNotNull(target);
        using var owner = scopes.Push(new RequestContext(actor.PrincipalId, actor.TenantId, target.Value));
        var actions = execution.ApprovedPlan.Actions.Where(item => item.Resource?.Kind == DataSourceResourceKinds.DataSource).ToArray();
        Assert.HasCount(2, actions);
        foreach (var action in actions)
        {
            var step = execution.Steps.Single(item => item.Id == action.Id);
            var receipt = step.Receipt;
            var source = action.Resource!.Value;
            var address = new ScopedResourceAddress(ResourceScopeRef.Workspace(target.Value), source.Namespace, source.Kind, source.Name);
            var stored = await store.GetExactAsync<DataSourceResource>(address, token);
            Assert.IsNotNull(stored, step.Code);
            Assert.AreEqual(execution.ApplicationId, stored.Value.Governance?.AppliedBy?.ApplicationId);
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State);
            Assert.AreEqual(address, receipt?.Address);
            Assert.AreEqual(stored.Value.Uid, receipt?.Revision?.Uid);
            Assert.AreEqual(stored.Value.Generation, receipt?.Revision?.Generation);
            Assert.AreEqual(stored.ETag, receipt?.Revision?.ETag);
            var operation = stored.Value.Definition.Dataset?.Acquisition.Operation;
            Assert.IsNotNull(operation);
            var discovered = execution.Steps.Where(prerequisite => action.DependsOn.Contains(prerequisite.Id, StringComparer.Ordinal))
                .SelectMany(prerequisite => prerequisite.Receipt?.Derived?.Outputs ?? []);
            Assert.IsTrue(discovered.Any(output => output.Address == operation.Operation
                && output.Revision.Uid == operation.OperationUid && output.Revision.Generation == operation.Generation));

            if (publishedQueries is null) continue;
            var exposureAction = execution.ApprovedPlan.Actions.Single(item => item.Resource is { Kind: "DataSourceQueryExposure" } resource
                && resource.Name == source.Name && resource.Namespace == source.Namespace);
            var exposure = execution.Steps.Single(item => item.Id == exposureAction.Id);
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, exposure.State, exposure.Code);
            var derived = exposure.Receipt?.Derived;
            Assert.IsNotNull(derived);
            Assert.AreEqual("DataSourceQueryExposure", derived.Kind);
            var queryAddress = address with { Kind = DataSourceResourceKinds.DataSourceQuery, Name = DataSourceQueryService.DefaultName(stored.Value.Uid) };
            var query = await store.GetExactAsync<DataSourceQueryResource>(queryAddress, token);
            Assert.IsNotNull(query);
            Assert.AreEqual(stored.Value.Uid, query.Value.Definition.Selection.SourceUid);
            Assert.AreEqual(query.Value.Uid, derived.OperationUid);
            var publications = await publishedQueries.ReadPublishedExposureAsync(query.Value, token);
            Assert.IsNotNull(publications);
            Assert.HasCount(publications.Count + 1, derived.Outputs);
            Assert.IsTrue(derived.Outputs.Any(output => output.Address == queryAddress && output.Revision.Uid == query.Value.Uid
                && output.Revision.Generation == query.Value.Generation && output.Revision.ETag == query.ETag));
            foreach (var publication in publications)
                Assert.IsTrue(derived.Outputs.Any(output => output.Address == new ScopedResourceAddress(publication.ScopeRef, publication.Namespace,
                        publication.Kind, publication.Name)
                    && output.Revision.Uid == publication.Uid && output.Revision.Generation == publication.Generation
                    && output.Revision.ETag == publication.ETag && output.Revision.Version == publication.Version));
        }
    }

    private static async Task AssertNantesStoreReceiptAsync(BootstrapDeclarativeExecution? execution,
        IResourceStore resources, PackDeploymentService deployments, IRequestContextScopeFactory scopes,
        RequestContext actor, string archiveDigest, CancellationToken token)
    {
        Assert.IsNotNull(execution);
        var target = execution.CreatedWorkspace?.WorkspaceId ?? execution.ApprovedPlan.Target.ExistingScope?.TargetId;
        Assert.IsNotNull(target);
        var workspace = ResourceScopeRef.Workspace(target.Value);
        using var owner = scopes.Push(new RequestContext(actor.PrincipalId, actor.TenantId, target.Value));
        const string name = "nantes-metropole-alertes";
        const string bindingKind = "StoreProducerBinding";
        var action = execution.ApprovedPlan.Actions.Single(item =>
            item.Resource is { Kind: bindingKind, Name: "nantes-alerts-producer" });
        var declaration = action.Resource!.Value;
        var storeAddress = new ScopedResourceAddress(workspace, declaration.Namespace, StoreResourceKinds.Store, name);
        var producerAddress = storeAddress with { Kind = DataSourceResourceKinds.DataSource };
        var store = await resources.GetExactAsync<StoreResource>(storeAddress, token);
        var producer = await resources.GetExactAsync<DataSourceResource>(producerAddress, token);
        Assert.IsNotNull(store);
        Assert.IsNotNull(producer);
        var binding = store.Value.Producers.Single(item => item.Configuration.Producer.Address == producerAddress);
        Assert.AreNotEqual(Guid.Empty, binding.Uid);
        Assert.IsFalse(binding.AutomaticallyReserved);
        Assert.AreEqual(new StoreProducerReference(producerAddress, producer.Value.Uid, producer.Value.Generation),
            binding.Configuration.Producer);
        var model = store.Value.ModelRevisions.Single(item => item.Version == "1.0.0");
        Assert.AreEqual(model.EntitySets.Single(item => item.Name == "NantesAlerts").Uid, binding.Configuration.Scope.EntitySetUid);
        Assert.IsNotNull(binding.Configuration.Materialization);
        Assert.AreEqual(producer.Value.Definition.Dataset?.Structured?.Materialization, binding.Configuration.Materialization);

        var step = execution.Steps.Single(item => item.Id == action.Id);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State, step.Code);
        var receipt = step.Receipt;
        Assert.IsNotNull(receipt);
        Assert.AreEqual(new ScopedResourceAddress(workspace, declaration.Namespace, declaration.Kind, declaration.Name), receipt.Address);
        Assert.IsNull(receipt.Revision);
        var derived = receipt.Derived;
        Assert.IsNotNull(derived);
        Assert.AreEqual(bindingKind, derived.Kind);
        Assert.AreEqual(receipt.ActionKey, derived.NativeKey);
        Assert.AreEqual(binding.Uid, derived.OperationUid);
        Assert.IsNull(derived.RunId);
        var output = derived.Outputs.Single();
        Assert.AreEqual(storeAddress, output.Address);
        Assert.AreEqual(store.Value.Uid, output.Revision.Uid);
        Assert.AreEqual(store.Value.Generation, output.Revision.Generation);
        Assert.AreEqual(store.ETag, output.Revision.ETag);

        var storeAction = execution.ApprovedPlan.Actions.Single(item => item.Resource == storeAddress.Address);
        var original = execution.Steps.Single(item => item.Id == storeAction.Id).Receipt?.Revision;
        Assert.IsNotNull(original);
        Assert.AreEqual(store.Value.Uid, original.Uid);
        Assert.AreNotEqual(original.ETag, output.Revision.ETag);
        var pack = action.ExpectedPack;
        Assert.IsNotNull(pack);
        Assert.AreEqual(storeAction.ExpectedPack, pack);
        Assert.AreEqual(archiveDigest, pack.Selection.Archive.ArchiveDigest);
        var deployment = await deployments.GetAsync(workspace, pack.Selection.Archive.Identity, token);
        Assert.IsNotNull(deployment);
        var attempt = deployment.Value.Definition.LatestAttempt;
        Assert.AreEqual(execution.ApplicationId, attempt.ApplicationId);
        Assert.AreEqual(new PackDeploymentRelease(pack.Selection.Archive.Version, archiveDigest[7..]), attempt.Release);
        var profile = execution.ApprovedPlan.Profiles.Single(item => item.Pack == pack).Profile;
        var profileUid = attempt.Profiles.Single(item => item.Profile == profile).Uid;
        var effects = attempt.Effects.Where(item => item.Kind == PackDeploymentEffectKind.Managed && item.ProfileDeploymentUid == profileUid)
            .Select(item => item.Resource).Where(item => item.Native.Uid == store.Value.Uid
                && item.Native.ScopeRef == workspace && item.Native.Namespace == declaration.Namespace
                && item.Native.Kind == StoreResourceKinds.Store && item.Native.Name == name).ToArray();
        var originalEffect = effects.Single(item => item.Native.ETag == original.ETag);
        var bindingEffect = effects.Single(item => item.Native.ETag == store.ETag);
        Assert.AreEqual(store.Value.Generation, bindingEffect.Native.Generation);
        Assert.IsFalse(string.IsNullOrEmpty(originalEffect.MaterializationFingerprint));
        Assert.AreEqual(originalEffect.MaterializationFingerprint, bindingEffect.MaterializationFingerprint);
    }

    private static async Task ConfigureNantesNativePrerequisitesAsync(IServiceProvider native, ResourceScopeRef tenant, string ollamaProviderName, CancellationToken token)
    {
        var instance = ResourceScopeRef.Instance;
        using var system = native.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var store = native.GetRequiredService<IResourceStore>();
        await store.PutExactAsync(instance, new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = instance,
            Kind = ExtensionKinds.ExtensionRegistration,
            Metadata = new() { Name = "fixture-model-metadata" },
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Offline deterministic model inventory",
                Endpoint = new Uri("https://offline.invalid/"),
                ExpectedExtensionId = "agentstration.fixture.nantes.models"
            }
        }, null, true, token);
        var runtime = await store.GetExactAsync<RuntimeProfileResource>(new(instance, ResourceNamespace.Default,
            RuntimeProfileResourceKinds.RuntimeProfile, "maf-builtin"), token);
        Assert.IsNotNull(runtime);
        var identity = new ResourceAccessIdentity(runtime.Value.Uid, instance, runtime.Value.Namespace, runtime.Value.Kind, runtime.Value.Generation);
        var policyStore = native.GetRequiredService<IResourceAccessPolicyStore>();
        var current = await policyStore.GetAsync(identity.Uid, instance, token);
        await policyStore.PutAsync(new(identity, [.. current?.Policy.Grants ?? [],
            new(tenant, [ResourceAccessAction.Discover, ResourceAccessAction.Use], IncludeDescendants: true)]), current?.ETag, token);
        await native.GetRequiredService<ModelProviderDiscoveryLifecycle>().ProcessDueAsync(token);
        var discovery = native.GetRequiredService<ModelDiscoveryService>();
        foreach (var (providerName, model) in new[] { (ollamaProviderName, "qwen3:1.7b"), ("foundry", "fixture-tool-chat"), ("foundry", "fixture-json-classifier") })
        {
            var provider = await store.GetExactAsync<ModelProviderResource>(new(instance, ResourceNamespace.Default, ModelResourceKinds.ModelProvider,
                providerName), token);
            Assert.IsNotNull(provider);
            var observation = await native.GetRequiredService<ModelProviderDiscoveryState>().ReadAsync(provider.Value, token);
            Assert.AreEqual("available", observation.Health);
            Assert.IsNotNull(await discovery.FindAsync(provider.Value.Uid, model, token));
        }
    }

    private sealed class NantesModelInventory(TestContext testContext) : IModelProviderDiscovery, IModelProviderCapabilitiesResolver
    {
        private readonly ConcurrentQueue<string> calls = new();

        public int CallCount => calls.Count;
        public string ProviderType => AepModelProvider.AdapterType;

        public void AssertOnlyCalledSince(int before, string expectedProvider, string phase)
        {
            var observed = calls.ToArray()[before..];
            Assert.IsTrue(observed.All(provider => provider == expectedProvider),
                $"{phase} contacted an inactive provider. Expected only {expectedProvider}, observed {string.Join(", ", observed)}.");
            testContext.WriteLine($"{phase} model-provider calls={observed.Length}, inactive provider calls=0.");
        }

        public ValueTask<ModelProviderHealth> GetHealthAsync(ModelProviderConfiguration provider, CancellationToken cancellationToken)
        {
            calls.Enqueue(provider.Name);
            return ValueTask.FromResult(new ModelProviderHealth("available"));
        }

        public ValueTask<IReadOnlyList<DiscoveredModel>> ListModelsAsync(ModelProviderConfiguration provider, CancellationToken cancellationToken)
        {
            calls.Enqueue(provider.Name);
            var models = provider.Name switch
            {
                "bootstrap-ollama" or "nantes-ollama" => new[] { "qwen3:1.7b" },
                "foundry" => new[] { "fixture-tool-chat", "fixture-json-classifier" },
                _ => throw new AssertFailedException("Unexpected provider in the Nantes offline inventory fixture.")
            };
            var specification = new ModelSpecification
            {
                Input = [ModelContentType.Text],
                Output = [ModelContentType.Text],
                Features = new()
                {
                    Streaming = new() { Support = ModelFeatureSupport.Native },
                    Tools = new()
                    {
                        Support = ModelFeatureSupport.Native,
                        Modes = new Dictionary<ModelToolMode, ModelToolModeSpecification>
                        { [ModelToolMode.Function] = new() }
                    },
                    StructuredOutput = new()
                    {
                        Support = ModelFeatureSupport.Native,
                        Formats = new Dictionary<ModelStructuredOutputFormat, ModelStructuredOutputFormatSpecification>
                        { [ModelStructuredOutputFormat.JsonObject] = new(), [ModelStructuredOutputFormat.JsonSchema] = new() }
                    }
                }
            };
            return ValueTask.FromResult<IReadOnlyList<DiscoveredModel>>(
                models.Select(model => new DiscoveredModel(model, model, "available", specification)).ToArray());
        }

        public ValueTask<ResolvedModelProviderCapabilities> ResolveCapabilitiesAsync(ModelProviderConfiguration provider,
            ModelDeploymentConfiguration deployment, CancellationToken cancellationToken)
        {
            calls.Enqueue(provider.Name);
            var capabilities = new AgentRuntimeCapabilities
            {
                Streaming = new(CapabilitySupport.Native),
                StructuredOutput = new(CapabilitySupport.Native),
                Tools = new(CapabilitySupport.Native)
            };
            return ValueTask.FromResult(new ResolvedModelProviderCapabilities(capabilities, capabilities, capabilities));
        }
    }

    private void ReportPlan(string name, BootstrapCompositionPreview preview)
    {
        var plan = preview.DeclarativePlan!;
        TestContext.WriteLine($"{name} CanApprove={plan.CanApprove}, CanApply={preview.CanApply}, actions={plan.Actions.Count}, issues={plan.Issues.Count}, native rows={preview.Resources.Count}.");
        foreach (var issue in plan.Issues)
            TestContext.WriteLine($"Plan issue: {issue.Code} {issue.ActionId}");
        foreach (var issue in preview.Composition?.Dependencies?.Issues ?? [])
            TestContext.WriteLine($"Graph issue: {issue.Code} {issue.Resource.Kind}/{issue.Resource.Name} {issue.TargetKind} {issue.Requirement} {issue.SourceField}");
        foreach (var resource in preview.Resources.Where(resource => resource.Disposition == BootstrapResourceDisposition.Invalid))
            TestContext.WriteLine($"Native issue: {resource.Kind}/{resource.Name} {resource.Message}");
    }

    private sealed class NoNantesNetwork(IServiceProvider services) : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            builder.PrimaryHandler = new NoNantesNetworkMessageHandler(services.GetService<NantesOfflineStorageProtocol>(),
                services.GetService<NantesOfflineHindsightTransport>(), services.GetService<NantesCorpusFixture>());
        };
    }

    private sealed class NoNantesNetworkMessageHandler(NantesOfflineStorageProtocol? storage,
        NantesOfflineHindsightTransport? hindsight, NantesCorpusFixture? corpus) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            (hindsight is null ? null : await hindsight.RespondAsync(request, cancellationToken))
            ?? (storage is null ? null : await storage.RespondAsync(request, cancellationToken))
            ?? (corpus is null ? null : await corpus.RespondAsync(request, cancellationToken))
            ?? throw new HttpRequestException("Outbound HTTP is disabled in this Nantes qualification fixture.");
    }
}
