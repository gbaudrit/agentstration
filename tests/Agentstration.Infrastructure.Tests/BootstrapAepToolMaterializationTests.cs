using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapAepToolMaterializationTests
{
    private const string ExtensionId = "fixture.extension";
    private const string ExtensionVersion = "1.0.0";
    private const string RegistrationName = "fixture";
    private const string Recall = "fixture_recall";
    private const string Retain = "fixture_retain";
    private const string Sibling = "untouched";
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Default;
    private static readonly Uri Endpoint = new("http://127.0.0.1:19002/");
    private static readonly ScopedResourceAddress Provider = new(Scope, Namespace, ToolResourceKinds.ToolProvider, RegistrationName);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ApprovalMaterializesOneToolInTheApprovedStateAndReopensWithoutRepeatingDiscovery(bool enableOnCreate)
    {
        var root = Directory.CreateTempSubdirectory("bootstrap-exact-aep-tool-");
        var clock = new FakeTimeProvider();
        var actor = Guid.NewGuid();
        var discovery = new FixtureDiscovery();
        using var interrupted = new CancellationTokenSource();
        try
        {
            var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            BootstrapAepInstallationPin pin;
            string application;
            string providerETag;
            string siblingETag;
            string toolETag;
            Guid toolUid;
            await using (var host = Host(connection, clock, new InterruptAfterCommit(interrupted)))
            {
                var store = host.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
                pin = await SeedInstallationAsync(store);
                siblingETag = (await SeedSiblingAsync(store)).ETag;
                var worker = Worker(host, clock, actor, discovery);
                var target = Selection(pin, Recall, 2, enableOnCreate);

                var tooFew = (await worker.PreviewAsync(Selection(pin, Recall, 1), actor, default)).DeclarativePlan!;
                Assert.IsFalse(tooFew.CanApprove);
                Assert.Contains("bootstrap_plan_effect_budget_exceeded", tooFew.Issues.Select(issue => issue.Code));
                Assert.IsNull(await store.GetExactAsync<ToolProviderResource>(Provider, default));
                Assert.IsNull(await store.GetExactAsync<ToolResource>(Tool(Recall), default));

                var plan = (await worker.PreviewAsync(target, actor, default)).DeclarativePlan!;
                Assert.IsTrue(plan.CanApprove);
                if (enableOnCreate)
                {
                    Assert.Contains("aep-tool-enable-on-create", plan.Actions[1].Reasons);
                    var disabled = (await worker.PreviewAsync(Selection(pin, Recall, 2), actor, default)).DeclarativePlan!;
                    Assert.AreNotEqual(disabled.Fingerprint, plan.Fingerprint);
                }
                CollectionAssert.AreEqual(new[] { Provider.Address, Tool(Recall).Address }, plan.Actions.Select(action => action.Resource!.Value).ToArray());
                CollectionAssert.AreEqual(new[] { plan.Actions[0].Id }, plan.Actions[1].DependsOn.ToArray());
                application = await StartAsync(worker, target, plan, actor);
                Assert.IsTrue(await worker.ProcessNextAsync(default));
                providerETag = (await store.GetExactAsync<ToolProviderResource>(Provider, default))!.ETag;
                Assert.IsNull(await store.GetExactAsync<ToolResource>(Tool(Recall), default));

                await Assert.ThrowsAsync<OperationCanceledException>(() => worker.ProcessNextAsync(interrupted.Token));
                var created = (await store.GetExactAsync<ToolResource>(Tool(Recall), default))!;
                Assert.AreEqual(enableOnCreate, created.Value.Definition.Enabled);
                Assert.AreEqual(Recall, created.Value.Definition.ExternalId);
                Assert.IsTrue(created.Value.SupportsActivation);
                Assert.IsNotNull(created.Value.Governance.AppliedBy);
                toolUid = created.Value.Uid;
                toolETag = created.ETag;
            }

            clock.Advance(TimeSpan.FromMinutes(3));
            await using var reopened = Host(connection, clock, new ResourceGovernanceContext());
            using var reopenedScope = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
            var database = reopened.GetRequiredService<IResourceStore>();
            var resumed = Worker(reopened, clock, actor, discovery);
            var priorReads = discovery.Reads.Count;
            Assert.IsTrue(await resumed.ProcessNextAsync(default));
            Assert.AreEqual(priorReads, discovery.Reads.Count);
            var recorded = (await resumed.GetApplicationAsync(application, actor, default))!.Definition;
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, recorded.Status);
            Assert.AreEqual(providerETag, recorded.DeclarativeExecution!.Steps[0].Receipt?.Revision?.ETag);
            Assert.AreEqual(toolETag, recorded.DeclarativeExecution.Steps[1].Receipt?.Revision?.ETag);
            Assert.AreEqual(toolUid, recorded.DeclarativeExecution.Steps[1].Receipt?.Revision?.Uid);
            Assert.AreEqual(1, recorded.DeclarativeExecution.Steps[1].Attempts);
            Assert.AreEqual(enableOnCreate, (await database.GetExactAsync<ToolResource>(Tool(Recall), default))!.Value.Definition.Enabled);

            var enableExisting = Selection(pin, Recall, 2, enableOnCreate: true);
            if (enableOnCreate)
            {
                var retained = (await resumed.PreviewAsync(enableExisting, actor, default)).DeclarativePlan!;
                Assert.AreEqual(BootstrapDeclarativeActionKind.Retain, retained.Actions[1].Kind);
            }
            else
            {
                var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(
                    () => resumed.PreviewAsync(enableExisting, actor, default));
                Assert.AreEqual("bootstrap_aep_tool_activation_requires_separate_approval", failure.Message);
            }

            Assert.IsNull(await database.GetExactAsync<ToolResource>(Tool(Retain), default));

            var next = Selection(pin, Retain, 1);
            var nextPlan = (await resumed.PreviewAsync(next, actor, default)).DeclarativePlan!;
            Assert.IsTrue(nextPlan.CanApprove);
            Assert.AreEqual(BootstrapDeclarativeActionKind.Retain, nextPlan.Actions[0].Kind);
            Assert.AreEqual(providerETag, nextPlan.Actions[0].ExpectedRevision?.ETag);
            Assert.AreEqual(BootstrapDeclarativeActionKind.Create, nextPlan.Actions[1].Kind);
            _ = await StartAsync(resumed, next, nextPlan, actor);
            Assert.IsTrue(await resumed.ProcessNextAsync(default));
            Assert.IsTrue(await resumed.ProcessNextAsync(default));
            Assert.AreEqual(providerETag, (await database.GetExactAsync<ToolProviderResource>(Provider, default))!.ETag);
            Assert.AreEqual(siblingETag, (await database.GetExactAsync<ToolResource>(Tool(Sibling), default))!.ETag);
            Assert.AreEqual(toolETag, (await database.GetExactAsync<ToolResource>(Tool(Recall), default))!.ETag);
            Assert.IsFalse((await database.GetExactAsync<ToolResource>(Tool(Retain), default))!.Value.Definition.Enabled);
            Assert.IsTrue(discovery.Reads.All(contribution => contribution is Recall or Retain));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task AChangedMcpMappingRequiresNewApprovalBeforeEitherNativeWrite()
    {
        var root = Directory.CreateTempSubdirectory("bootstrap-aep-tool-drift-");
        try
        {
            var clock = new FakeTimeProvider();
            var actor = Guid.NewGuid();
            var discovery = new FixtureDiscovery();
            var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            await using var host = Host(connection, clock, new ResourceGovernanceContext());
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            var worker = Worker(host, clock, actor, discovery);
            var selection = Selection(await SeedInstallationAsync(store), Recall, 2);
            var approved = (await worker.PreviewAsync(selection, actor, default)).DeclarativePlan!;
            var application = await StartAsync(worker, selection, approved, actor);
            discovery.MappingDigest = "sha256:" + new string('b', 64);

            Assert.IsTrue(await worker.ProcessNextAsync(default));
            var record = (await worker.GetApplicationAsync(application, actor, default))!.Definition.DeclarativeExecution!;
            Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, record.Steps[0].State);
            Assert.AreEqual(BootstrapDeclarativeStepState.Pending, record.Steps[1].State);
            Assert.IsNull(await store.GetExactAsync<ToolProviderResource>(Provider, default));
            Assert.IsNull(await store.GetExactAsync<ToolResource>(Tool(Recall), default));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task EnableOnCreateRejectsStoreToolsAndDetectsNewStoreBindingAfterApproval()
    {
        var root = Directory.CreateTempSubdirectory("bootstrap-aep-tool-store-");
        try
        {
            var clock = new FakeTimeProvider();
            var actor = Guid.NewGuid();
            var discovery = new FixtureDiscovery();
            var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            await using var host = Host(connection, clock, new ResourceGovernanceContext());
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            var worker = Worker(host, clock, actor, discovery);
            var selection = Selection(await SeedInstallationAsync(store), Recall, 2, enableOnCreate: true);
            discovery.RequiresStoreProfile = true;

            var refused = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(
                () => worker.PreviewAsync(selection, actor, default));
            Assert.AreEqual("bootstrap_aep_tool_activation_requires_separate_approval", refused.Message);

            discovery.RequiresStoreProfile = false;
            var approved = (await worker.PreviewAsync(selection, actor, default)).DeclarativePlan!;
            var application = await StartAsync(worker, selection, approved, actor);
            discovery.RequiresStoreProfile = true;

            Assert.IsTrue(await worker.ProcessNextAsync(default));
            var execution = (await worker.GetApplicationAsync(application, actor, default))!.Definition.DeclarativeExecution!;
            Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, execution.Steps[0].State);
            Assert.IsNull(await store.GetExactAsync<ToolProviderResource>(Provider, default));
            Assert.IsNull(await store.GetExactAsync<ToolResource>(Tool(Recall), default));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ScopedToolUsesItsOwnInstallationEvenWhenAnInstanceProviderHasTheSameName(bool useWorkspace)
    {
        var root = Directory.CreateTempSubdirectory("bootstrap-aep-tool-scoped-");
        try
        {
            var clock = new FakeTimeProvider();
            var actor = Guid.NewGuid();
            var discovery = new FixtureDiscovery();
            var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            await using var host = Host(connection, clock, new ResourceGovernanceContext());
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            var identities = host.GetRequiredService<IIdentityStore>();
            var tenant = Guid.NewGuid();
            var workspace = Guid.NewGuid();
            await identities.AddTenantAsync(new(tenant, "aep-owner", "AEP owner", TenantStatus.Active, clock.GetUtcNow()), default);
            await identities.AddWorkspaceAsync(new(workspace, tenant, "aep-owner", "AEP owner", WorkspaceStatus.Active, clock.GetUtcNow()), default);
            var targetScope = useWorkspace ? ResourceScopeRef.Workspace(workspace) : ResourceScopeRef.Tenant(tenant);
            var instancePin = await SeedInstallationAsync(store);
            var targetPin = await SeedInstallationAsync(store, targetScope);
            var worker = Worker(host, clock, actor, discovery);
            var instanceSelection = Selection(instancePin, Recall, 2);
            var instancePlan = (await worker.PreviewAsync(instanceSelection, actor, default)).DeclarativePlan!;
            _ = await StartAsync(worker, instanceSelection, instancePlan, actor);
            Assert.IsTrue(await worker.ProcessNextAsync(default));
            Assert.IsTrue(await worker.ProcessNextAsync(default));
            var original = (await store.GetExactAsync<ToolResource>(Tool(Recall), default))!;

            var requestedTarget = new BootstrapApplicationTarget(tenant, useWorkspace ? workspace : null);
            var foreign = Selection(instancePin, Recall, 2, enableOnCreate: true) with { Target = requestedTarget };
            var refused = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(
                () => worker.PreviewAsync(foreign, actor, default));
            Assert.AreEqual("bootstrap_aep_tool_selection_changed", refused.Message);
            var exact = Selection(targetPin, Recall, 2, enableOnCreate: true) with { Target = requestedTarget };
            var preview = await worker.PreviewAsync(exact, actor, default);
            var plan = preview.DeclarativePlan!;
            Assert.IsTrue(plan.CanApprove);
            Assert.AreEqual(targetScope, plan.Target.ExistingScope);
            Assert.AreEqual(requestedTarget, preview.Target);
            Assert.IsTrue(plan.Actions.All(action => action.Owner == targetScope));
            var application = await StartAsync(worker, exact, plan, actor);
            Assert.IsTrue(await worker.ProcessNextAsync(default));
            Assert.IsTrue(await worker.ProcessNextAsync(default));

            var storedTool = (await store.GetExactAsync<ToolResource>(Tool(Recall) with { ScopeRef = targetScope }, default))!;
            Assert.IsTrue(storedTool.Value.Definition.Enabled);
            Assert.AreNotEqual(original.Value.Uid, storedTool.Value.Uid);
            Assert.AreEqual(targetScope, storedTool.Value.Definition.Provider!.ScopeRef);
            var applied = (await worker.GetApplicationAsync(application, actor, default))!.Definition;
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Status);
            Assert.AreEqual(storedTool.ETag, applied.DeclarativeExecution!.Steps[1].Receipt?.Revision?.ETag);
            Assert.AreEqual(original.ETag, (await store.GetExactAsync<ToolResource>(Tool(Recall), default))?.ETag);
        }
        finally { root.Delete(recursive: true); }
    }

    private static BootstrapProfileSelection Selection(BootstrapAepInstallationPin pin, string contribution, int budget, bool enableOnCreate = false) => new([])
    {
        DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, budget)
        {
            MaterializeAepTool = new(pin, contribution) { EnableOnCreate = enableOnCreate }
        }
    };

    private static async Task<string> StartAsync(BootstrapProfileManagementService worker, BootstrapProfileSelection selection,
        BootstrapDeclarativePlan plan, Guid actor) => (await worker.StartAsync(new([], plan.Fingerprint, selection.Target, RequestId: Guid.NewGuid())
        { DeclarativePlanOptions = selection.DeclarativePlanOptions }, actor, default)).Name;

    private static ScopedResourceAddress Tool(string id) =>
        new(Scope, Namespace, ToolResourceKinds.Tool, ToolManagementService.ToolResourceName(RegistrationName, id));

    private static ServiceProvider Host(string connection, TimeProvider clock, IResourceGovernanceContext governance) => new ServiceCollection()
        .AddSingleton(clock).AddSingleton<CurrentRequestContext>()
        .AddSingleton<ICurrentRequestContext>(provider => provider.GetRequiredService<CurrentRequestContext>())
        .AddSingleton(governance).AddSqliteResourceManagement(connection).BuildServiceProvider();

    private static BootstrapProfileManagementService Worker(IServiceProvider host, TimeProvider clock, Guid actor, FixtureDiscovery discovery)
    {
        var context = host.GetRequiredService<CurrentRequestContext>();
        var store = host.GetRequiredService<IResourceStore>();
        var scopes = host.GetRequiredService<IResourceScopeResolver>();
        var identities = host.GetRequiredService<IIdentityStore>();
        var governance = host.GetRequiredService<IResourceGovernanceContext>();
        var platform = new Mock<IPlatformAuthorizationService>(MockBehavior.Strict);
        platform.Setup(service => service.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var operations = new ResourceScopeOperationService(context, context, Mock.Of<IAuthorizationService>(MockBehavior.Strict),
            platform.Object, identities, scopes);
        var tools = new ToolManagementService(store, new ResourceReferenceResolver(store, scopes), operations, [discovery], clock, governance);
        return new(null!, null!, null!, identities, platform.Object, context, store, Mock.Of<ISecurityAuditWriter>(), clock, new(),
            aepTools: new(store, tools, governance));
    }

    private static async Task<BootstrapAepInstallationPin> SeedInstallationAsync(IResourceStore store, ResourceScopeRef? owner = null)
    {
        var registrationScope = owner ?? Scope;
        var instanceId = Guid.NewGuid();
        var registration = await store.PutExactAsync(registrationScope, new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = registrationScope,
            Generation = 1,
            Kind = ExtensionKinds.ExtensionRegistration,
            Metadata = new() { Name = RegistrationName, Namespace = Namespace },
            Definition = new()
            {
                DisplayName = "Fixture",
                ExpectedExtensionId = ExtensionId,
                Endpoint = Endpoint,
                EnrollmentMode = AepEnrollmentMode.PairingCode,
                AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
                Credential = new("fixture-secret", registrationScope, Namespace)
            }
        }, null, true, default);
        var enrollment = await store.PutExactAsync(Scope, new AepEnrollmentRequestResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Scope,
            Generation = 1,
            Kind = ExtensionKinds.AepEnrollmentRequest,
            Metadata = new() { Name = instanceId.ToString("N"), Namespace = Namespace },
            Definition = new()
            {
                InstanceId = instanceId,
                TargetScopeRef = registrationScope,
                ExtensionId = ExtensionId,
                ExtensionName = "Fixture",
                ExtensionVersion = ExtensionVersion,
                Endpoint = Endpoint,
                EnrollmentMode = AepEnrollmentMode.PairingCode,
                State = AepEnrollmentState.Available,
                RegistrationName = RegistrationName,
                AnnouncedAt = DateTimeOffset.UnixEpoch
            }
        }, null, true, default);
        return new(ExtensionId, ExtensionVersion, instanceId,
            new(registration.Value.Uid, registration.Value.Generation, registration.ETag),
            new(enrollment.Value.Uid, enrollment.Value.Generation, enrollment.ETag));
    }

    private static Task<StoredResource<ToolResource>> SeedSiblingAsync(IResourceStore store) => store.PutExactAsync(Scope, new ToolResource
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        ScopeRef = Scope,
        Generation = 1,
        Kind = ToolResourceKinds.Tool,
        Metadata = new() { Name = Tool(Sibling).Name, Namespace = Namespace },
        Definition = new()
        {
            DisplayName = "Keep this Tool",
            Provider = new(RegistrationName, Scope, Namespace),
            ExternalId = Sibling,
            Discovery = new() { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch }
        }
    }, null, true, default);

    private sealed class FixtureDiscovery : IToolProviderDiscovery, IExactAepToolDiscovery
    {
        public List<string> Reads { get; } = [];
        public string MappingDigest { get; set; } = "sha256:" + new string('a', 64);
        public bool RequiresStoreProfile { get; set; }

        public bool Supports(ToolProviderType providerType) => providerType == ToolProviderType.Aep;

        public Task<ToolProviderDiscoveryResult> DiscoverAsync(ToolProviderResource provider, CancellationToken cancellationToken) =>
            throw new AssertFailedException("The selected Tool must not refresh the provider catalogue.");

        public Task<ExactAepToolDiscovery> DiscoverToolAsync(ToolProviderResource provider, AepToolDiscoveryInstallation installation,
            string contributionId, CancellationToken cancellationToken)
        {
            Reads.Add(contributionId);
            Assert.AreEqual(ExtensionId, installation.ExtensionId);
            Assert.AreEqual(ExtensionVersion, installation.ExtensionVersion);
            Assert.IsFalse(string.IsNullOrEmpty(installation.RegistrationETag));
            Assert.AreEqual(Provider.Address, provider.Address);
            var schema = JsonSerializer.SerializeToElement(new { type = "object" });
            return Task.FromResult(new ExactAepToolDiscovery(new(contributionId, contributionId, null, schema, null,
                new Dictionary<string, JsonElement>()), MappingDigest)
            {
                RequiresStoreProfile = RequiresStoreProfile
            });
        }
    }

    private sealed class InterruptAfterCommit(CancellationTokenSource interruption) : IResourceGovernanceContext
    {
        private readonly ResourceGovernanceContext inner = new();
        public ResourceGovernance? Current => inner.Current;
        public ResourceGovernance? CurrentFor(ScopedResourceAddress target) => inner.CurrentFor(target);
        public IDisposable Push(ResourceGovernance governance) => inner.Push(governance);
        public IDisposable PushExact(ResourceGovernance governance, ScopedResourceAddress target) => inner.PushExact(governance, target);
        public IDisposable PushBootstrap(ResourceBootstrapApplication application, Func<string, ResourceNamespace, string, ResourceGovernance?, bool> matches,
            Action<ResourceScopeRef, ResourceNamespace, string, string, Guid?> observe) => inner.PushBootstrap(application, matches, observe);
        public ResourceBootstrapApplication? GetBootstrapApplication(string kind, ResourceNamespace ns, string name) =>
            inner.GetBootstrapApplication(kind, ns, name);
        public ResourceBootstrapApplication? GetBootstrapApplication(ScopedResourceAddress target) => inner.GetBootstrapApplication(target);
        public void ObserveBootstrapCreation(ResourceScopeRef scope, ResourceNamespace ns, string kind, string name, Guid? uid)
        {
            inner.ObserveBootstrapCreation(scope, ns, kind, name, uid);
            if (new ScopedResourceAddress(scope, ns, kind, name) == Tool(Recall)) interruption.Cancel();
        }
    }
}
