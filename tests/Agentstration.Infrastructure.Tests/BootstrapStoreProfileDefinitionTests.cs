using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapStoreProfileDefinitionTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Default;
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SQLitePlanKeepsDraftAndExplicitPublicationAsSeparateRecoverableEffects()
    {
        var root = Directory.CreateTempSubdirectory("bootstrap-store-profile-");
        var token = TestContext.CancellationToken;
        var clock = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
        try
        {
            await WriteProfileAsync(root, "planned-notes", "notes-backend", publish: false, token);
            await WriteProfileAsync(root, "missing-storage", "unavailable-backend", publish: false, token);
            await WriteProfileAsync(root, "combined-publication", "notes-backend", publish: true, token);
            await using var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock);
            var resources = host.GetRequiredService<IResourceStore>();
            await resources.InitializeAsync(token);
            var context = host.GetRequiredService<CurrentRequestContext>();
            using var system = context.PushSystem();
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            var scopes = host.GetRequiredService<IResourceScopeResolver>();
            var identities = host.GetRequiredService<IIdentityStore>();
            var audit = Mock.Of<ISecurityAuditWriter>();
            var actor = Guid.NewGuid();
            var platform = new Mock<IPlatformAuthorizationService>(MockBehavior.Strict);
            platform.Setup(value => value.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var authorization = Mock.Of<IAuthorizationService>();
            var writes = new ResourceScopeOperationService(context, context, authorization, platform.Object, identities, scopes);
            var access = new ResourceAccessPolicyService(new ResourceIdentityCatalog(resources, []),
                host.GetRequiredService<IResourceAccessPolicyStore>(), scopes, writes, audit);
            var uses = new DescendantResourceUseAuthorizer(scopes);
            var availability = new StorageTypeAvailabilityProvider(resources, context);
            var types = new StorageTypeManagementService(resources, writes, uses, governance, availability, context, access, context);
            await new StoragePlatformResourceProvisioner(types, governance).EnsureAsync(token);
            var builtIn = (await types.GetExactAsync(Owner, Namespace, StoragePlatformResourceProvisioner.LocalTypeName, token))!.Value;
            var version = builtIn.Definition.Versions.Single();
            var storage = new StorageManagementService(resources, writes, uses, access, null!, availability, [], context,
                authorization, platform.Object, clock, [new LocalStorageDefinitionValidator()]);
            var savedStorage = await storage.CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StorageResourceKinds.Storage,
                ScopeRef = Owner,
                Metadata = new() { Name = "notes-backend" },
                Definition = new()
                {
                    DisplayName = "Local notes",
                    Type = new()
                    {
                        Type = new(builtIn.Name, Owner, Namespace),
                        TypeUid = builtIn.Uid,
                        Version = version.Version,
                        SchemaDigest = version.SchemaDigest,
                        ContractDigest = version.ContractDigest
                    },
                    Configuration = JsonSerializer.SerializeToElement(new { }),
                    Envelope = JsonSerializer.SerializeToElement(new { })
                }
            }, token);
            var storageAddress = new ScopedResourceAddress(Owner, Namespace, savedStorage.Value.Kind, savedStorage.Value.Name);
            var implementations = new StoreProfileImplementationResolver(resources, context, null!, null!);
            var profiles = new StoreProfileManagementService(resources, writes, access, storage, null!, implementations, clock);
            var native = new BootstrapExistingDependencyResolver(resources, access, uses, Mock.Of<IResourceManifestBindingReferenceResolver>(),
                host.GetRequiredService<IAgentResourceQueries>(), profiles);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agentstration:Bootstrap:Path"] = root.FullName
            }).Build();
            var catalog = new BootstrapProfileCatalog(configuration, Mock.Of<IHostEnvironment>());
            var composition = new BootstrapCompositionLoader(catalog,
                (_, _, _) => throw new AssertFailedException("The selected profiles are local."),
                (_, _, _) => throw new AssertFailedException("The selected profiles have no catalogue units."),
                new(new ResourceManifestCatalogReader([])), dependencies: new(scopes, native));
            var bootstrap = new DeclarativeBootstrapService(configuration, catalog,
                [new StoreProfileBootstrapResourceHandler(profiles, storage, resources)], NullLogger<DeclarativeBootstrapService>.Instance,
                governance: governance, compositions: composition);
            var management = new BootstrapProfileManagementService(catalog, null!, bootstrap, identities, platform.Object, context,
                resources, audit, clock, new(), planDependencyReader: native, planStoreProfiles: profiles, planGovernance: governance);

            var missing = await SelectionAsync("missing-storage");
            var missingPlan = (await management.PreviewAsync(missing, actor, token)).DeclarativePlan!;
            Assert.IsFalse(missingPlan.CanApprove);
            Assert.IsTrue(missingPlan.Issues.Any(issue => issue.Code == "reference-unavailable"));
            var combined = await SelectionAsync("combined-publication");
            var combinedPlan = (await management.PreviewAsync(combined, actor, token)).DeclarativePlan!;
            Assert.IsFalse(combinedPlan.CanApprove);
            Assert.IsTrue(combinedPlan.Issues.Any(issue => issue.Code == BootstrapResourceDependencyFamilies.CombinedStoreProfilePublication));
            await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
                management.StartAsync(Request(combined, combinedPlan), actor, token));
            Assert.IsEmpty(await resources.ListExactAsync<StoreProfileDefinitionResource>(Owner, StoreProfileKinds.Definition, 0, 10, token));
            Assert.IsEmpty(await resources.ListExactAsync<BootstrapApplicationResource>(Owner, BootstrapKinds.BootstrapApplication, 0, 10, token));

            var draft = await SelectionAsync("planned-notes");
            var plan = (await management.PreviewAsync(draft, actor, token)).DeclarativePlan!;
            Assert.IsTrue(plan.CanApprove, string.Join(',', plan.Issues.Select(issue => issue.Code)));
            var retainStorage = plan.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Retain);
            var createProfile = plan.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Create);
            Assert.AreEqual(storageAddress.Address, retainStorage.Resource);
            Assert.AreEqual(savedStorage.Value.Uid, retainStorage.ExpectedRevision?.Uid);
            Assert.AreEqual(savedStorage.Value.Generation, retainStorage.ExpectedRevision?.Generation);
            Assert.AreEqual(savedStorage.ETag, retainStorage.ExpectedRevision?.ETag);
            CollectionAssert.AreEqual(new[] { retainStorage.Id }, createProfile.DependsOn.ToArray());
            var request = Request(draft, plan);
            var accepted = await management.StartAsync(request, actor, token);
            Assert.IsTrue(await management.ProcessNextAsync(token));
            Assert.IsTrue(await management.ProcessNextAsync(token));
            Assert.IsFalse(await management.ProcessNextAsync(token));

            await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock);
            using var reopenedContext = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
            var reopenedStore = reopened.GetRequiredService<IResourceStore>();
            var profileAddress = new ScopedResourceAddress(Owner, Namespace, StoreProfileKinds.Definition, "planned-notes");
            var stored = await reopenedStore.GetExactAsync<StoreProfileDefinitionResource>(profileAddress, token);
            Assert.IsNotNull(stored);
            Assert.AreEqual(new StorageRevisionReference(storageAddress, savedStorage.Value.Uid, savedStorage.Value.Generation,
                StorageDigests.Binding(savedStorage.Value.Definition)), stored.Value.Definition.Storage);
            Assert.AreEqual(accepted.Uid, (await management.StartAsync(request, actor, token)).Uid);
            var journal = await management.GetApplicationAsync(accepted.Name, actor, token);
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, journal!.Definition.Status, journal.Definition.Error);
            var steps = journal.Definition.DeclarativeExecution!.Steps;
            var retained = steps.Single(step => step.Id == retainStorage.Id);
            Assert.AreEqual(BootstrapDeclarativeStepState.Retained, retained.State);
            Assert.AreEqual(retainStorage.ExpectedRevision, retained.Receipt?.Revision);
            Assert.AreEqual(savedStorage.ETag, (await reopenedStore.GetExactAsync<StorageResource>(storageAddress, token))?.ETag);
            var committed = steps.Single(step => step.Id == createProfile.Id);
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, committed.State);
            Assert.AreEqual(journal.Definition.DeclarativeExecution.ApplicationId, stored.Value.Governance.AppliedBy?.ApplicationId);
            Assert.AreEqual(stored.Value.Uid, committed.Receipt?.Revision?.Uid);
            Assert.AreEqual(stored.ETag, committed.Receipt?.Revision?.ETag);
            Assert.IsEmpty(await reopenedStore.ListExactAsync<StoreProfileVersionResource>(Owner, StoreProfileKinds.Version, 0, 10, token));
            var replay = (await management.PreviewAsync(draft, actor, token)).DeclarativePlan!;
            Assert.IsTrue(replay.CanApprove, string.Join(',', replay.Issues.Select(issue => issue.Code)));
            var keep = replay.Actions.Single(action => action.Resource == profileAddress.Address);
            Assert.AreEqual(BootstrapDeclarativeActionKind.Retain, keep.Kind);
            var replayedRevision = keep.ExpectedRevision;
            Assert.IsNotNull(replayedRevision);
            Assert.AreEqual(stored.Value.Uid, replayedRevision.Uid);
            Assert.AreEqual(stored.Value.Generation, replayedRevision.Generation);
            Assert.AreEqual(stored.ETag, replayedRevision.ETag);

            var publication = PublicationSelection("1.0.0");
            var approvedPublication = (await management.PreviewAsync(publication, actor, token)).DeclarativePlan!;
            Assert.IsTrue(approvedPublication.CanApprove);
            var publicationAction = approvedPublication.Actions.Single();
            var publicationProof = publicationAction.StoreProfilePublication!;
            Assert.AreEqual(stored.ETag, publicationProof.Draft.ETag);
            Assert.IsEmpty(await reopenedStore.ListExactAsync<StoreProfileVersionResource>(Owner, StoreProfileKinds.Version, 0, 10, token));
            var acceptedPublication = await management.StartAsync(Request(publication, approvedPublication), actor, token);
            Assert.IsTrue(await management.ProcessNextAsync(token));
            var published = await profiles.GetVersionAsync(Owner, Namespace, profileAddress.Name, "1.0.0", token);
            var completedPublication = (await management.GetApplicationAsync(acceptedPublication.Name, actor, token))!.Definition;
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, completedPublication.Status, completedPublication.Error);
            Assert.AreEqual(published.Value.Uid, completedPublication.DeclarativeExecution!.Steps.Single().Receipt?.Revision?.Uid);
            Assert.AreEqual(publicationProof.Digest, published.Value.Digest);
            Assert.AreEqual(stored.ETag, (await profiles.GetAsync(Owner, Namespace, profileAddress.Name, token)).ETag);
            var alreadyPublished = (await management.PreviewAsync(publication, actor, token)).DeclarativePlan!;
            Assert.IsFalse(alreadyPublished.CanApprove);
            Assert.IsTrue(alreadyPublished.Issues.Any(issue => issue.Code == "bootstrap_store_profile_publication_exists"));

            var nextPublication = PublicationSelection("1.1.0");
            var nextPlan = (await management.PreviewAsync(nextPublication, actor, token)).DeclarativePlan!;
            var nextAction = nextPlan.Actions.Single();
            var nextRequest = Request(nextPublication, nextPlan);
            var pending = await management.StartAsync(nextRequest, actor, token);
            var running = BootstrapDeclarativeJournal.Claim(pending.Definition.DeclarativeExecution!, "departed-worker",
                clock.GetUtcNow(), TimeSpan.FromSeconds(30));
            running = BootstrapDeclarativeJournal.Begin(running, running.Lease!, nextAction.Id, clock.GetUtcNow());
            await resources.PutExactAsync(Owner, pending with
            {
                Generation = checked(pending.Generation + 1),
                Definition = pending.Definition with { DeclarativeExecution = running }
            }, pending.ETag, false, token);
            var nextProof = nextAction.StoreProfilePublication!;
            var nextAddress = new ScopedResourceAddress(Owner, nextAction.Resource!.Value.Namespace, nextAction.Resource.Value.Kind, nextAction.Resource.Value.Name);
            var appliedBy = new ResourceBootstrapApplication("store-profile-publication", "Store profile publication",
                nextProof.Version, running.ApplicationId, Owner, profileAddress.Name);
            StoredResource<StoreProfileVersionResource> nativePublication;
            using (governance.PushBootstrap(appliedBy,
                       (kind, ns, name, _) => kind == nextAddress.Kind && ns == nextAddress.Namespace && name == nextAddress.Name,
                       (_, _, _, _, _) => { }))
                nativePublication = await profiles.PublishApprovedAsync(profileAddress,
                    new(nextAddress, nextProof.Draft.Uid, nextProof.Draft.Generation!.Value, nextProof.Draft.ETag!,
                        nextProof.Version, nextProof.Digest), token);
            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.IsTrue(await management.ProcessNextAsync(token));
            var recovered = (await management.GetApplicationAsync(pending.Name, actor, token))!.Definition;
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, recovered.Status, recovered.Error);
            var recoveredStep = recovered.DeclarativeExecution!.Steps.Single();
            Assert.AreEqual(1, recoveredStep.Attempts);
            Assert.AreEqual(nativePublication.Value.Uid, recoveredStep.Receipt?.Revision?.Uid);
            Assert.AreEqual(nativePublication.ETag, recoveredStep.Receipt?.Revision?.ETag);
            Assert.AreEqual(stored.ETag, (await profiles.GetAsync(Owner, Namespace, profileAddress.Name, token)).ETag);

            var publications = await reopenedStore.ListExactAsync<StoreProfileVersionResource>(Owner, StoreProfileKinds.Version, 0, 10, token);
            Assert.HasCount(2, publications);
            var drifted = PublicationSelection("2.0.0");
            var stalePlan = (await management.PreviewAsync(drifted, actor, token)).DeclarativePlan!;
            await profiles.UpdateAsync(Owner, Namespace, profileAddress.Name, stored.Value.Definition with { DisplayName = "Revised notes" }, stored.ETag, token);
            var stale = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
                management.StartAsync(Request(drifted, stalePlan), actor, token));
            Assert.AreEqual("bootstrap_plan_approval_stale", stale.Message);
            Assert.HasCount(2, await reopenedStore.ListExactAsync<StoreProfileVersionResource>(Owner, StoreProfileKinds.Version, 0, 10, token));

            BootstrapProfileSelection PublicationSelection(string number) => new([])
            {
                DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1)
                {
                    PublishStoreProfile = new(profileAddress, stored.Value.Uid, number)
                }
            };

            async Task<BootstrapProfileSelection> SelectionAsync(string name)
            {
                var summary = (await catalog.LoadAsync([name], token)).Single().Summary;
                return new([])
                {
                    Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance,
                        [new(summary.Version, summary.Digest, LocalProfile: name)], []),
                    DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1)
                };
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static ApplyBootstrapProfilesRequest Request(BootstrapProfileSelection selection, BootstrapDeclarativePlan plan) =>
        new([], plan.Fingerprint, RequestId: Guid.NewGuid())
        { Composition = selection.Composition, DeclarativePlanOptions = selection.DeclarativePlanOptions };

    private static async Task WriteProfileAsync(DirectoryInfo root, string name, string storage, bool publish, CancellationToken token)
    {
        var directory = root.CreateSubdirectory(name).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, "profile.yaml"), $$"""
            apiVersion: agentstration.io/v1
            kind: BootstrapProfile
            metadata: { name: {{name}} }
            definition: { version: 1.0.0, targetScope: instance }
            """, token);
        var source = $$"""
            apiVersion: agentstration.io/v1
            kind: StoreProfileDefinition
            metadata: { name: {{name}} }
            definition:
              displayName: Store profile draft
              storage: { name: {{storage}} }
              storeType: local-content
              storeTypeVersion: 1.0.0
              options: {}
              operations:
                - { operation: store.ensure, profile: asc.store/1, profileVersion: 1.0.0 }
            """;
        await File.WriteAllTextAsync(Path.Combine(directory, "store-profile.yaml"), publish ? source + "\n  publish: 1.0.0" : source, token);
    }
}
