using System.Text.Json;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Agentstration.Runtime.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class ContributionAccessAdministrationTests
{
    private static readonly ResourceAccessAction[] Actions = [ResourceAccessAction.Discover, ResourceAccessAction.Use];

    [TestMethod]
    public async Task GovernedDraftBulkAccessDenialsAndParentRevocationUseOnePersistedPolicyGraph()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-access-administration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            var scopeFactory = services.GetRequiredService<IRequestContextScopeFactory>();
            RequestContext consumer;
            using (scopeFactory.PushSystem()) consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            var store = services.GetRequiredService<IResourceStore>();
            var policies = services.GetRequiredService<IResourceAccessPolicyService>();
            var related = services.GetRequiredService<ResourceRelatedAccessService>();
            var access = services.GetRequiredService<ToolAccessService>();
            var consumerScope = ResourceScopeRef.Workspace(consumer.WorkspaceId);
            Fixture fixture;
            using (scopeFactory.PushInstance(consumer))
            {
                fixture = await SeedAsync(services);
                await policies.PutAsync(new(fixture.Registration, []) { AllDescendantActions = Actions }, null, default);
                var snapshot = await related.GetAsync(fixture.Registration.Uid, default);
                Assert.HasCount(5, snapshot.Resources);
                Assert.IsTrue(snapshot.Resources.Any(value => value.Resource.Uid == fixture.FlowUid && value.Resource.Kind == "Flow"));
                var installation = snapshot.Resources.Single(value => value.Resource.Kind == ExtensionKinds.ExtensionBundleInstallation);
                Assert.AreEqual(ResourceScopeRef.Instance, installation.Resource.OwnerScopeRef);
                var applied = await related.ApplyAsync(fixture.Registration.Uid, Request(snapshot,
                    ResourceScopeRef.Tenant(consumer.TenantId), ResourceRelatedAccessMode.Allow), default);
                Assert.IsTrue(applied.All(value => value.Applied));
                Assert.IsNotNull(await policies.GetAsync(installation.Resource.Uid, default), "Bundle metadata must not interrupt the extension-wide access operation.");
                Assert.IsNull(await policies.GetAsync(fixture.Tool.Uid, default), "Member Tools inherit instead of receiving copied grants.");
            }
            using (scopeFactory.Push(consumer))
            {
                Assert.IsTrue((await access.CanUseAsync(fixture.Tool, consumerScope, default)).Allowed);
                Assert.IsTrue((await policies.EvaluateAsync(new(fixture.FlowUid, ResourceScopeRef.Instance, ResourceNamespace.Default, "Flow"),
                    consumerScope, ResourceAccessAction.Use, default)).Allowed, "Independent Flow storage uses the same verified parent policy.");
                Assert.IsNotNull(await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(ResourceScopeRef.Instance, fixture.Tool.Namespace, fixture.Tool.Kind, fixture.Tool.Name), default));
            }
            using (scopeFactory.PushInstance(consumer))
            {
                var snapshot = await related.GetAsync(fixture.Registration.Uid, default);
                await related.ApplyAsync(fixture.Registration.Uid, Request(snapshot, consumerScope, ResourceRelatedAccessMode.Deny), default);
            }
            using (scopeFactory.Push(consumer)) Assert.IsFalse((await access.CanUseAsync(fixture.Tool, consumerScope, default)).Allowed);
            using (scopeFactory.PushInstance(consumer))
            {
                var snapshot = await related.GetAsync(fixture.Registration.Uid, default);
                await related.ApplyAsync(fixture.Registration.Uid, Request(snapshot, consumerScope, ResourceRelatedAccessMode.Inherit), default);
                await policies.PutAsync(new(ToolAccessService.Identity(fixture.Tool),
                    [new(consumerScope, []) { DeniedActions = Actions }]), null, default);
                snapshot = await related.GetAsync(fixture.Registration.Uid, default);
                await related.ApplyAsync(fixture.Registration.Uid, Request(snapshot, consumerScope, ResourceRelatedAccessMode.Allow), default);
                // A deny and restore cycle on another collection must not adopt/remove a direct Tool exception.
                snapshot = await related.GetAsync(fixture.SetUid, default);
                var preserved = await related.ApplyAsync(fixture.SetUid, Request(snapshot, consumerScope, ResourceRelatedAccessMode.Deny), default);
                Assert.IsTrue(preserved.Any(value => value.ErrorCode == "explicit_deny_preserved"));
                snapshot = await related.GetAsync(fixture.SetUid, default);
                await related.ApplyAsync(fixture.SetUid, Request(snapshot, consumerScope, ResourceRelatedAccessMode.Inherit), default);
            }
            using (scopeFactory.Push(consumer))
            {
                var denied = await access.CanUseAsync(fixture.Tool, consumerScope, default);
                Assert.AreEqual(ResourceAccessDecisionReasons.ExplicitDeny, denied.ReasonCode);
                Assert.IsNull(await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(ResourceScopeRef.Instance, fixture.Tool.Namespace, fixture.Tool.Kind, fixture.Tool.Name), default));
                var invocation = new ToolExecutionContext
                {
                    OwnerKind = ToolExecutionOwnerKind.RuntimeRun, ToolCallId = "denied", InvocationId = "denied-1",
                    ToolId = fixture.Tool.Name, ToolName = fixture.Tool.Name, ToolScopeRef = ResourceScopeRef.Instance,
                    ToolUid = fixture.Tool.Uid, ToolGeneration = fixture.Tool.Generation, ToolNamespace = fixture.Tool.Namespace,
                    TenantId = consumer.TenantId, WorkspaceId = new(consumer.WorkspaceId), PrincipalId = consumer.PrincipalId
                };
                var failure = await Assert.ThrowsExactlyAsync<ToolResolutionException>(() =>
                    services.GetRequiredService<IToolInvoker>().ValidateAsync(invocation, default).AsTask());
                Assert.AreEqual("tool_access_denied", failure.Code);
            }
            using (scopeFactory.PushInstance(consumer))
            {
                var denied = (await policies.GetAsync(fixture.Tool.Uid, default))!;
                await policies.PutAsync(denied.Policy with { Grants = [] }, denied.ETag, default);
                var parent = (await policies.GetAsync(fixture.Registration.Uid, default))!;
                await policies.PutAsync(parent.Policy with { AllDescendantActions = [] }, parent.ETag, default);
                Assert.IsTrue((await policies.GetAsync(fixture.SetUid, default))!.Policy.Grants.Count > 0);
            }
            using (scopeFactory.Push(consumer))
                Assert.AreEqual(ResourceAccessDecisionReasons.ParentAccessDenied,
                    (await access.CanUseAsync(fixture.Tool, consumerScope, default)).ReasonCode);
            using (scopeFactory.PushInstance(consumer))
            {
                var parent = (await policies.GetAsync(fixture.Registration.Uid, default))!;
                await policies.PutAsync(parent.Policy with { AllDescendantActions = Actions }, parent.ETag, default);
            }
            using (scopeFactory.Push(consumer)) Assert.IsTrue((await access.CanUseAsync(fixture.Tool, consumerScope, default)).Allowed);
            using (scopeFactory.PushInstance(consumer))
            {
                var address = ScopedResourceAddress.Create(ResourceScopeRef.Instance, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, "access-fixture");
                var previous = (await store.GetExactAsync<ExtensionRegistrationResource>(address, default))!;
                await store.DeleteExactAsync(address, previous.ETag, default);
                var replacement = await store.PutExactAsync(ResourceScopeRef.Instance, previous.Value with { Uid = Guid.Empty }, null, true, default);
                Assert.AreNotEqual(fixture.Registration.Uid, replacement.Value.Uid);
                await policies.PutAsync(new(new(replacement.Value.Uid, ResourceScopeRef.Instance, replacement.Value.Namespace, replacement.Value.Kind), []) { AllDescendantActions = Actions }, null, default);
                Assert.IsEmpty((await related.GetAsync(replacement.Value.Uid, default)).Resources);
            }
            using (scopeFactory.Push(consumer))
            {
                Assert.IsFalse((await access.CanUseAsync(fixture.Tool, consumerScope, default)).Allowed);
                var flow = await policies.EvaluateAsync(new(fixture.FlowUid, ResourceScopeRef.Instance, ResourceNamespace.Default, "Flow"),
                    consumerScope, ResourceAccessAction.Use, default);
                Assert.IsFalse(flow.Allowed, "A deleted/recreated source must not revive a standalone Flow grant.");
                Assert.AreEqual(ResourceAccessDecisionReasons.RelationshipInvalid, flow.ReasonCode);
            }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public async Task ManagedActivationSurvivesRestartWithoutChangingGovernedContentAndRejectsStaleStateEtags()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-operational-state", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Fixture fixture;
        string manifest;
        try
        {
            using (var host = await OpenAsync(directory))
            {
                var services = host.Services;
                using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
                fixture = await SeedAsync(services);
                manifest = JsonSerializer.Serialize(fixture.Tool);
                var management = services.GetRequiredService<ToolManagementService>();
                await management.SetToolEnabledExactAsync(ResourceScopeRef.Instance, fixture.Tool.Name, fixture.Tool.Namespace, true, null, default);
                Assert.IsTrue(await services.GetRequiredService<ToolAccessService>().IsEnabledAsync(fixture.Tool, default));
                var current = (await management.GetToolExactAsync(ResourceScopeRef.Instance, fixture.Tool.Name, fixture.Tool.Namespace, default))!;
                Assert.AreEqual(manifest, JsonSerializer.Serialize(current.Value));
                Assert.IsFalse(current.Value.Definition.Enabled);
                await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => management.SetToolEnabledExactAsync(
                    ResourceScopeRef.Instance, fixture.Tool.Name, fixture.Tool.Namespace, false, "\"stale\"", default));
            }
            using (var restarted = await OpenAsync(directory))
            {
                var services = restarted.Services;
                using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
                var current = (await services.GetRequiredService<ToolManagementService>().GetToolExactAsync(
                    ResourceScopeRef.Instance, fixture.Tool.Name, fixture.Tool.Namespace, default))!;
                Assert.AreEqual(manifest, JsonSerializer.Serialize(current.Value));
                Assert.IsTrue(await services.GetRequiredService<ToolAccessService>().IsEnabledAsync(current.Value, default));
                Assert.IsNotNull(await services.GetRequiredService<ToolManagementService>().GetToolOperationalStateAsync(current.Value, default));
            }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public async Task PreviewUsesTheExecutionGraphWithoutWritingAndUnitExceptionsSurviveBulkGrants()
    {
        var directory = Path.Combine(Path.GetTempPath(), "access-preview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            var factory = services.GetRequiredService<IRequestContextScopeFactory>();
            RequestContext consumer;
            using (factory.PushSystem()) consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            using var admin = factory.PushInstance(consumer);
            var fixture = await SeedAsync(services);
            var policies = services.GetRequiredService<IResourceAccessPolicyService>();
            var related = services.GetRequiredService<ResourceRelatedAccessService>();
            await policies.PutAsync(new(fixture.Registration, []) { AllDescendantActions = Actions }, null, default);
            var tenant = ResourceScopeRef.Tenant(consumer.TenantId);
            var workspace = ResourceScopeRef.Workspace(consumer.WorkspaceId);
            var snapshot = await related.GetAsync(fixture.Registration.Uid, default);
            CollectionAssert.AreEqual(new[] { fixture.Tool.Uid }, snapshot.Resources.Single(item => item.Resource.Uid == fixture.SetUid).MemberUids.ToArray());
            var providerResource = (await services.GetRequiredService<IResourceStore>().GetExactAsync<ToolProviderResource>(
                ScopedResourceAddress.Create(ResourceScopeRef.Instance, ResourceNamespace.Default, ToolResourceKinds.ToolProvider, fixture.Tool.Definition.Provider!.Name), default))!;
            var providerView = await related.GetAsync(providerResource.Value.Uid, default);
            Assert.IsFalse(providerView.Resources.Any(item => item.Resource.Uid == fixture.SetUid));
            Assert.IsTrue(providerView.Groups.Any(item => item.Resource.Uid == fixture.SetUid && item.MemberUids.Contains(fixture.Tool.Uid)));
            await Assert.ThrowsExactlyAsync<ResourceAccessPolicyException>(() => related.ApplyAsync(providerResource.Value.Uid,
                Request(providerView, workspace, ResourceRelatedAccessMode.Deny) with { ResourceUids = [fixture.SetUid], Individual = true }, default));
            var changes = new ResourceRelatedAccessChange[] { new(tenant, ResourceRelatedAccessMode.Allow), new(workspace, ResourceRelatedAccessMode.Deny, [fixture.Tool.Uid], true) };
            var previewRequest = new ResourceRelatedAccessPreviewRequest(snapshot.MembershipToken, snapshot.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag), changes, [tenant, workspace]);
            var preview = await related.PreviewAsync(fixture.Registration.Uid, previewRequest, default);
            Assert.AreEqual(5, preview.Scopes.Single(item => item.ConsumerScopeRef == tenant).Evaluation.Usable);
            var workspacePreview = preview.Scopes.Single(item => item.ConsumerScopeRef == workspace);
            Assert.AreEqual(4, workspacePreview.Evaluation.Usable);
            Assert.IsFalse(workspacePreview.Resources.Single(item => item.ResourceUid == fixture.Tool.Uid).Authorized);
            Assert.IsTrue(workspacePreview.Resources.Single(item => item.ResourceUid == fixture.Tool.Uid).Disabled);
            foreach (var item in snapshot.Resources) Assert.IsNull(await policies.GetAsync(item.Resource.Uid, default), "Preview must not create policies.");
            foreach (var change in changes)
            {
                snapshot = await related.GetAsync(fixture.Registration.Uid, default);
                var result = await related.ApplyAsync(fixture.Registration.Uid, Request(snapshot, change.ConsumerScopeRef, change.Mode) with { ResourceUids = change.ResourceUids, Individual = change.Individual }, default);
                Assert.IsTrue(result.All(item => item.Applied));
            }
            foreach (var item in workspacePreview.Resources)
            {
                var identity = snapshot.Resources.Single(resource => resource.Resource.Uid == item.ResourceUid).Resource;
                Assert.AreEqual(item.Authorized, (await policies.EvaluateAsync(identity, workspace, ResourceAccessAction.Use, default)).Allowed);
            }
            snapshot = await related.GetAsync(fixture.Registration.Uid, default);
            await related.ApplyAsync(fixture.Registration.Uid, Request(snapshot, workspace, ResourceRelatedAccessMode.Allow), default);
            Assert.IsFalse((await policies.EvaluateAsync(ToolAccessService.Identity(fixture.Tool), workspace, ResourceAccessAction.Use, default)).Allowed, "Bulk grants preserve the individual denial even through a ToolSet.");
            snapshot = await related.GetAsync(fixture.Registration.Uid, default);
            var restore = new ResourceRelatedAccessPreviewRequest(snapshot.MembershipToken, snapshot.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag), [new(workspace, ResourceRelatedAccessMode.Inherit, [fixture.Tool.Uid], true)], [workspace]);
            var restored = await related.PreviewAsync(fixture.Registration.Uid, restore, default);
            Assert.IsTrue(restored.Scopes.Single().Resources.Single(item => item.ResourceUid == fixture.Tool.Uid).Authorized);
            Assert.IsFalse((await policies.EvaluateAsync(ToolAccessService.Identity(fixture.Tool), workspace, ResourceAccessAction.Use, default)).Allowed);
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => related.PreviewAsync(fixture.Registration.Uid, restore with { MembershipToken = "stale" }, default));
            await Assert.ThrowsExactlyAsync<ResourceAccessPolicyException>(() => related.PreviewAsync(fixture.Registration.Uid, restore with { Changes = [new(workspace, ResourceRelatedAccessMode.Allow, [Guid.NewGuid()], true)] }, default));
            await Assert.ThrowsExactlyAsync<ResourceAccessPolicyException>(() => related.PreviewAsync(fixture.Registration.Uid, restore with { Changes = [new(ResourceScopeRef.Instance, ResourceRelatedAccessMode.Allow)] }, default));
            var parent = (await policies.GetAsync(fixture.Registration.Uid, default))!;
            await policies.PutAsync(parent.Policy with { AllDescendantActions = [] }, parent.ETag, default);
            var revoked = await related.PreviewAsync(fixture.Registration.Uid, restore, default);
            Assert.IsFalse(revoked.Scopes.Single().Evaluation.Eligible);
            Assert.AreEqual(0, revoked.Scopes.Single().Evaluation.Usable);
            Assert.IsNotNull(await policies.GetAsync(fixture.Tool.Uid, default));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task FeatureActivationCoversToolsFlowsAndAgentsWithoutChangingGovernedDefinitionsOrAccess()
    {
        var directory = Path.Combine(Path.GetTempPath(), "feature-activation", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            var factory = services.GetRequiredService<IRequestContextScopeFactory>();
            RequestContext consumer;
            using (factory.PushSystem()) consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            using var admin = factory.PushInstance(consumer);
            var fixture = await SeedAsync(services);
            var store = services.GetRequiredService<IResourceStore>();
            Agentstration.Agents.AgentResource agent;
            using (services.GetRequiredService<IResourceGovernanceContext>().Push(fixture.Tool.Governance))
            {
                agent = (await store.PutExactAsync(ResourceScopeRef.Instance, new Agentstration.Agents.AgentResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1, Kind = Agentstration.Agents.AgentResourceKinds.Agent, ScopeRef = ResourceScopeRef.Instance,
                    Metadata = new() { Name = "feature-agent" }, Generation = 1,
                    Definition = new() { DisplayName = "Feature Agent", Instructions = "Fixture", ModelProfile = new("fixture") }
                }, null, true, default)).Value;
            }
            var flowService = services.GetRequiredService<Agentstration.Flows.Application.FlowService>();
            var flow = (await flowService.GetExactAsync(ResourceScopeRef.Instance, new("fixture-flow"), default))!;
            var beforeFlow = JsonSerializer.Serialize(flow.Value);
            var beforeAgent = JsonSerializer.Serialize(agent);
            var related = services.GetRequiredService<ResourceRelatedAccessService>();
            var snapshot = await related.GetAsync(fixture.Registration.Uid, default);
            var selected = new[] { fixture.Tool.Uid, fixture.FlowUid, agent.Uid, fixture.Tool.Uid };
            Assert.IsTrue(snapshot.Resources.Where(item => selected.Contains(item.Resource.Uid)).All(item => item.CanActivate));
            var command = new ResourceRelatedActivationRequest(snapshot.MembershipToken, false,
                snapshot.Resources.ToDictionary(item => item.Resource.Uid, item => item.OperationalETag), selected);
            var activationResults = await related.SetActivationAsync(fixture.Registration.Uid, command, default);
            Assert.HasCount(3, activationResults, "Multiple group appearances must not duplicate an operational write.");
            Assert.IsTrue(activationResults.All(result => result.Applied));
            var states = await related.GetAsync(fixture.Registration.Uid, default);
            Assert.IsTrue(states.Resources.Where(item => selected.Contains(item.Resource.Uid)).All(item => item.Enabled == false));
            Assert.IsTrue((await related.SetActivationAsync(fixture.Registration.Uid, command, default)).All(result => !result.Applied && result.ErrorCode == "operational_state_conflict"));
            Assert.AreEqual(beforeFlow, JsonSerializer.Serialize((await flowService.GetExactAsync(ResourceScopeRef.Instance, new("fixture-flow"), default))!.Value));
            Assert.AreEqual(beforeAgent, JsonSerializer.Serialize((await store.GetExactAsync<Agentstration.Agents.AgentResource>(ScopedResourceAddress.Create(ResourceScopeRef.Instance, agent.Namespace, agent.Kind, agent.Name), default))!.Value));
            foreach (var item in snapshot.Resources) Assert.IsNull(await services.GetRequiredService<IResourceAccessPolicyService>().GetAsync(item.Resource.Uid, default));
            var blockedFlow = await Assert.ThrowsExactlyAsync<Agentstration.Flows.FlowValidationException>(() => flowService.ResolveAsync(ResourceScopeRef.Instance,
                new(new Agentstration.Flows.FlowId("fixture-flow"), "1.0.0", false, ScopeRef: ResourceScopeRef.Instance), ResourceNamespace.Default, default));
            Assert.AreEqual("flow_disabled", blockedFlow.Code);
            var blockedAgent = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(() => services.GetRequiredService<IRuntimeAgentResolver>().ResolveAsync(
                new RuntimeAgentReference(agent.Name, agent.Generation) { ScopeRef = ResourceScopeRef.Instance, ResourceUid = agent.Uid }, default));
            Assert.AreEqual("agent_disabled", blockedAgent.Code);
            var resolvedAgent = new ResolvedRuntimeAgent(agent.Uid, agent.Name, agent.Generation, string.Empty, "revision", "runtime", "model",
                new ExecutableAgentDefinition { AgentId = agent.Uid, AgentKey = agent.Name, DisplayName = "Feature Agent", Description = string.Empty,
                    AgentVersion = 1, EffectiveInstructions = "Fixture", ModelProfileName = "model", RuntimeProfileName = "runtime",
                    EffectiveToolNames = [], MiddlewareIds = [], ContextProviderIds = [], Capabilities = [], Handler = "prompt-agent", DefinitionHash = "fixture" },
                true, "Ready", null) { AgentScopeRef = ResourceScopeRef.Instance };
            var validator = services.GetRequiredService<IRuntimeAgentAccessValidator>();
            var blockedMaterial = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(() => validator.ValidateUseAsync(resolvedAgent, ResourceScopeRef.Instance, default));
            Assert.AreEqual("agent_disabled", blockedMaterial.Code, "Already-resolved material must not bypass the owner-side activation gate.");
            var hidden = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(() => validator.ValidateUseAsync(resolvedAgent, ResourceScopeRef.Workspace(consumer.WorkspaceId), default));
            Assert.AreEqual("agent_not_found", hidden.Code, "A denied consumer must not learn the activation state before authorization.");
            await Assert.ThrowsExactlyAsync<ResourceAccessPolicyException>(() => related.SetActivationAsync(fixture.Registration.Uid,
                command with { ResourceUids = [fixture.SetUid] }, default));
            var enabled = await related.SetActivationAsync(fixture.Registration.Uid, command with { Enabled = true, OperationalETags = states.Resources.ToDictionary(item => item.Resource.Uid, item => item.OperationalETag) }, default);
            Assert.IsTrue(enabled.All(result => result.Applied));
            Assert.IsTrue(await services.GetRequiredService<Agentstration.Flows.Application.IFlowUsePolicy>().IsEnabledAsync(flow.Value, default));
            await validator.ValidateUseAsync(resolvedAgent, ResourceScopeRef.Instance, default);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task ProviderAndServiceTypeActivationBlocksUseWithoutChangingGovernedContent()
    {
        var directory = Path.Combine(Path.GetTempPath(), "provider-type-activation", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            var factory = services.GetRequiredService<IRequestContextScopeFactory>();
            RequestContext consumer;
            using (factory.PushSystem()) consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            using var admin = factory.PushInstance(consumer);
            var fixture = await SeedAsync(services);
            var store = services.GetRequiredService<IResourceStore>();
            var providerAddress = new ScopedResourceAddress(ResourceScopeRef.Instance, fixture.Tool.Namespace, ToolResourceKinds.ToolProvider, fixture.Tool.Definition.Provider!.Name);
            var provider = (await store.GetExactAsync<ToolProviderResource>(providerAddress, default))!;
            Agentstration.ConnectedServices.Contracts.ConnectedServiceTypeResource type;
            using (services.GetRequiredService<IResourceGovernanceContext>().Push(fixture.Tool.Governance))
            {
                type = (await store.PutExactAsync(ResourceScopeRef.Instance, new Agentstration.ConnectedServices.Contracts.ConnectedServiceTypeResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1, Kind = "ConnectedServiceType", ScopeRef = ResourceScopeRef.Instance,
                    Metadata = new() { Name = "feature-service-type" }, Generation = 1,
                    Definition = new() { DisplayName = "Service type", PreferredVersion = "1.0.0", Versions =
                        [new("1.0.0", "sha256:fixture", JsonSerializer.SerializeToElement(new { type = "object" }), [], [])] }
                }, null, true, default)).Value;
            }
            var beforeProvider = JsonSerializer.Serialize(provider.Value);
            var beforeType = JsonSerializer.Serialize(type);
            var related = services.GetRequiredService<ResourceRelatedAccessService>();
            var inventory = await related.GetAsync(fixture.Registration.Uid, default);
            Assert.IsTrue(inventory.Resources.Single(item => item.Resource.Uid == provider.Value.Uid).CanActivate);
            Assert.IsTrue(inventory.Resources.Single(item => item.Resource.Uid == type.Uid).CanActivate);
            var selected = new[] { provider.Value.Uid, type.Uid };
            var command = new ResourceRelatedActivationRequest(inventory.MembershipToken, false,
                inventory.Resources.ToDictionary(item => item.Resource.Uid, item => item.OperationalETag), selected);
            Assert.IsTrue((await related.SetActivationAsync(fixture.Registration.Uid, command, default)).All(item => item.Applied));
            var toolAccess = services.GetRequiredService<ToolAccessService>();
            var connectedServices = services.GetRequiredService<Agentstration.ConnectedServices.ConnectedServiceManagementService>();
            Assert.IsFalse(await toolAccess.IsEnabledAsync(provider.Value, default));
            Assert.IsFalse(await connectedServices.IsTypeEnabledAsync(type, default));
            var states = services.GetRequiredService<IResourceOperationalStateStore>();
            await states.PutAsync(ToolAccessService.Identity(fixture.Tool), true, null, default);
            var blocked = await Assert.ThrowsExactlyAsync<ToolResolutionException>(() => services.GetRequiredService<IToolCatalog>().ResolveAsync(
                new[] { new RuntimeToolReference(fixture.Tool.Name, fixture.Tool.Namespace, ResourceScopeRef.Instance, fixture.Tool.Uid, fixture.Tool.Generation) }, default).AsTask());
            Assert.AreEqual("tool_provider_disabled", blocked.Code);
            var service = new Agentstration.ConnectedServices.Contracts.ConnectedServiceResource
            {
                ApiVersion = ResourceApiVersions.CoreV1, Kind = "ConnectedService", ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "type-consumer" },
                Definition = new() { DisplayName = "Type consumer", Options = JsonSerializer.SerializeToElement(new { }), Type = new()
                    { Type = new(type.Name, ResourceScopeRef.Instance, type.Namespace), TypeUid = type.Uid, Version = "1.0.0", SchemaDigest = "sha256:fixture" } }
            };
            var disabledType = await Assert.ThrowsExactlyAsync<Agentstration.ConnectedServices.ConnectedServiceValidationException>(() => connectedServices.ValidateForCreateAsync(service, default));
            StringAssert.Contains(disabledType.Message, "disabled");
            Assert.IsTrue((await related.SetActivationAsync(fixture.Registration.Uid, command, default)).All(item => !item.Applied));
            inventory = await related.GetAsync(fixture.Registration.Uid, default);
            Assert.IsTrue(inventory.Resources.Where(item => selected.Contains(item.Resource.Uid)).All(item => item.Enabled == false));
            await Assert.ThrowsExactlyAsync<ResourceAccessPolicyException>(() => related.SetActivationAsync(fixture.Registration.Uid,
                command with { ResourceUids = [Guid.NewGuid()] }, default));
            Assert.IsTrue((await related.SetActivationAsync(fixture.Registration.Uid, command with { Enabled = true,
                OperationalETags = inventory.Resources.ToDictionary(item => item.Resource.Uid, item => item.OperationalETag) }, default)).All(item => item.Applied));
            Assert.IsTrue(await toolAccess.IsEnabledAsync(provider.Value, default));
            Assert.IsTrue(await connectedServices.IsTypeEnabledAsync(type, default));
            await connectedServices.ValidateForCreateAsync(service, default);
            Assert.AreEqual(beforeProvider, JsonSerializer.Serialize((await store.GetExactAsync<ToolProviderResource>(providerAddress, default))!.Value));
            Assert.AreEqual(beforeType, JsonSerializer.Serialize((await store.GetExactAsync<Agentstration.ConnectedServices.Contracts.ConnectedServiceTypeResource>(
                new(ResourceScopeRef.Instance, type.Namespace, type.Kind, type.Name), default))!.Value));
            foreach (var item in selected) Assert.IsNull(await services.GetRequiredService<IResourceAccessPolicyService>().GetAsync(item, default));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private static ResourceRelatedAccessRequest Request(ResourceRelatedAccessSnapshot snapshot, ResourceScopeRef scope, ResourceRelatedAccessMode mode) =>
        new(scope, mode, snapshot.MembershipToken, snapshot.Resources.ToDictionary(value => value.Resource.Uid, value => value.Policy?.ETag));

    private static async Task<Fixture> SeedAsync(IServiceProvider services)
    {
        var store = services.GetRequiredService<IResourceStore>();
        var registration = await store.PutExactAsync(ResourceScopeRef.Instance, new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = ExtensionKinds.ExtensionRegistration, ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "access-fixture" }, Generation = 1,
            Definition = new() { DisplayName = "Access fixture", Endpoint = new("http://localhost:1"), ExpectedExtensionId = "tests.access" }
        }, null, true, default);
        using var governance = services.GetRequiredService<IResourceGovernanceContext>().Push(ResourceGovernance.Extension(
            $"{ResourceScopeRef.Instance.Value}/{ExtensionKinds.ExtensionRegistration}/default/access-fixture", "tests.access", "1.0.0", registration.Value.Uid));
        await store.PutExactAsync(ResourceScopeRef.Instance, new ExtensionBundleInstallationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = ExtensionKinds.ExtensionBundleInstallation,
            ScopeRef = ResourceScopeRef.Instance, Metadata = new() { Name = "fixture-bundle" }, Generation = 1,
            Definition = new()
            {
                Registration = new(registration.Value.Name, ResourceScopeRef.Instance, ResourceNamespace.Default),
                ExtensionId = "tests.access", ExtensionVersion = "1.0.0", BundleId = "fixture", BundleVersion = "1.0.0",
                BundleDigest = new string('a', 64), State = ExtensionBundleInstallationState.Installed
            }
        }, null, true, default);
        var provider = await store.PutExactAsync(ResourceScopeRef.Instance, new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = ToolResourceKinds.ToolProvider, ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "access-fixture" }, Generation = 1,
            Definition = new() { DisplayName = "Fixture provider", ProviderType = ToolProviderType.Aep,
                Aep = new() { Extension = new("access-fixture", ResourceScopeRef.Instance, ResourceNamespace.Default) } }
        }, null, true, default);
        var tool = await store.PutExactAsync(ResourceScopeRef.Instance, new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = ToolResourceKinds.Tool, ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "fixture-read" }, Generation = 1,
            Definition = new() { DisplayName = "Fixture read", Enabled = false, ExternalId = "read",
                Provider = new(provider.Value.Name, ResourceScopeRef.Instance, ResourceNamespace.Default),
                Discovery = new() { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch },
                Schema = new() { Input = JsonSerializer.SerializeToElement(new { type = "object" }) } }
        }, null, true, default);
        var set = await store.PutExactAsync(ResourceScopeRef.Instance, new ToolSetResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = ToolResourceKinds.ToolSet, ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "fixture-reads" }, Generation = 1,
            Definition = new() { DisplayName = "Fixture reads", Members = [new() { Tool = new(tool.Value.Name,
                ResourceScopeRef.Instance, ResourceNamespace.Default), ToolUid = tool.Value.Uid, ToolGeneration = tool.Value.Generation,
                Capability = "read", Route = "default" }] }
        }, null, true, default);
        var flow = await services.GetRequiredService<Agentstration.Flows.Application.FlowService>().CreateExactAsync(
            ResourceScopeRef.Instance, new("fixture-flow", null, "1.0.0", true,
                new Agentstration.Flows.DirectFlowDefinition(new Agentstration.Flows.FlowTargetReference(
                    Agentstration.Flows.FlowTargetKind.Agent, "assistant"))), ResourceNamespace.Default, default);
        return new(new(registration.Value.Uid, ResourceScopeRef.Instance, registration.Value.Namespace, registration.Value.Kind), tool.Value, set.Value.Uid, flow.Value.Uid);
    }

    private static async Task<IHost> OpenAsync(string directory)
    {
        var builder = Host.CreateApplicationBuilder(); builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new LocalBootstrapOptions { GrantPlatformAdministrator = true });
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(directory, "keys")));
        builder.Services.AddAgentstration(new AgentstrationCompositionOptions { DataDirectory = directory, EnableHostedServices = false });
        var host = builder.Build();
        using var system = host.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        await host.Services.GetRequiredService<IAgentstrationStorageInitializer>().InitializeAsync(default);
        await host.Services.GetRequiredService<Agentstration.Agents.AgentManagementService>().InitializeAsync(default);
        await host.Services.GetRequiredService<Agentstration.Flows.Application.FlowService>().InitializeAsync(default);
        await host.Services.GetRequiredService<Agentstration.Flows.Application.FlowRunService>().InitializeAsync(default);
        _ = await host.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        return host;
    }

    private sealed record Fixture(ResourceAccessIdentity Registration, ToolResource Tool, Guid SetUid, Guid FlowUid);
}
