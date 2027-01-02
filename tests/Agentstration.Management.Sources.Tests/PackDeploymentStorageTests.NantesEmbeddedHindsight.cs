using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Extensions.Hindsight;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private const string NantesHindsightCatalogueVersion = "1.2.0";
    private const string NantesHindsightIndexDigest = "sha256:5ae1772ea90a579e90a2963efd2125d7655bbce29e42fb37836d88edf942d95b";

    private async Task<StoredResource<StoreProfileVersionResource>> ProvisionEmbeddedNantesHindsightAsync(IServiceProvider native,
        ResourceScopeRef tenant, RequestContext actor, CancellationToken token)
    {
        var instance = ResourceScopeRef.Instance;
        var ns = ResourceNamespace.Default;
        var store = native.GetRequiredService<IResourceStore>();
        var context = native.GetRequiredService<IRequestContextScopeFactory>();
        using var system = context.PushSystem();
        var transport = native.GetRequiredService<NantesOfflineHindsightTransport>();
        var extension = transport.Manifest.Extension;
        var extensionNamespace = ResourceNamespace.Parse(HindsightContracts.Id);
        var installationId = Guid.NewGuid();
        var enrollment = native.GetRequiredService<AepEnrollmentService>();
        await enrollment.AnnounceAsync(new(installationId, extension, transport.Endpoint,
            new(transport.Endpoint, AepEnrollmentProtocol.PairingPath)), token);
        await enrollment.AssignEnrollmentOnlyAsync(actor, installationId, instance, token);
        var code = await enrollment.RotateAsync(actor, installationId, token);
        var credential = await enrollment.ClaimAsync(new(installationId, installationId, code.Code), token);
        transport.EnrollmentAccessToken = credential.AccessToken;
        Assert.AreEqual("available", (await enrollment.ReadyAsync(new(installationId, installationId, credential.CompletionToken), token)).State);

        var enrolled = await store.GetExactAsync<AepEnrollmentRequestResource>(new(instance, ns,
            ExtensionKinds.AepEnrollmentRequest, installationId.ToString("N")), token);
        Assert.IsNotNull(enrolled);
        Assert.AreEqual(AepEnrollmentState.Available, enrolled.Value.Definition.State);
        Assert.AreEqual(AepEnrollmentProvisioningState.NotRequested, enrolled.Value.Definition.ProvisioningState);
        var registrationName = enrolled.Value.Definition.RegistrationName;
        Assert.IsNotNull(registrationName);
        var registration = await store.GetExactAsync<ExtensionRegistrationResource>(new(instance, ns,
            ExtensionKinds.ExtensionRegistration, registrationName), token);
        Assert.IsNotNull(registration);
        Assert.IsNull(await store.GetExactAsync<ConnectedServiceTypeResource>(new(instance, extensionNamespace,
            ConnectedServiceResourceKinds.ConnectedServiceType, HindsightContracts.Service.Id), token));
        Assert.IsNull(await store.GetExactAsync<StorageTypeResource>(new(instance, extensionNamespace,
            StorageResourceKinds.StorageType, HindsightContracts.StorageTypeId), token));
        Assert.IsNull(await store.GetExactAsync<ToolProviderResource>(new(instance, ns,
            ToolResourceKinds.ToolProvider, registrationName), token));
        TestContext.WriteLine("Hindsight enrollment established authenticated technical trust with no type or Tool provisioning.");

        var transportCredential = registration.Value.Definition.Credential;
        Assert.IsNotNull(transportCredential);
        using (context.Push(actor))
            Assert.IsNull(await store.GetExactAsync<SecretResource>(new(instance, ns,
                SecretResourceKinds.Secret, transportCredential.Name), token));
        var secrets = native.GetRequiredService<SecretManagementService>();
        var downstreamToken = await CreateDownstreamSecretAsync();
        var pin = new BootstrapAepInstallationPin(extension.Id, extension.Version, installationId,
            new(registration.Value.Uid, registration.Value.Generation, registration.ETag),
            new(enrolled.Value.Uid, enrolled.Value.Generation, enrolled.ETag));

        var reader = native.GetRequiredService<AepDeclarativeCatalogueReader>();
        var overview = await reader.BrowseAsync(new() { Id = extension.Id, InstanceId = installationId }, instance, token);
        Assert.IsNotNull(overview);
        Assert.AreEqual(pin.Registration.Uid, overview.Installation.RegistrationUid);
        Assert.AreEqual(pin.Registration.ETag, overview.Installation.RegistrationETag);
        Assert.AreEqual(pin.Enrollment.Uid, overview.Installation.EnrollmentUid);
        Assert.AreEqual(pin.Enrollment.ETag, overview.Installation.EnrollmentETag);
        var release = overview.Catalogues.Catalogues.Single(value => value.Namespace == "hindsight" && value.Version == NantesHindsightCatalogueVersion);
        Assert.AreEqual("catalogue.json", release.ManifestIndex?.Path);
        Assert.AreEqual(NantesHindsightIndexDigest, release.ManifestIndex?.Digest);
        var releaseDigest = AepDeclarativeCatalogueProtocol.ReleaseDigest(release);
        var selection = new AepCatalogueSelection(overview.Installation, release.Namespace, release.Version, releaseDigest);
        var cataloguePin = new BootstrapAepCataloguePin(pin, release.Namespace, release.Version, releaseDigest);
        var summary = release.Profiles.Single(value =>
            value.Name == NantesHindsightProfile && value.Version == NantesHindsightVersion && value.Locale == "neutral");
        var profile = await reader.ReadProfileAsync(selection, new(summary.Name, summary.Version, summary.Locale, summary.Digest), token);
        var manifests = reader.OpenManifestCatalogue(selection);
        var index = await manifests.BrowseAsync(token);
        Assert.HasCount(5, index.Entries);
        Assert.AreEqual(NantesHindsightIndexDigest, index.Pin.IndexDigest);
        foreach (var entry in index.Entries)
        {
            var verified = await manifests.GetAsync(index.Pin, entry.Identity, token);
            Assert.AreEqual(entry.ContentDigest, verified.Entry.ContentDigest);
        }
        TestContext.WriteLine("The exact enrolled Hindsight installation served the embedded 1.2.0 index, five entries and memory profile.");
        var connectionPin = UnitPin(ConnectedServiceResourceKinds.ConnectedService);
        var serviceTypePin = UnitPin(ConnectedServiceResourceKinds.ConnectedServiceType);
        BootstrapUnitBindingSelections[] bindings =
        [
            new(connectionPin,
            [
                new("endpoint", new(Literal: JsonSerializer.SerializeToElement("http://127.0.0.1:9/"))),
                new("token", new(Reference: new(instance, ns, SecretResourceKinds.Secret, downstreamToken.Name)))
            ])
        ];
        var minimal = await ExecuteNantesHindsightPlanAsync(native, new([])
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance, [], [connectionPin], bindings)
            { DependencyCandidates = [serviceTypePin] },
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.DependenciesOnly, 2)
        }, actor.PrincipalId, token);
        CollectionAssert.AreEquivalent(new[] { ConnectedServiceResourceKinds.ConnectedServiceType, ConnectedServiceResourceKinds.ConnectedService },
            minimal.ApprovedPlan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Create)
                .Select(action => action.Resource?.Kind).ToArray());
        var typeCreation = minimal.ApprovedPlan.Actions.Single(action => action.Resource?.Kind == ConnectedServiceResourceKinds.ConnectedServiceType);
        var connectionCreation = minimal.ApprovedPlan.Actions.Single(action => action.Resource?.Kind == ConnectedServiceResourceKinds.ConnectedService);
        Assert.Contains(typeCreation.Id, connectionCreation.DependsOn);
        Assert.IsTrue(connectionCreation.Deferred);
        var minimalReceipts = minimal.Steps.Where(step => step.State == BootstrapDeclarativeStepState.Committed)
            .Select(step => step.Receipt!).ToArray();
        Assert.HasCount(2, minimalReceipts);
        Assert.IsNull(await store.GetExactAsync<StorageResource>(new(instance, ns, StorageResourceKinds.Storage, "hindsight-development"), token));
        Assert.IsNull(await store.GetExactAsync<StoreProfileDefinitionResource>(new(instance, ns,
            StoreProfileKinds.Definition, NantesHindsightProfile), token));
        TestContext.WriteLine("The two-effect Hindsight dependency-only plan created the connection and only its exact type prerequisite.");
        var pinned = new BootstrapPinnedProfile(summary.Version, profile.Profile.Digest)
        {
            Aep = new(cataloguePin, summary.Name, summary.Version, summary.Locale, summary.Digest)
        };
        var catalogue = await ExecuteNantesHindsightPlanAsync(native, new([])
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance, [pinned], [], bindings),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 3)
        }, actor.PrincipalId, token);
        Assert.HasCount(3, catalogue.ApprovedPlan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Create));
        var retainedConnection = catalogue.ApprovedPlan.Actions.Single(action => action.Id == connectionCreation.Id);
        Assert.AreEqual(BootstrapDeclarativeActionKind.Retain, retainedConnection.Kind);
        Assert.IsFalse(retainedConnection.Deferred);
        Assert.HasCount(3, catalogue.Steps.Where(step => step.State == BootstrapDeclarativeStepState.Committed
            && step.Receipt?.Address?.ScopeRef == instance));
        var retainedSteps = catalogue.Steps.Where(step => step.State == BootstrapDeclarativeStepState.Retained).ToArray();
        Assert.HasCount(3, retainedSteps);
        foreach (var original in minimalReceipts)
            Assert.AreEqual(original.Revision, retainedSteps.Single(step => step.Receipt?.Address == original.Address).Receipt?.Revision);
        var retained = retainedSteps.Single(step => step.Receipt?.Address == new ScopedResourceAddress(instance, ns, downstreamToken.Kind, downstreamToken.Name));
        Assert.AreEqual(downstreamToken.Uid, retained.Receipt?.Revision?.Uid);
        Assert.AreEqual(downstreamToken.Generation, retained.Receipt?.Revision?.Generation);
        TestContext.WriteLine("The complete Hindsight profile added three roots and retained the exact connection, service type and Instance Secret.");
        var connectedType = await GetAndGrantAsync<ConnectedServiceTypeResource>(ConnectedServiceResourceKinds.ConnectedServiceType,
            extensionNamespace, HindsightContracts.Service.Id);
        var storageType = await GetAndGrantAsync<StorageTypeResource>(StorageResourceKinds.StorageType,
            extensionNamespace, HindsightContracts.StorageTypeId);
        Assert.AreEqual(ResourceManagementAuthorityKind.ExtensionInstallation, connectedType.Governance.ManagedBy?.Kind);
        Assert.AreEqual(connectedType.Governance.ManagedBy, storageType.Governance.ManagedBy);
        _ = await GetAndGrantAsync<ConnectedServiceResource>(ConnectedServiceResourceKinds.ConnectedService, ns, "hindsight-development");
        _ = await GetAndGrantAsync<StorageResource>(StorageResourceKinds.Storage, ns, "hindsight-development");
        var draft = await GetAndGrantAsync<StoreProfileDefinitionResource>(StoreProfileKinds.Definition, ns, NantesHindsightProfile);
        await GrantNantesHindsightUseAsync(native, tenant, registration.Value, token);

        foreach (var operation in new[] { HindsightContracts.Recall, HindsightContracts.Retain })
        {
            var address = new ScopedResourceAddress(instance, ns, ToolResourceKinds.Tool,
                ToolManagementService.ToolResourceName(registration.Value.Name, operation));
            Assert.IsNull(await store.GetExactAsync<ToolResource>(address, token));
            var materialization = await ExecuteNantesHindsightPlanAsync(native, new([])
            {
                DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 2)
                {
                    MaterializeAepTool = new(pin, operation)
                }
            }, actor.PrincipalId, token);
            var tool = await store.GetExactAsync<ToolResource>(address, token);
            Assert.IsNotNull(tool);
            Assert.IsFalse(tool.Value.Definition.Enabled);
            var receipt = materialization.Steps.Single(step => step.Receipt?.Address == address);
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, receipt.State);
            Assert.AreEqual(tool.Value.Uid, receipt.Receipt?.Revision?.Uid);
            Assert.AreEqual(tool.ETag, receipt.Receipt?.Revision?.ETag);
            TestContext.WriteLine($"Bootstrap materialized the exact disabled Hindsight {operation} Tool.");
        }
        return await PublishAndActivateNantesHindsightAsync(native, tenant, actor.PrincipalId, registration.Value, draft, token);

        BootstrapCatalogUnitPin UnitPin(string kind)
        {
            var entry = index.Entries.Single(candidate => candidate.Identity.Kind == kind);
            return new(new(index.Pin.Identity, entry.Identity), index.Pin.IndexDigest, entry.ContentDigest, entry.CanonicalDigest) { Aep = cataloguePin };
        }

        async Task<SecretResource> CreateDownstreamSecretAsync()
        {
            const string name = NantesHindsightRegistration;
            var vault = await secrets.CreateVaultAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Vault,
                ScopeRef = instance,
                Metadata = new() { Name = name },
                Definition = new() { DisplayName = name, ProviderType = "nantes-offline" }
            }, token);
            return (await secrets.CreateSecretAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Secret,
                ScopeRef = instance,
                Metadata = new() { Name = name },
                Definition = new() { DisplayName = name, Vault = new(vault.Value.Name, instance, ns), Key = "token" }
            }, token)).Value;
        }

        async Task<T> GetAndGrantAsync<T>(string kind, ResourceNamespace resourceNamespace, string name) where T : Resource
        {
            var address = new ScopedResourceAddress(instance, resourceNamespace, kind, name);
            var stored = await store.GetExactAsync<T>(address, token);
            var receipt = catalogue.Steps.Single(step => step.Receipt?.Address == address).Receipt!.Revision;
            Assert.IsNotNull(stored);
            Assert.AreEqual(stored.Value.Uid, receipt?.Uid);
            Assert.AreEqual(stored.Value.Generation, receipt?.Generation);
            Assert.AreEqual(stored.ETag, receipt?.ETag);
            await GrantNantesHindsightUseAsync(native, tenant, stored.Value, token);
            Assert.AreEqual(stored.ETag, (await store.GetExactAsync<T>(address, token))?.ETag);
            return stored.Value;
        }
    }

    private static Task<(RequestContext A, RequestContext B)> CreateNantesReadersAsync(IServiceProvider native,
        Guid tenantId, Guid workspaceA, Guid workspaceB, CancellationToken token, bool runCorpus = false) =>
        CreateNantesWorkspaceActorsAsync(native, tenantId, workspaceA, workspaceB, "reader", runCorpus
            ? [AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.RunsRead, AuthorizationPermissions.RunsExecute]
            : [AuthorizationPermissions.ResourcesRead], token);

    private static async Task<(RequestContext A, RequestContext B)> CreateNantesWorkspaceActorsAsync(IServiceProvider native,
        Guid tenantId, Guid workspaceA, Guid workspaceB, string roleName, IReadOnlyCollection<string> permissions, CancellationToken token)
    {
        var identities = native.GetRequiredService<IIdentityStore>();
        using var system = native.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var role = new RoleDefinition(Guid.NewGuid(), $"nantes-{roleName}", $"Nantes {roleName}", permissions, false);
        await identities.AddRoleDefinitionAsync(role, token);
        return (await CreateActorAsync($"Nantes A {roleName}", workspaceA), await CreateActorAsync($"Nantes B {roleName}", workspaceB));

        async Task<RequestContext> CreateActorAsync(string name, Guid workspaceId)
        {
            var createdAt = DateTimeOffset.UnixEpoch;
            var principal = new Principal(Guid.NewGuid(), PrincipalKind.Human, name, null, PrincipalStatus.Active, createdAt);
            await identities.AddPrincipalAsync(principal, token);
            await identities.AddMembershipAsync(new(Guid.NewGuid(), tenantId, principal.Id, MembershipStatus.Active, createdAt), token);
            await identities.AddWorkspaceMembershipAsync(new(Guid.NewGuid(), workspaceId, principal.Id, MembershipStatus.Active, createdAt), token);
            await identities.AddRoleAssignmentAsync(new(Guid.NewGuid(), tenantId, principal.Id, PrincipalType.User, role.Id,
                AuthorizationScopes.Workspace(workspaceId)), token);
            return new(principal.Id, tenantId, workspaceId);
        }
    }

    private async Task AssertEmbeddedNantesCompletionAsync(BootstrapDeclarativeExecution execution, StoreProfileVersionResource hindsight,
        IResourceStore store, IServiceProvider native, RequestContext reader, Guid siblingWorkspaceId, CancellationToken token)
    {
        var workspaceId = execution.CreatedWorkspace?.WorkspaceId ?? execution.ApprovedPlan.Target.ExistingScope?.TargetId;
        Assert.IsNotNull(workspaceId);
        Assert.AreEqual(reader.WorkspaceId, workspaceId.Value);
        var workspace = ResourceScopeRef.Workspace(reader.WorkspaceId);
        var sibling = ResourceScopeRef.Workspace(siblingWorkspaceId);
        var authorization = native.GetRequiredService<IAuthorizationService>();
        await authorization.EnsurePermissionAsync(reader, AuthorizationPermissions.ResourcesRead, token);
        Assert.IsFalse(await authorization.HasPermissionAsync(reader with { WorkspaceId = siblingWorkspaceId }, AuthorizationPermissions.ResourcesRead, token));
        using var owner = native.GetRequiredService<IRequestContextScopeFactory>().Push(reader);
        var agentAction = execution.ApprovedPlan.Actions.Single(action => action.Resource is { Kind: AgentResourceKinds.Agent, Name: "nantes-veille-memoire" });
        var agentStep = execution.Steps.Single(step => step.Id == agentAction.Id);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, agentStep.State, agentStep.Code);
        var agentName = agentAction.Resource!.Value;
        var agentAddress = new ScopedResourceAddress(workspace, agentName.Namespace, agentName.Kind, agentName.Name);
        Assert.AreEqual(agentAddress, agentStep.Receipt?.Address);
        var agent = await store.GetExactAsync<AgentResource>(agentAddress, token);
        Assert.IsNotNull(agent);
        Assert.AreEqual(agent.Value.Uid, agentStep.Receipt?.Revision?.Uid);
        Assert.AreEqual(StoreProfileManagementService.Reference(hindsight), agent.Value.Definition.PrivateStores.Single().Target.Profile);

        var bindingAction = execution.ApprovedPlan.Actions.Single(action => action.Resource is
        { Kind: "StoreProducerBinding", Name: "nantes-classified-records-producer" });
        var bindingStep = execution.Steps.Single(step => step.Id == bindingAction.Id);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, bindingStep.State, bindingStep.Code);
        var bindingNs = bindingAction.Resource!.Value.Namespace;
        var storeAddress = new ScopedResourceAddress(workspace, bindingNs, StoreResourceKinds.Store, "nantes-classified-records");
        var projectionAddress = storeAddress with { Kind = ProjectionKinds.Projection };
        var projection = await store.GetExactAsync<ProjectionResource>(projectionAddress, token);
        var savedStore = await store.GetExactAsync<StoreResource>(storeAddress, token);
        Assert.IsNotNull(projection);
        Assert.IsNotNull(savedStore);
        var binding = savedStore.Value.Producers.Single(item => item.Configuration.Producer.Address == projectionAddress);
        Assert.AreEqual(new StoreProducerReference(projectionAddress, projection.Value.Uid, projection.Value.Generation), binding.Configuration.Producer);
        Assert.AreEqual(binding.Uid, bindingStep.Receipt?.Derived?.OperationUid);
        var output = bindingStep.Receipt?.Derived?.Outputs.Single();
        Assert.AreEqual(storeAddress, output?.Address);
        Assert.AreEqual(savedStore.Value.Uid, output?.Revision.Uid);
        Assert.AreEqual(savedStore.Value.Generation, output?.Revision.Generation);
        Assert.AreEqual(savedStore.ETag, output?.Revision.ETag);

        await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => store.GetExactAsync<AgentResource>(agentAddress with { ScopeRef = sibling }, token));
        await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => store.GetExactAsync<StoreResource>(storeAddress with { ScopeRef = sibling }, token));
        var deployments = native.GetRequiredService<PackDeploymentService>();
        if (execution.ApprovedPlan.PackDeployments is [var approval])
        {
            var pack = approval.Archive.Identity;
            var deployment = await deployments.GetAsync(workspace, pack, token);
            Assert.IsNotNull(deployment?.Value.Definition.Active);
            await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => deployments.GetAsync(sibling, pack, token));
        }
        else
        {
            Assert.IsFalse(agent.Value.Governance.IsManaged);
            Assert.IsFalse(savedStore.Value.Governance.IsManaged);
            Assert.AreEqual("rss-2-0-complete", agent.Value.Governance.AppliedBy?.Profile);
            Assert.AreEqual(execution.ApplicationId, savedStore.Value.Governance.AppliedBy?.ApplicationId);
            Assert.IsNull(await deployments.GetAsync(workspace, new("agentstration", "nantes"), token));
        }
        Assert.IsTrue(execution.Steps.All(step => step.State is BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained));
        TestContext.WriteLine($"Nantes {execution.ApprovedPlan.Variant} committed the memory Agent and the classified-record Store binding in its own Workspace.");
    }

    private sealed class NantesHindsightMasterKey : IMasterKeyProvider, IMasterKeyInitializer
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

        public ValueTask<byte[]> GetKeyAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(key.ToArray());
        }

        public Task<SecretVaultInitializationResult> InitializeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new SecretVaultInitializationResult(false, string.Empty));
        }
    }

    private sealed class NantesEmbeddedHindsightRelease
    {
        private const string CatalogueName = "hindsight";
        private const string ProfilePath = "profiles/hindsight-memory/1.0.0/neutral";
        private const string ResourcePrefix = "Agentstration.Extensions.Hindsight.Catalogue.";
        private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal)
        {
            ["catalogue.json"] = Embedded(NantesHindsightCatalogueVersion, "catalogue.json"),
            ["manifests/connected-service-type.json"] = Embedded("1.0.0", "connected-service-type.json"),
            ["manifests/storage-type.json"] = Embedded("1.0.0", "storage-type.json"),
            ["manifests/connected-service.json"] = Embedded("1.1.0", "connected-service.json"),
            ["manifests/storage.json"] = Embedded("1.1.0", "storage.json"),
            ["manifests/store-profile.json"] = Embedded(NantesHindsightCatalogueVersion, "store-profile.json"),
            [ProfilePath + "/profile.yaml"] = Embedded(NantesHindsightCatalogueVersion, "profile.yaml")
        };
        private readonly AepDeclarativeCatalogueRelease release;

        internal NantesEmbeddedHindsightRelease()
        {
            var manifests = files.Where(file => file.Key != ProfilePath + "/profile.yaml")
                .Select(file => Pin(file.Key, file.Value)).OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
            var index = manifests.Single(file => file.Path == "catalogue.json");
            Assert.AreEqual(NantesHindsightIndexDigest, index.Digest);
            var profileFiles = new[] { Pin("profile.yaml", files[ProfilePath + "/profile.yaml"]) };
            release = new(CatalogueName, NantesHindsightCatalogueVersion, index, manifests,
                [new(NantesHindsightProfile, NantesHindsightVersion, "neutral", ProfilePath,
                    AepDeclarativeCatalogueProtocol.ProfileDigest(profileFiles), profileFiles)]);
        }

        internal HttpResponseMessage? Respond(Uri request, AepExtensionIdentity extension)
        {
            if (request.AbsolutePath == AepDeclarativeCatalogueProtocol.Path)
            {
                var inventory = new AepDeclarativeCatalogueInventory(extension.Id, extension.Version, [release]);
                Assert.IsTrue(AepDeclarativeCatalogueProtocol.IsValid(inventory));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(inventory, options: AepProtocol.JsonOptions) };
            }
            if (request.AbsolutePath != AepDeclarativeCatalogueProtocol.ContentPath) return null;
            var query = QueryHelpers.ParseQuery(request.Query);
            return query["catalogue"] == CatalogueName && query["version"] == NantesHindsightCatalogueVersion
                && files.TryGetValue(query["path"].ToString(), out var bytes) && query["digest"] == AepDeclarativeCatalogueProtocol.Digest(bytes)
                ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } : new(HttpStatusCode.NotFound);
        }

        private static AepCatalogueFilePin Pin(string path, byte[] bytes) => new(path, bytes.Length, AepDeclarativeCatalogueProtocol.Digest(bytes));

        private static byte[] Embedded(string version, string file)
        {
            using var stream = typeof(HindsightContracts).Assembly.GetManifestResourceStream($"{ResourcePrefix}{version}.{file}")
                ?? throw new AssertFailedException($"Missing released Hindsight resource {version}/{file}.");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }
    }
}
