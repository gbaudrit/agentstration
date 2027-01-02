using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class StoreToolActivationTargetTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SQLiteJournalActivatesAndRecoversOnlyTheExactToolOfThePublishedInstallation()
    {
        var root = Directory.CreateTempSubdirectory("store-tool-activation-target-");
        var token = TestContext.CancellationToken;
        var clock = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
        var owner = ResourceScopeRef.Instance;
        var ns = ResourceNamespace.Parse("native-memory");
        const string registrationName = "memory-adapter";
        const string extensionId = "fixture.memory-extension";
        try
        {
            await using var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, false, clock);
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            var context = host.GetRequiredService<CurrentRequestContext>();
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            using var system = context.PushSystem();
            var scopes = new ResourceScopeOperationService(context, context, Mock.Of<IAuthorizationService>(), Mock.Of<IPlatformAuthorizationService>(),
                host.GetRequiredService<IIdentityStore>(), host.GetRequiredService<IResourceScopeResolver>());
            var registration = await store.PutExactAsync(owner, new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                ScopeRef = owner,
                Metadata = new() { Name = registrationName, Namespace = ns },
                Generation = 1,
                Definition = new() { DisplayName = "Test memory adapter", Endpoint = new("http://127.0.0.1:9"), ExpectedExtensionId = extensionId }
            }, null, true, token);
            var installation = new ScopedResourceAddress(owner, ns, registration.Value.Kind, registrationName);
            var providerReference = new ResourceReference(registrationName, owner, ns);
            var authority = ResourceGovernance.Extension(BootstrapExtensionReferenceResolver.InstallationReference(registration.Value), extensionId, "1.0.0");
            var operations = new[] { new StoreOperationRequirement("recall") };
            var publication = await PublishProfileAsync(store, scopes, registration, installation, operations, clock, token);
            var operation = operations.Single();
            var schemaJson = JsonSerializer.SerializeToElement(new { type = "object" });
            var schema = AepStorageOperationSchema.From(schemaJson);
            var mapping = new AepStorageOperationBinding(operation.Operation, new("memory", "recall"), "2025-03-26", schema, schema, []);
            StoredResource<ToolProviderResource> provider;
            StoredResource<ToolResource> tool;
            var toolName = ToolManagementService.ToolResourceName(registrationName, operation.Operation);
            using (governance.Push(authority))
            {
                provider = await store.PutExactAsync(owner, new ToolProviderResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ToolResourceKinds.ToolProvider,
                    ScopeRef = owner,
                    Metadata = new() { Name = registrationName, Namespace = ns },
                    Generation = 1,
                    Definition = new() { DisplayName = "Test memory provider", ProviderType = ToolProviderType.Aep, Aep = new() { Extension = providerReference } }
                }, null, true, token);
                tool = await store.PutExactAsync(owner, DisabledTool(toolName, operation.Operation), null, true, token);
            }
            var contract = new StoreToolContract(StoreProfileManagementService.Reference(publication), operation, schema.Digest,
                schemaJson, mapping, tool.Value, provider.Value);
            var selected = await StoreToolActivationBootstrapHandler.VerifyActivationTargetAsync(store, publication, contract, token);
            Assert.AreEqual(tool.Value.Uid, selected.Value.Uid);
            Assert.AreEqual(tool.ETag, selected.ETag);
            Assert.IsFalse(selected.Value.Definition.Enabled);

            var foreignName = ToolManagementService.ToolResourceName(registrationName, "foreign");
            StoredResource<ToolResource> foreign;
            using (governance.Push(ResourceGovernance.Extension($"{owner.Value}/{ExtensionKinds.ExtensionRegistration}/{ns.Value}/different-installation", extensionId, "1.0.0")))
                foreign = await store.PutExactAsync(owner, DisabledTool(foreignName, "foreign"), null, true, token);
            var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                StoreToolActivationBootstrapHandler.VerifyActivationTargetAsync(store, publication, contract with { Tool = foreign.Value }, token));
            Assert.AreEqual("bootstrap_store_tool_activation_owner_mismatch", refused.Message);
            var unchanged = await store.GetExactAsync<ToolResource>(new(owner, ns, ToolResourceKinds.Tool, foreignName), token);
            Assert.AreEqual(foreign.ETag, unchanged?.ETag);
            Assert.IsFalse(unchanged!.Value.Definition.Enabled);

            var tools = new ToolManagementService(store, null!, scopes, [], clock, governance);
            var enabled = await tools.SetToolEnabledAsync(selected.Value.Name, selected.Value.Namespace, true, selected.ETag, token, owner);
            Assert.AreEqual(tool.Value.Uid, enabled.Value.Uid);
            Assert.AreEqual(tool.Value.Governance, enabled.Value.Governance);
            Assert.IsTrue(enabled.Value.Definition.Enabled);
            Assert.AreNotEqual(tool.ETag, enabled.ETag);
            var toolAddress = new ScopedResourceAddress(owner, ns, ToolResourceKinds.Tool, toolName);
            var proof = new StoreToolActivationProof(Guid.NewGuid(), "commit-memory", toolAddress, tool.Value.Uid,
                tool.Value.Generation, tool.ETag, installation, registration.Value.Uid, registration.Value.Generation,
                contract.Profile.Address, contract.Profile.Uid, contract.Profile.Digest, contract.MappingDigest);
            Assert.IsNull(await tools.FindStoreToolActivationAsync(proof, token));
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => tools.ActivateStoreToolAsync(proof, token));

            var disabled = await tools.SetToolEnabledAsync(toolName, ns, false, enabled.ETag, token, owner);
            proof = proof with { ToolGeneration = disabled.Value.Generation, ToolETag = disabled.ETag };
            var foreignProof = proof with
            {
                Tool = toolAddress with { Name = foreignName },
                ToolUid = foreign.Value.Uid,
                ToolGeneration = foreign.Value.Generation,
                ToolETag = foreign.ETag
            };
            await Assert.ThrowsExactlyAsync<ToolResourceValidationException>(() => tools.ActivateStoreToolAsync(foreignProof, token));
            Assert.AreEqual(foreign.ETag, (await tools.GetToolExactAsync(owner, foreignName, ns, token))?.ETag);
            var activated = await tools.ActivateStoreToolAsync(proof, token);
            Assert.AreEqual(disabled.Value.Governance, activated.Value.Governance);

            // Recover from a lost result using only the document saved by the activation CAS.
            await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, false, clock);
            using var reopenedContext = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
            var reopenedStore = reopened.GetRequiredService<IResourceStore>();
            var reader = new ToolManagementService(reopenedStore, null!, scopes, [], clock, reopened.GetRequiredService<IResourceGovernanceContext>());
            var recovered = await reader.FindStoreToolActivationAsync(proof, token);
            Assert.IsNotNull(recovered);
            Assert.AreEqual(activated.ETag, recovered.ToolETag);
            Assert.AreEqual(activated.Value.Generation, recovered.ToolGeneration);
            Assert.AreEqual(proof, recovered.Proof);
            Assert.IsNull(await reader.FindStoreToolActivationAsync(proof with { ApplicationId = Guid.NewGuid() }, token));
            Assert.IsNull(await reader.FindStoreToolActivationAsync(proof with { ActionKey = "another-action" }, token));
            Assert.IsNull(await reader.FindStoreToolActivationAsync(proof with { ProfileDigest = "another-publication" }, token));
            var reread = await reader.GetToolExactAsync(owner, toolName, ns, token);
            Assert.IsNotNull(reread);
            Assert.DoesNotContain("$storeToolActivation", JsonSerializer.Serialize(reread.Value));
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => tools.ActivateStoreToolAsync(proof, token));

            var subsequentlyDisabled = await tools.SetToolEnabledAsync(toolName, ns, false, activated.ETag, token, owner);
            _ = await tools.SetToolEnabledAsync(toolName, ns, true, subsequentlyDisabled.ETag, token, owner);
            Assert.IsNull(await reader.FindStoreToolActivationAsync(proof, token));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                StoreToolActivationBootstrapHandler.VerifyActivationTargetAsync(store, publication, contract, token));
            var current = await tools.GetToolExactAsync(owner, toolName, ns, token);
            Assert.IsNotNull(current);
            await VerifyJournalAsync(host, connection, root.FullName, clock, contract, toolAddress, installation,
                registration.Value, current, tools, token);
            current = await tools.GetToolExactAsync(owner, toolName, ns, token);
            Assert.IsNotNull(current);
            await store.PutExactAsync(owner, registration.Value with { Generation = registration.Value.Generation + 1 }, registration.ETag, false, token);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                StoreToolActivationBootstrapHandler.VerifyActivationTargetAsync(store, publication, contract with { Tool = current.Value }, token));

            ToolResource DisabledTool(string name, string externalId) => new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.Tool,
                ScopeRef = owner,
                Metadata = new() { Name = name, Namespace = ns },
                Generation = 1,
                Definition = new()
                {
                    DisplayName = "Fixture memory operation",
                    Enabled = false,
                    Provider = providerReference,
                    ExternalId = externalId,
                    Discovery = new() { Available = true, FirstSeenAt = clock.GetUtcNow(), LastSeenAt = clock.GetUtcNow() },
                    Schema = new() { Input = schemaJson, Output = schemaJson }
                }
            };
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyJournalAsync(ServiceProvider host, string connection, string directory, FakeTimeProvider clock,
        StoreToolContract contract, ScopedResourceAddress address, ScopedResourceAddress installation, ExtensionRegistrationResource registration,
        StoredResource<ToolResource> initial, ToolManagementService tools, CancellationToken token)
    {
        var store = host.GetRequiredService<IResourceStore>();
        var actor = Guid.NewGuid();
        var platform = new Mock<IPlatformAuthorizationService>(MockBehavior.Strict);
        platform.Setup(value => value.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agentstration:Bootstrap:Path"] = directory
        }).Build();
        var catalog = new BootstrapProfileCatalog(configuration, Mock.Of<IHostEnvironment>());
        var mapping = contract.MappingDigest;
        var mappingReads = 0;
        var mappingReader = new FixtureMappingReader(async (reference, operation, ct) =>
        {
            mappingReads++;
            Assert.AreEqual(contract.Profile, reference);
            Assert.AreEqual(contract.Operation, operation);
            return contract with { Tool = (await store.GetExactAsync<ToolResource>(address, ct))!.Value, MappingDigest = mapping };
        });

        var profile = contract.Profile;
        var publicationBefore = (await store.GetExactAsync<StoreProfileVersionResource>(profile.Address, token))!;
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1)
        {
            ActivateStoreTool = new(profile.Address, profile.Uid, profile.Digest, contract.Operation.Operation)
        };
        var selection = new BootstrapProfileSelection([]) { DeclarativePlanOptions = options };
        var management = Management(host, mappingReader);
        var expiredPin = selection with
        {
            DeclarativePlanOptions = options with { ActivateStoreTool = options.ActivateStoreTool! with { ProfileUid = Guid.NewGuid() } }
        };
        var refused = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => management.PreviewAsync(expiredPin, actor, token));
        Assert.AreEqual("bootstrap_store_tool_activation_unavailable", refused.Message);
        Assert.AreEqual(0, mappingReads);
        var disabled = await tools.SetToolEnabledAsync(address.Name, address.Namespace, false, initial.ETag, token, address.ScopeRef);
        var stalePreview = (await management.PreviewAsync(selection, actor, token)).DeclarativePlan!;
        Assert.IsTrue(stalePreview.CanApprove);
        Assert.IsEmpty(stalePreview.Profiles);
        var action = stalePreview.Actions.Single();
        Assert.AreEqual(BootstrapDeclarativeActionKind.Update, action.Kind);
        Assert.AreEqual(address.Address, action.Resource);
        Assert.AreEqual(address.ScopeRef, action.Owner);
        Assert.AreEqual(disabled.ETag, action.ExpectedRevision?.ETag);
        Assert.AreEqual(profile.Uid, action.StoreToolActivation?.Request.ProfileUid);
        Assert.AreEqual(registration.Uid, action.StoreToolActivation?.InstallationUid);

        var stale = await StartAsync(stalePreview);
        mapping = new string('a', 64);
        Assert.IsTrue(await management.ProcessNextAsync(token));
        var interrupted = (await management.GetApplicationAsync(stale.Name, actor, token))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Interrupted, interrupted.Status);
        Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, interrupted.DeclarativeExecution!.Steps.Single().State);
        Assert.AreEqual("bootstrap_store_tool_activation_changed", interrupted.DeclarativeExecution.Steps.Single().Code);
        var unchanged = (await tools.GetToolExactAsync(address.ScopeRef, address.Name, address.Namespace, token))!;
        Assert.AreEqual(disabled.ETag, unchanged.ETag);
        Assert.IsFalse(unchanged.Value.Definition.Enabled);
        Assert.IsNull(interrupted.DeclarativeExecution.Steps.Single().Receipt);

        mapping = contract.MappingDigest;
        var accepted = await StartAsync(stalePreview);
        Assert.IsTrue(await management.ProcessNextAsync(token));
        var completed = (await management.GetApplicationAsync(accepted.Name, actor, token))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, completed.Status, completed.Error);
        var receipt = completed.DeclarativeExecution!.Steps.Single().Receipt!;
        Assert.AreEqual(address, receipt.Address);
        var enabled = (await tools.GetToolExactAsync(address.ScopeRef, address.Name, address.Namespace, token))!;
        Assert.AreEqual(enabled.ETag, receipt.Revision?.ETag);
        Assert.AreEqual(disabled.Value.Generation + 1, enabled.Value.Generation);
        Assert.AreEqual(disabled.Value.Governance, enabled.Value.Governance);
        Assert.IsTrue(enabled.Value.Definition.Enabled);

        disabled = await tools.SetToolEnabledAsync(address.Name, address.Namespace, false, enabled.ETag, token, address.ScopeRef);
        var beforeCrash = (await management.PreviewAsync(selection, actor, token)).DeclarativePlan!;
        var pending = await StartAsync(beforeCrash);
        var running = BootstrapDeclarativeJournal.Claim(pending.Definition.DeclarativeExecution!, "departed-worker",
            clock.GetUtcNow(), TimeSpan.FromSeconds(30));
        running = BootstrapDeclarativeJournal.Begin(running, running.Lease!, beforeCrash.Actions.Single().Id, clock.GetUtcNow());
        await store.PutExactAsync(address.ScopeRef, pending with
        {
            Generation = checked(pending.Generation + 1),
            Definition = pending.Definition with { DeclarativeExecution = running }
        }, pending.ETag, false, token);
        var proof = new StoreToolActivationProof(running.ApplicationId, running.Steps.Single().Key, address, disabled.Value.Uid,
            disabled.Value.Generation, disabled.ETag, installation, registration.Uid, registration.Generation,
            profile.Address, profile.Uid, profile.Digest, mapping);
        var native = await tools.ActivateStoreToolAsync(proof, token);

        clock.Advance(TimeSpan.FromSeconds(31));
        await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, false, clock);
        var reopenedStore = reopened.GetRequiredService<IResourceStore>();
        // Recover using the persisted native receipt with no access to the provider.
        var afterRestart = Management(reopened, new FixtureMappingReader((_, _, _) =>
            throw new AssertFailedException("Recovery must read only the native activation receipt.")));
        Assert.IsTrue(await afterRestart.ProcessNextAsync(token));
        var recovered = (await afterRestart.GetApplicationAsync(pending.Name, actor, token))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, recovered.Status, recovered.Error);
        var step = recovered.DeclarativeExecution!.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State);
        Assert.AreEqual(1, step.Attempts);
        Assert.AreEqual(proof.ToolUid, step.Receipt?.Revision?.Uid);
        Assert.AreEqual(native.Value.Generation, step.Receipt?.Revision?.Generation);
        Assert.AreEqual(native.ETag, step.Receipt?.Revision?.ETag);
        using var reopenedContext = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
        Assert.AreEqual(native.ETag, (await reopenedStore.GetExactAsync<ToolResource>(address, token))?.ETag);
        Assert.AreEqual(publicationBefore.ETag, (await reopenedStore.GetExactAsync<StoreProfileVersionResource>(profile.Address, token))?.ETag);

        Task<BootstrapApplicationResource> StartAsync(BootstrapDeclarativePlan plan) =>
            management.StartAsync(new([], plan.Fingerprint, RequestId: Guid.NewGuid()) { DeclarativePlanOptions = options }, actor, token);

        BootstrapProfileManagementService Management(ServiceProvider services, IStoreToolActivationContractReader reader)
        {
            var resources = services.GetRequiredService<IResourceStore>();
            var context = services.GetRequiredService<CurrentRequestContext>();
            var governance = services.GetRequiredService<IResourceGovernanceContext>();
            var identities = services.GetRequiredService<IIdentityStore>();
            var scopes = new ResourceScopeOperationService(context, context, Mock.Of<IAuthorizationService>(), platform.Object,
                identities, services.GetRequiredService<IResourceScopeResolver>());
            var nativeTools = new ToolManagementService(resources, null!, scopes, [], clock, governance);
            var handler = new StoreToolActivationBootstrapHandler(null!, reader, nativeTools, resources);
            var bootstrap = new DeclarativeBootstrapService(configuration, catalog, [handler], NullLogger<DeclarativeBootstrapService>.Instance);
            return new(catalog, null!, bootstrap, identities, platform.Object, context, resources, Mock.Of<ISecurityAuditWriter>(), clock, new());
        }
    }

    private sealed class FixtureMappingReader(
        Func<StoreProfileVersionReference, StoreOperationRequirement, CancellationToken, Task<StoreToolContract>> describe)
        : IStoreToolActivationContractReader
    {
        public Task<StoreToolContract> DescribeForActivationAsync(StoreProfileVersionReference profile, StoreOperationRequirement operation,
            StorageResolutionContext consumer, CancellationToken ct) => describe(profile, operation, ct);
    }

    private static async Task<StoreProfileVersionResource> PublishProfileAsync(IResourceStore store, IResourceScopeOperations scopes,
        StoredResource<ExtensionRegistrationResource> registration, ScopedResourceAddress installation,
        IReadOnlyList<StoreOperationRequirement> operations, TimeProvider clock, CancellationToken token)
    {
        var scope = installation.ScopeRef;
        var ns = installation.Namespace;
        var storage = new StorageRevisionReference(new(scope, ns, StorageResourceKinds.Storage, "memory"), Guid.NewGuid(), 1, "storage-binding");
        var type = new StorageTypeReference
        {
            Type = new("memory-backend", scope, ns),
            TypeUid = Guid.NewGuid(),
            Version = "1.0.0",
            SchemaDigest = "schema",
            ContractDigest = "contract"
        };
        var empty = JsonSerializer.SerializeToElement(new { });
        var storageContext = new ProtectedStorageContext(storage, type, null, null, empty, empty, [], new(), new(10, 1024, 1024));
        var resolver = new Mock<IStorageResolver>(MockBehavior.Strict);
        resolver.Setup(value => value.ResolveAsync(storage, It.IsAny<StorageResolutionContext>(), token)).ReturnsAsync(storageContext);
        var implementation = new Mock<IStoreProfileImplementationResolver>(MockBehavior.Strict);
        implementation.Setup(value => value.ValidateAsync(storageContext, It.IsAny<StoreTypeVersionReference>(), It.IsAny<JsonElement>(),
            It.IsAny<IReadOnlyList<StoreOperationRequirement>>(), token)).ReturnsAsync(new StoreProfileImplementation(type,
                new(installation, registration.Value.Uid, registration.Value.Generation, "memory", "1.0.0", "manifest-digest"), "options", operations));
        var profiles = new StoreProfileManagementService(store, scopes, Mock.Of<IResourceAccessPolicyService>(), resolver.Object, null!,
            implementation.Object, clock);
        var draft = await profiles.CreateAsync(new("memory", new("Test memory profile", storage, new("memory", "1.0.0", "store-type"), empty, operations),
            scope, ns), token);
        return (await profiles.PublishAsync(scope, ns, draft.Value.Name, "1.0.0", draft.ETag, token)).Value;
    }
}
