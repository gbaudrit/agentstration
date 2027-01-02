using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PackArchiveUpgradeRetainsEachActiveProfilesExactModelBinding(bool revokeUse)
    {
        using var root = new UpgradeDirectory();
        var first = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var second = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var workspace = ResourceScopeRef.Workspace(first.WorkspaceId);
        var otherWorkspace = ResourceScopeRef.Workspace(second.WorkspaceId);
        var clock = new TestClock();
        var token = TestContext.CancellationToken;
        var pack = new PackIdentity("fixture", "bound-maintenance");
        var previousArchive = new PackArchivePin(pack, "1.0.0", "sha256:" + new string('a', 64));
        var nextArchive = new PackArchivePin(pack, "2.0.0", "sha256:" + new string('b', 64));
        var content = "sha256:" + new string('c', 64);
        var fingerprint = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(
            new { content, binding = (string?)null }, JsonSerializerOptions.Web));
        string[] names = ["notes", "rules"];
        await using var host = CreateHost($"Data Source={Path.Combine(root.Path, "bindings.db")};Pooling=False", false, first, second, clock);
        var store = host.GetRequiredService<IResourceStore>();
        await store.InitializeAsync(token);
        var identity = host.GetRequiredService<IIdentityStore>();
        await SeedWorkspaceAsync(identity, first, token);
        await SeedWorkspaceAsync(identity, second, token);
        var context = host.GetRequiredService<CurrentRequestContext>();
        var deployments = host.GetRequiredService<PackDeploymentService>();
        var (originalA, modelA, inputsA) = await SeedAsync(workspace, first);
        var (originalB, modelB, inputsB) = await SeedAsync(otherWorkspace, second);

        using var caller = context.Push(first);
        var modelAddress = new ScopedResourceAddress(workspace, modelA.Value.Namespace, modelA.Value.Kind, modelA.Value.Name);
        var canUseModel = true;
        var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
        access.Setup(policy => policy.EvaluateReadOnlyAsync(new(modelA.Value.Uid, workspace, modelAddress.Namespace, modelAddress.Kind, 1), workspace,
            ResourceAccessAction.Use, It.IsAny<CancellationToken>())).ReturnsAsync(() => new ResourceAccessDecision(canUseModel, "fixture"));
        var dependencies = new BootstrapExistingDependencyResolver(store, access.Object, host.GetRequiredService<DescendantResourceUseAuthorizer>(),
            Mock.Of<IResourceManifestBindingReferenceResolver>(), Mock.Of<IAgentResourceQueries>());
        var coordinator = new BootstrapPackApplication(deployments, null!, store, dependencies);
        var profiles = names.Select(name => Profile(nextArchive, name, content)).ToArray();
        var modelAction = new BootstrapDeclarativePlanAction("bound-model", BootstrapDeclarativeActionKind.Retain, modelAddress.Address,
            workspace, null, new(modelA.Value.Uid, 1, modelA.ETag, null), modelA.Value.Governance, [], [])
        { PackConsumers = names.Select(name => new BootstrapPackConsumer(pack, name)).ToArray() };
        var actions = inputsA.Select((input, index) => Retain(input, profiles[index].Pack!, workspace, content) with { DependsOn = [modelAction.Id] })
            .Prepend(modelAction).ToArray();
        var request = new BootstrapPackUpgradeRequest(originalA.Value.Uid, previousArchive);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 0) { PackUpgrade = request };
        var issues = new List<BootstrapDeclarativePlanIssue>();
        var candidate = await coordinator.DescribeAsync(profiles, workspace, "local", issues, token, includesArchiveUpgrade: true);
        var approved = await coordinator.DescribeUpgradeAsync(request, workspace, true, profiles, actions, candidate, issues, token);
        Assert.HasCount(0, issues);
        Assert.HasCount(2, approved!.Single().Upgrade!.ActiveProfiles);
        Assert.AreEqual(originalA.ETag, (await deployments.GetAsync(workspace, pack, token))?.ETag);

        foreach (var substitution in new[]
        {
            modelAction with { PackConsumers = [new(pack, names[0])] },
            modelAction with { ExpectedRevision = new(modelB.Value.Uid, 1, modelB.ETag, null), Owner = otherWorkspace }
        })
        {
            var findings = new List<BootstrapDeclarativePlanIssue>();
            var refused = await coordinator.DescribeUpgradeAsync(request, workspace, true, profiles,
                [substitution, actions[1], actions[2]], candidate, findings, token);
            Assert.IsNull(refused!.Single().Upgrade);
            Assert.IsTrue(findings.Any(finding => finding.BlocksApproval && finding.Code == "bootstrap_pack_upgrade_impact_unknown"));
        }

        var plan = BootstrapDeclarativePlanBuilder.Build(first.PrincipalId, options, new(BootstrapProfileScope.Workspace, workspace, null),
            "local", profiles, actions, issues, token, packDeployments: approved);
        Assert.IsTrue(plan.CanApprove);
        Assert.AreEqual(modelAction.Id, plan.Actions[0].Id);
        var execution = BootstrapDeclarativeJournal.Approve(Guid.NewGuid(), plan, plan.Fingerprint, first.PrincipalId);
        execution = BootstrapDeclarativeJournal.Claim(execution, "fixture", clock.GetUtcNow(), TimeSpan.FromMinutes(2));
        foreach (var action in plan.Actions)
        {
            execution = BootstrapDeclarativeJournal.Begin(execution, execution.Lease!, action.Id, clock.GetUtcNow());
            await coordinator.AdmitAsync(execution, action, workspace, token);
            var step = execution.Steps.Single(value => value.Id == action.Id);
            var receipt = new BootstrapDeclarativeEffectReceipt(step.Key, action.Manifest?.Target ?? modelAddress, action.ExpectedRevision);
            await coordinator.RecordAsync(execution, action, receipt, workspace, action.ExpectedGovernance, token);
            execution = BootstrapDeclarativeJournal.Commit(execution, execution.Lease!, action.Id, receipt, clock.GetUtcNow());
        }
        Assert.AreEqual(originalA.Value.Definition.Active?.ApplicationId,
            (await deployments.GetAsync(workspace, pack, token))?.Value.Definition.Active?.ApplicationId);
        canUseModel = !revokeUse;
        if (revokeUse)
        {
            var blocked = await Assert.ThrowsExactlyAsync<BootstrapApprovedPreflightException>(() => coordinator.FinishAsync(execution, workspace, true, token));
            Assert.AreEqual("bootstrap_pack_upgrade_native_revision_changed", blocked.Code);
            await coordinator.FinishAsync(execution, workspace, false, token);
        }
        else await coordinator.FinishAsync(execution, workspace, true, token);

        var current = (await deployments.GetAsync(workspace, pack, token))!.Value.Definition;
        Assert.AreEqual(revokeUse ? previousArchive.Version : nextArchive.Version, current.Active!.Release.Version);
        Assert.AreEqual(revokeUse ? PackDeploymentAttemptStatus.Failed : PackDeploymentAttemptStatus.Succeeded, current.LatestAttempt.Status);
        Assert.HasCount(4, current.LatestAttempt.Effects);
        foreach (var profile in current.Active.Profiles)
        {
            Assert.AreEqual(modelA.Value.Uid, profile.BorrowedReferences.Single().Native.Uid);
            Assert.AreEqual(modelA.ETag, profile.BorrowedReferences.Single().Native.ETag);
            var existing = inputsA.Single(input => input.Value.Name == profile.Deployment.Profile);
            Assert.AreEqual(existing.Value.Uid, profile.ManagedInventory.Single().Native.Uid);
            Assert.AreEqual(existing.ETag, profile.ManagedInventory.Single().Native.ETag);
        }
        access.VerifyAll();
        using (context.Push(second))
        {
            Assert.AreEqual(originalB.ETag, (await deployments.GetAsync(otherWorkspace, pack, token))?.ETag);
            Assert.AreEqual(modelB.ETag, (await store.GetExactAsync<ModelProfileResource>(
                new(otherWorkspace, modelB.Value.Namespace, modelB.Value.Kind, modelB.Value.Name), token))?.ETag);
            foreach (var input in inputsB)
                Assert.AreEqual(input.ETag, (await store.GetExactAsync<ParameterResource>(
                    new(otherWorkspace, input.Value.Namespace, input.Value.Kind, input.Value.Name), token))?.ETag);
        }

        async Task<(StoredResource<PackDeploymentResource>, StoredResource<ModelProfileResource>, List<StoredResource<ParameterResource>>)> SeedAsync(
            ResourceScopeRef owner, RequestContext actor)
        {
            using var seed = context.Push(actor);
            var model = await store.PutExactAsync(owner, new ModelProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = ModelResourceKinds.ModelProfile,
                Generation = 1,
                Metadata = new() { Name = "bound-model" },
                Definition = new() { DisplayName = "Fixture model", Provider = new("provider"), Model = new() { Name = "model" } }
            }, null, true, token);
            var application = Guid.NewGuid();
            var release = new PackDeploymentRelease(previousArchive.Version, previousArchive.ArchiveDigest[7..]);
            var deployment = await deployments.BeginAsync(owner, pack, new(application, release, names) { Variant = "local" }, null, token);
            var inputs = new List<StoredResource<ParameterResource>>();
            foreach (var supplier in deployment.Value.Definition.LatestAttempt.Profiles)
            {
                var name = supplier.Profile;
                var address = new ScopedResourceAddress(owner, pack.Namespace, ParameterResourceKinds.Parameter, name);
                var provenance = new ResourceBootstrapApplication(name, name, "1.0.0", application, owner, $"{name}.yaml");
                var input = await deployments.ReconcileVerifiedProfileResourceAsync(previousArchive, provenance, address, null, "local",
                    ct => store.PutExactAsync(owner, Parameter(address), null, true, ct), token);
                inputs.Add(input);
                deployment = await deployments.RecordEffectAsync(owner, pack, application,
                    new(Guid.NewGuid(), supplier.Uid, PackDeploymentEffectKind.Managed,
                        new(new(input.Value.Uid, owner, input.Value.Namespace, input.Value.Kind, input.Value.Name, 1, null, input.ETag), fingerprint)),
                    deployment.ETag, token);
                deployment = await deployments.RecordEffectAsync(owner, pack, application,
                    new(Guid.NewGuid(), supplier.Uid, PackDeploymentEffectKind.Borrowed,
                        new(new(model.Value.Uid, owner, model.Value.Namespace, model.Value.Kind, model.Value.Name, 1, null, model.ETag))),
                    deployment.ETag, token);
            }
            return (await deployments.FinishAsync(owner, pack, application, PackDeploymentAttemptStatus.Succeeded, deployment.ETag, token), model, inputs);
        }
    }

    [TestMethod]
    [DataRow("succeeded")]
    [DataRow("additive")]
    [DataRow("retained-flow")]
    [DataRow("failed")]
    [DataRow("failed-after-addition")]
    [DataRow("stale")]
    [DataRow("native-drift")]
    public async Task PackArchiveUpgradeRequiresCompleteExactSchemaReceiptsInOneWorkspace(string outcome)
    {
        var additive = outcome is "additive" or "failed-after-addition";
        var retainFlow = outcome == "retained-flow";
        var succeeded = outcome is "additive" or "retained-flow" or "succeeded";
        using var root = new UpgradeDirectory();
        var connection = $"Data Source={Path.Combine(root.Path, "management.db")};Pooling=False";
        var first = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var second = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var workspace = ResourceScopeRef.Workspace(first.WorkspaceId);
        var otherWorkspace = ResourceScopeRef.Workspace(second.WorkspaceId);
        var clock = new TestClock();
        var token = TestContext.CancellationToken;
        var pack = new PackIdentity("fixture", "maintenance");
        var previousArchive = new PackArchivePin(pack, "1.0.0", "sha256:" + new string('a', 64));
        var nextArchive = new PackArchivePin(pack, "2.0.0", "sha256:" + new string('b', 64));
        var content = "sha256:" + new string('c', 64);
        var materialization = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(
            new { content, binding = (string?)null }, JsonSerializerOptions.Web));
        var names = new[] { "notes", "rules" };
        var selected = names.Select(name => Profile(nextArchive, name, content)).ToArray();
        var flowId = new FlowId("review-notes", pack.Namespace);
        var installedFlows = new Dictionary<ResourceScopeRef, StoredFlow>();
        await using var flowHost = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddSqliteFlowStorage($"Data Source={Path.Combine(root.Path, "flows.db")};Pooling=False").BuildServiceProvider();
        var flows = flowHost.GetRequiredService<IFlowRepository>();
        if (retainFlow) await flows.InitializeAsync(token);
        var addition = new ScopedResourceAddress(workspace, pack.Namespace, SchemaResourceKinds.Schema, "new-notes");
        StoredResource<SchemaResource>? createdAddition = null;
        string otherETag;
        string deploymentETag;
        Guid previousApplication;
        string fingerprint;
        string? interruptedApplication = null;
        string? changedSchemaETag = null;
        var schemaRevisions = new List<StoredResource<SchemaResource>>();
        var otherRevisions = new List<StoredResource<SchemaResource>>();
        StoredResource<SchemaVersionResource> otherPublication;
        await using (var host = CreateHost(connection, false, first, second, clock))
        {
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            var identity = host.GetRequiredService<IIdentityStore>();
            await SeedWorkspaceAsync(identity, first, token);
            await SeedWorkspaceAsync(identity, second, token);
            var context = host.GetRequiredService<CurrentRequestContext>();
            var service = host.GetRequiredService<PackDeploymentService>();
            var coordinator = new BootstrapPackApplication(service, null!, store, upgradeFlows: flows);
            using (context.Push(second))
            {
                var existing = await SeedActiveAsync(otherWorkspace, names, otherRevisions);
                otherETag = existing.ETag;
                var definition = otherRevisions[0].Value;
                otherPublication = await store.CreateImmutableAsync(new SchemaVersionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    ScopeRef = otherWorkspace,
                    Kind = SchemaResourceKinds.SchemaVersion,
                    Metadata = new() { Name = "published-notes", Namespace = definition.Namespace },
                    Generation = 1,
                    SchemaUid = definition.Uid,
                    SchemaName = definition.Name,
                    SchemaNamespace = definition.Namespace,
                    SchemaGeneration = definition.Generation,
                    Version = "1.0.0",
                    Format = SchemaFormatIds.JsonSchema,
                    Content = definition.Definition.Content,
                    DefinitionHash = ResourceManifestCatalogReader.CanonicalDigest(definition.Definition.Content),
                    PublishedAt = clock.GetUtcNow()
                }, token);
            }
            using var caller = context.Push(first);
            var previous = await SeedActiveAsync(workspace, names, schemaRevisions);
            deploymentETag = previous.ETag;
            previousApplication = previous.Value.Definition.Active!.ApplicationId;
            var request = new BootstrapPackUpgradeRequest(previous.Value.Uid, previousArchive);
            var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, additive ? 1 : 0) { PackUpgrade = request };
            var actions = schemaRevisions.Select((schema, index) => Retain(schema, selected[index].Pack!, workspace, content)).ToArray();
            if (retainFlow)
            {
                var existing = installedFlows[workspace];
                var target = new ScopedResourceAddress(workspace, flowId.Namespace, FlowResourceKinds.Flow, flowId.Value);
                actions = [.. actions, new(flowId.Value, BootstrapDeclarativeActionKind.Retain, target.Address, workspace,
                    new(target, content), new(existing.Value.Uid, null, existing.ETag, existing.Value.Version), existing.Value.Governance,
                    [], ["selected"]) { ExpectedPack = selected[0].Pack }];
            }
            if (additive)
            {
                actions = [.. actions, new(addition.Name, BootstrapDeclarativeActionKind.Create, addition.Address, workspace,
                    new(addition, content), null, null, [], ["selected"])
                { ExpectedPack = selected[0].Pack }];
            }
            var issues = new List<BootstrapDeclarativePlanIssue>();
            var approvals = await coordinator.DescribeAsync(selected, workspace, "local", issues, token);
            var approved = await coordinator.DescribeUpgradeAsync(request, workspace, true, selected, actions, approvals, issues, token);
            Assert.HasCount(0, issues);
            Assert.HasCount(2, approved!.Single().Upgrade!.ActiveProfiles);
            Assert.AreEqual(deploymentETag, (await service.GetAsync(workspace, pack, token))?.ETag);
            await AssertBlockedAsync("bootstrap_pack_upgrade_profiles_split", [selected[0]], [actions[0]], "local");
            await AssertBlockedAsync("bootstrap_pack_upgrade_variant_unsupported", selected, actions, "different");
            await AssertBlockedAsync("bootstrap_pack_upgrade_impact_unknown", selected, [actions[0]], "local");
            await AssertBlockedAsync("bootstrap_pack_upgrade_impact_unknown", selected,
                [actions[0] with { Manifest = actions[0].Manifest! with { ContentDigest = "changed" } }, actions[1]], "local");
            await AssertBlockedAsync("bootstrap_pack_upgrade_impact_unknown", selected,
                [actions[0] with { ExpectedRevision = actions[0].ExpectedRevision! with { ETag = "changed" } }, actions[1]], "local");

            var plan = BootstrapDeclarativePlanBuilder.Build(first.PrincipalId, options,
                new(BootstrapProfileScope.Workspace, workspace, null), "local", selected, actions, issues, token, packDeployments: approved);
            fingerprint = plan.Fingerprint;
            var execution = BootstrapDeclarativeJournal.Approve(Guid.NewGuid(), plan, fingerprint, first.PrincipalId);
            execution = BootstrapDeclarativeJournal.Claim(execution, "fixture", clock.GetUtcNow(), TimeSpan.FromMinutes(2));
            if (outcome == "stale")
            {
                var competing = await service.BeginAsync(workspace, pack,
                    new(Guid.NewGuid(), previous.Value.Definition.Active!.Release, names) { Variant = "local" }, previous.ETag, token);
                _ = await service.FinishAsync(workspace, pack, competing.Value.Definition.LatestAttempt.ApplicationId,
                    PackDeploymentAttemptStatus.Failed, competing.ETag, token);
                var error = await Assert.ThrowsExactlyAsync<BootstrapApprovedPreflightException>(() => coordinator.AdmitAsync(execution, plan.Actions[0], workspace, token));
                Assert.AreEqual("bootstrap_plan_pack_deployment_changed", error.Code);
            }
            else
            {
                var attempted = outcome switch
                {
                    "failed" => plan.Actions.Take(1),
                    "failed-after-addition" => plan.Actions.TakeWhile(action => action.Kind != BootstrapDeclarativeActionKind.Create)
                        .Append(plan.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Create)),
                    _ => plan.Actions
                };
                foreach (var action in attempted)
                {
                    execution = BootstrapDeclarativeJournal.Begin(execution, execution.Lease!, action.Id, clock.GetUtcNow());
                    await coordinator.AdmitAsync(execution, action, workspace, token);
                    var step = execution.Steps.Single(item => item.Id == action.Id);
                    var revision = action.ExpectedRevision;
                    var governance = action.ExpectedGovernance;
                    if (action.Kind == BootstrapDeclarativeActionKind.Create)
                    {
                        var provenance = new ResourceBootstrapApplication("notes", "notes", selected[0].Version,
                            execution.ApplicationId, workspace, "new-notes.yaml");
                        createdAddition = await service.ReconcileVerifiedProfileResourceAsync(nextArchive, provenance, addition,
                            null, "local", ct => store.PutExactAsync(workspace, Schema(addition), null, true, ct), token);
                        revision = new(createdAddition.Value.Uid, createdAddition.Value.Generation, createdAddition.ETag, null);
                        governance = createdAddition.Value.Governance;
                    }
                    var receipt = new BootstrapDeclarativeEffectReceipt(step.Key, action.Manifest!.Target, revision);
                    await coordinator.RecordAsync(execution, action, receipt, workspace, governance, token);
                    execution = BootstrapDeclarativeJournal.Commit(execution, execution.Lease!, action.Id, receipt, clock.GetUtcNow());
                    Assert.AreEqual(previousApplication, (await service.GetAsync(workspace, pack, token))!.Value.Definition.Active!.ApplicationId);
                }
                if (outcome == "native-drift")
                {
                    var target = new BootstrapApplicationTarget(first.TenantId, first.WorkspaceId);
                    interruptedApplication = execution.ApplicationId.ToString("N");
                    var old = schemaRevisions[0];
                    var address = new ScopedResourceAddress(workspace, old.Value.Namespace, old.Value.Kind, old.Value.Name);
                    using var system = context.PushSystem();
                    _ = await store.PutExactAsync(workspace, new BootstrapApplicationResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1,
                        Kind = BootstrapKinds.BootstrapApplication,
                        ScopeRef = workspace,
                        Generation = 1,
                        Metadata = new() { Name = interruptedApplication },
                        Definition = new()
                        {
                            Scope = BootstrapProfileScope.Workspace,
                            Target = target,
                            ActorPrincipalId = first.PrincipalId,
                            Digest = fingerprint,
                            Selection = new([], target) { DeclarativePlanOptions = options },
                            Status = BootstrapApplicationStatus.Running,
                            StartedAt = clock.GetUtcNow(),
                            DeclarativeExecution = execution
                        }
                    }, null, true, token);
                    using var writer = host.GetRequiredService<IResourceGovernanceContext>().PushExact(old.Value.Governance, address);
                    var changed = await store.PutExactAsync(workspace, old.Value with
                    {
                        Generation = checked(old.Value.Generation + 1),
                        Definition = old.Value.Definition with { Description = "Changed after upgrade checkpoint" }
                    }, old.ETag, false, token);
                    changedSchemaETag = changed.ETag;
                }
                else
                {
                    await coordinator.FinishAsync(execution, workspace, succeeded, token);
                    if (succeeded) await coordinator.FinishAsync(execution, workspace, true, token);
                }
            }

            async Task<StoredResource<PackDeploymentResource>> SeedActiveAsync(ResourceScopeRef owner, string[] profileNames,
                ICollection<StoredResource<SchemaResource>> revisions)
            {
                var application = Guid.NewGuid();
                var deployment = await service.BeginAsync(owner, pack, new(application, new("1.0.0", new string('a', 64)), profileNames) { Variant = "local" }, null, token);
                foreach (var name in profileNames)
                {
                    var address = new ScopedResourceAddress(owner, pack.Namespace, SchemaResourceKinds.Schema, name);
                    var provenance = new ResourceBootstrapApplication(name, name, "1.0.0", application, owner, $"{name}.yaml");
                    var created = await service.ReconcileVerifiedProfileResourceAsync(previousArchive, provenance, address, null, "local",
                        ct => store.PutExactAsync(owner, Schema(address), null, true, ct), token);
                    revisions.Add(created);
                    var supplier = deployment.Value.Definition.LatestAttempt.Profiles.Single(value => value.Profile == name);
                    var native = new ResourceIdentitySnapshot(created.Value.Uid, owner, address.Namespace, address.Kind, address.Name, created.Value.Generation, null, created.ETag);
                    deployment = await service.RecordEffectAsync(owner, pack, application,
                        new(Guid.NewGuid(), supplier.Uid, PackDeploymentEffectKind.Managed, new(native, materialization)), deployment.ETag, token);
                }
                if (retainFlow)
                {
                    var supplier = deployment.Value.Definition.LatestAttempt.Profiles.Single(value => value.Profile == "notes");
                    var target = new ScopedResourceAddress(owner, flowId.Namespace, FlowResourceKinds.Flow, flowId.Value);
                    var provenance = new ResourceBootstrapApplication("notes", "notes", "1.0.0", application, owner, "flow.yaml");
                    var governance = host.GetRequiredService<IResourceGovernanceContext>();
                    var definition = new DirectFlowDefinition(new(FlowTargetKind.Agent, "reader"));
                    var written = await service.ReconcileVerifiedProfileResourceAsync(previousArchive, provenance, target, null, "local",
                        ct => flows.CreateAsync(new(owner, flowId, flowId.Value, null, "1.0.0", true, null, definition,
                            new Dictionary<string, string>(), clock.GetUtcNow(), clock.GetUtcNow())
                        {
                            Governance = ResourceGovernanceEnforcement.PrepareCreate(ResourceGovernance.User, governance.CurrentFor(target),
                                governance.GetBootstrapApplication(target))
                        }, ct), token);
                    installedFlows.Add(owner, written);
                    var native = new ResourceIdentitySnapshot(written.Value.Uid, owner, target.Namespace, target.Kind, target.Name, 0,
                        written.Value.Version, written.ETag);
                    deployment = await service.RecordEffectAsync(owner, pack, application,
                        new(Guid.NewGuid(), supplier.Uid, PackDeploymentEffectKind.Managed, new(native, materialization)), deployment.ETag, token);
                }
                return await service.FinishAsync(owner, pack, application, PackDeploymentAttemptStatus.Succeeded, deployment.ETag, token);
            }

            async Task AssertBlockedAsync(string code, IReadOnlyList<BootstrapProfileRevisionEvidence> proposed,
                IReadOnlyList<BootstrapDeclarativePlanAction> proposedActions, string variant)
            {
                var findings = new List<BootstrapDeclarativePlanIssue>();
                var candidate = await coordinator.DescribeAsync(proposed, workspace, variant, findings, token, includesArchiveUpgrade: true);
                candidate = await coordinator.DescribeUpgradeAsync(request, workspace, true, proposed, proposedActions, candidate, findings, token);
                Assert.IsNull(candidate!.Single().Upgrade);
                Assert.IsTrue(findings.Any(finding => finding.Code == code && finding.BlocksApproval));
            }
        }

        await using var reopened = CreateHost(connection, false, first, second, clock);
        var reopenedContext = reopened.GetRequiredService<CurrentRequestContext>();
        var deployments = reopened.GetRequiredService<PackDeploymentService>();
        if (interruptedApplication is not null)
        {
            clock.Advance();
            clock.Advance();
            clock.Advance();
            var reopenedStore = reopened.GetRequiredService<IResourceStore>();
            var platform = new Mock<IPlatformAuthorizationService>(MockBehavior.Strict);
            platform.Setup(value => value.IsPlatformAdministratorAsync(first.PrincipalId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var worker = new BootstrapProfileManagementService(null!, null!, null!, reopened.GetRequiredService<IIdentityStore>(),
                platform.Object, reopenedContext, reopenedStore, Mock.Of<ISecurityAuditWriter>(), clock, new(),
                packApplication: new(deployments, null!, reopenedStore));
            Assert.IsTrue(await worker.ProcessNextAsync(token));
            var refused = (await worker.GetApplicationAsync(interruptedApplication, first.PrincipalId, token))!.Definition;
            Assert.AreEqual(BootstrapApplicationStatus.Failed, refused.Status);
            Assert.AreEqual("bootstrap_pack_upgrade_native_revision_changed", refused.Error);
            Assert.AreEqual(fingerprint, refused.DeclarativeExecution!.ApprovedPlan.Fingerprint);
            Assert.IsTrue(refused.DeclarativeExecution.Steps.All(step => step.State == BootstrapDeclarativeStepState.Retained && step.Receipt is not null));
            Assert.IsFalse(await worker.ProcessNextAsync(token));
            var retry = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
                worker.ResumeDeclarativeAsync(interruptedApplication, new(fingerprint), first.PrincipalId, token));
            Assert.AreEqual("bootstrap_execution_requires_new_approval", retry.Message);
        }
        using (reopenedContext.Push(first))
        {
            var active = (await deployments.GetAsync(workspace, pack, token))!.Value.Definition;
            Assert.AreEqual(succeeded ? "2.0.0" : "1.0.0", active.Active!.Release.Version);
            Assert.AreEqual(succeeded ? PackDeploymentAttemptStatus.Succeeded : PackDeploymentAttemptStatus.Failed, active.LatestAttempt.Status);
            if (!succeeded) Assert.AreEqual(previousApplication, active.Active.ApplicationId);
            if (outcome == "failed") Assert.HasCount(1, active.LatestAttempt.Effects);
            if (outcome == "native-drift") Assert.HasCount(2, active.LatestAttempt.Effects);
            Assert.HasCount(2, active.Active.Profiles);
            var store = reopened.GetRequiredService<IResourceStore>();
            foreach (var old in schemaRevisions)
            {
                var exact = await store.GetExactAsync<SchemaResource>(new(workspace, old.Value.Namespace, old.Value.Kind, old.Value.Name), token);
                Assert.AreEqual(old == schemaRevisions[0] && changedSchemaETag is not null ? changedSchemaETag : old.ETag, exact?.ETag);
                Assert.AreEqual(old.Value.Governance, exact?.Value.Governance);
                var managed = active.Active.Profiles.Single(profile => profile.Deployment.Profile == old.Value.Name)
                    .ManagedInventory.Single(item => item.Native.Name == old.Value.Name);
                Assert.AreEqual(old.Value.Uid, managed.Native.Uid);
                Assert.AreEqual(materialization, managed.MaterializationFingerprint);
            }
            if (additive)
            {
                Assert.IsNotNull(createdAddition);
                Assert.AreEqual(createdAddition.ETag, (await store.GetExactAsync<SchemaResource>(addition, token))?.ETag);
                var addedEffect = active.LatestAttempt.Effects.Single(effect => effect.Resource.Native.Name == addition.Name);
                Assert.AreEqual(createdAddition.Value.Uid, addedEffect.Resource.Native.Uid);
                Assert.AreEqual(succeeded, active.Active.Profiles.SelectMany(profile => profile.ManagedInventory)
                    .Any(item => item.Native.Uid == createdAddition.Value.Uid));
            }
            if (retainFlow)
            {
                var existing = installedFlows[workspace];
                var effect = active.Active.Profiles.SelectMany(profile => profile.ManagedInventory).Single(item => item.Native.Kind == FlowResourceKinds.Flow);
                Assert.AreEqual(existing.Value.Uid, effect.Native.Uid);
                Assert.AreEqual(existing.ETag, effect.Native.ETag);
                Assert.AreEqual(existing.Value.Version, effect.Native.Version);
                Assert.AreEqual(existing.ETag, (await flows.GetExactAsync(workspace, flowId, token))?.ETag);
                Assert.AreEqual(installedFlows[otherWorkspace].ETag, (await flows.GetExactAsync(otherWorkspace, flowId, token))?.ETag);
            }
            if (outcome == "failed-after-addition")
            {
                Assert.IsNotNull(createdAddition);
                var failedUid = active.LatestAttempt.ApplicationId;
                var stored = (await deployments.GetAsync(workspace, pack, token))!;
                var request = new BootstrapPackUpgradeRequest(stored.Value.Uid, previousArchive);
                var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 0) { PackUpgrade = request };
                var actions = schemaRevisions.Select((schema, index) => Retain(schema, selected[index].Pack!, workspace, content))
                    .Append(Retain(createdAddition, selected[0].Pack!, workspace, content)).ToArray();
                var coordinator = new BootstrapPackApplication(deployments, null!, store);
                var issues = new List<BootstrapDeclarativePlanIssue>();
                var candidate = await coordinator.DescribeAsync(selected, workspace, "local", issues, token, includesArchiveUpgrade: true);
                var changed = actions.ToArray();
                changed[^1] = changed[^1] with { ExpectedRevision = changed[^1].ExpectedRevision! with { ETag = "other" } };
                var refused = await coordinator.DescribeUpgradeAsync(request, workspace, true, selected, changed, candidate, issues, token);
                Assert.IsNull(refused!.Single().Upgrade);
                Assert.AreEqual("bootstrap_pack_upgrade_impact_unknown", issues.Single().Code);
                issues.Clear();
                var approval = await coordinator.DescribeUpgradeAsync(request, workspace, true, selected, actions, candidate, issues, token);
                Assert.AreEqual(failedUid, approval!.Single().Upgrade?.RetainedPartialApplicationUid);
                Assert.HasCount(0, issues);
                var reviewed = BootstrapDeclarativePlanBuilder.Build(first.PrincipalId, options,
                    new(BootstrapProfileScope.Workspace, workspace, null), "local", selected, actions, issues, token, packDeployments: approval);
                Assert.IsTrue(reviewed.CanApprove);
                var execution = BootstrapDeclarativeJournal.Approve(Guid.NewGuid(), reviewed, reviewed.Fingerprint, first.PrincipalId);
                execution = BootstrapDeclarativeJournal.Claim(execution, "fixture", clock.GetUtcNow(), TimeSpan.FromMinutes(2));
                foreach (var action in reviewed.Actions)
                {
                    execution = BootstrapDeclarativeJournal.Begin(execution, execution.Lease!, action.Id, clock.GetUtcNow());
                    await coordinator.AdmitAsync(execution, action, workspace, token);
                    var step = execution.Steps.Single(item => item.Id == action.Id);
                    var receipt = new BootstrapDeclarativeEffectReceipt(step.Key, action.Manifest!.Target, action.ExpectedRevision);
                    await coordinator.RecordAsync(execution, action, receipt, workspace, action.ExpectedGovernance, token);
                    execution = BootstrapDeclarativeJournal.Commit(execution, execution.Lease!, action.Id, receipt, clock.GetUtcNow());
                }
                await coordinator.FinishAsync(execution, workspace, true, token);
                var recovered = (await deployments.GetAsync(workspace, pack, token))!.Value.Definition.Active!;
                Assert.AreEqual(execution.ApplicationId, recovered.ApplicationId);
                Assert.AreEqual(nextArchive.Version, recovered.Release.Version);
                Assert.AreEqual(createdAddition.ETag, (await store.GetExactAsync<SchemaResource>(addition, token))?.ETag);
            }
        }
        using (reopenedContext.Push(second))
        {
            var unchanged = (await deployments.GetAsync(otherWorkspace, pack, token))!;
            Assert.AreEqual(otherETag, unchanged.ETag);
            Assert.AreEqual("1.0.0", unchanged.Value.Definition.Active?.Release.Version);
            Assert.IsNull(await reopened.GetRequiredService<IResourceStore>()
                .GetExactAsync<SchemaResource>(addition with { ScopeRef = otherWorkspace }, token));
            foreach (var old in otherRevisions)
            {
                var address = new ScopedResourceAddress(otherWorkspace, old.Value.Namespace, old.Value.Kind, old.Value.Name);
                var exact = await reopened.GetRequiredService<IResourceStore>().GetExactAsync<SchemaResource>(address, token);
                Assert.AreEqual(old.ETag, exact?.ETag);
            }
            var publicationAddress = new ScopedResourceAddress(otherWorkspace, otherPublication.Value.Namespace,
                otherPublication.Value.Kind, otherPublication.Value.Name);
            var publication = await reopened.GetRequiredService<IResourceStore>().GetExactAsync<SchemaVersionResource>(publicationAddress, token);
            Assert.AreEqual(otherPublication.ETag, publication?.ETag);
        }
    }

    private static BootstrapProfileRevisionEvidence Profile(PackArchivePin archive, string name, string digest) =>
        new(name, "1.0.0", digest, digest, null, [])
        {
            Pack = new(new(archive, new(archive.Identity.Namespace, name, "1.0.0"), $"profiles/{name}/profile.yaml"))
        };

    private static BootstrapDeclarativePlanAction Retain<T>(StoredResource<T> stored, BootstrapPackProfilePin profile,
        ResourceScopeRef owner, string content) where T : Resource
    {
        var address = new ScopedResourceAddress(owner, stored.Value.Namespace, stored.Value.Kind, stored.Value.Name);
        return new(address.Name, BootstrapDeclarativeActionKind.Retain, address.Address, owner, new(address, content),
            new(stored.Value.Uid, stored.Value.Generation, stored.ETag, null), stored.Value.Governance, [], ["selected"])
        { ExpectedPack = profile };
    }

    private static SchemaResource Schema(ScopedResourceAddress address) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = address.Kind,
        ScopeRef = address.ScopeRef,
        Generation = 1,
        Metadata = new() { Name = address.Name, Namespace = address.Namespace },
        Definition = new() { DisplayName = address.Name, Format = SchemaFormatIds.JsonSchema, Content = JsonSerializer.SerializeToElement(new { type = "object" }) }
    };

    private sealed class UpgradeDirectory : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("bootstrap-pack-upgrade-");
        public string Path => root.FullName;
        public void Dispose() => root.Delete(recursive: true);
    }
}
