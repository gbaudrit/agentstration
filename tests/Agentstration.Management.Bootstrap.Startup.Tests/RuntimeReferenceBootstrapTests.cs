using System.Globalization;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Runtime;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task InitialReferenceProfilePreservesOmissionAndSealsBuiltInDefaults()
    {
        using var directory = new TemporaryDirectory();
        await using var catalog = await ReferenceBootstrapFixture.CreateAsync(directory.Path);
        using var system = catalog.SystemScope();
        catalog.Profile("initial", "instance", """
            kind: RuntimeReferenceDefaults
            metadata: { name: initial }
            definition:
              builtins: { defaultEnabled: false }
            """, """
            kind: RuntimeReferencePolicy
            metadata: { name: disable-uuid }
            definition:
              ruleId: builtin.uuid
              enabled: false
            """, """
            kind: RuntimeReferenceRule
            metadata: { name: client-id }
            definition:
              displayName: Client IDs
              detector: { type: regex, pattern: '\bCLI-[0-9]{10}\b' }
            """, """
            kind: RuntimeReferencePolicy
            metadata: { name: client-id-policy }
            definition:
              ruleId: client-id
              contexts: { toolResults: enforce, history: inherit }
            """);
        var selection = new BootstrapProfileSelection(["initial"]);
        var original = await catalog.Policies.ReadAsync(ResourceScopeRef.Instance, default);
        Assert.IsTrue(original.Local.BuiltinsDefaultEnabled);
        Assert.IsNull(original.Local.BuiltinsEnabled);

        var manual = await catalog.Bootstrap.PreviewAsync(selection, default, catalog.Admin);
        Assert.IsFalse(manual.CanApply);
        StringAssert.StartsWith(manual.Resources[0].Details!.Single().Description!, "bootstrap_reference_initial_only");
        Assert.AreEqual(original.Revision, (await catalog.Policies.ReadAsync(ResourceScopeRef.Instance, default)).Revision);

        await catalog.Initialization.BeginAsync(new(false, null), default);
        var execution = await catalog.Bootstrap.ExecutePhaseAsync(selection, BootstrapStartupPhase.All, default, startupTargetLevel: "instance");
        Assert.IsNull(execution.Error, execution.Error);
        var applied = await catalog.Policies.ReadAsync(ResourceScopeRef.Instance, default);
        Assert.IsFalse(applied.Local.BuiltinsDefaultEnabled);
        Assert.IsNull(applied.Local.BuiltinsEnabled);
        Assert.AreEqual(false, applied.Local.Policies.Single(p => p.RuleId == "builtin.uuid").Enabled);
        Assert.IsNull(applied.Local.Policies.Single(p => p.RuleId == "client-id").Enabled);
        Assert.AreEqual(true, applied.Local.Policies.Single(p => p.RuleId == "client-id").Contexts![ReferenceOrigin.ToolResults]);

        var tenant = await catalog.Policies.ReadAsync(catalog.TenantScope, default);
        Assert.IsFalse(tenant.Rules.Single(r => r.Rule.Id == "builtin.url").Activation.Enabled);
        var optIn = catalog.Policies.Validate(tenant, tenant.Local with { Policies = [new("builtin.url", true)] });
        Assert.IsTrue(optIn.Rules.Single(r => r.Rule.Id == "builtin.url").Activation.Enabled);
        Assert.ThrowsExactly<ReferencePolicyException>(() =>
            catalog.Policies.Validate(tenant, tenant.Local with { Policies = [new("builtin.uuid", true)] }));

        await catalog.Initialization.BeginAsync(null, default);
        await Assert.ThrowsExactlyAsync<BootstrapReferenceException>(() => catalog.Initialization.BeginAsync(new(true, false), default));
        var rerun = await catalog.Bootstrap.ExecutePhaseAsync(selection, BootstrapStartupPhase.All, default, startupTargetLevel: "instance");
        Assert.IsNull(rerun.Error, rerun.Error);
        Assert.AreEqual(applied.Revision, (await catalog.Policies.ReadAsync(ResourceScopeRef.Instance, default)).Revision);
    }

    [TestMethod]
    public async Task InitialBuiltInGroupProhibitionLeavesCustomRulesAvailable()
    {
        using var directory = new TemporaryDirectory();
        await using var catalog = await ReferenceBootstrapFixture.CreateAsync(directory.Path);
        using var system = catalog.SystemScope();
        catalog.Profile("initial", "instance", """
            kind: RuntimeReferenceDefaults
            metadata: { name: initial }
            definition:
              builtins: { enabled: false }
            """, """
            kind: RuntimeReferenceRule
            metadata: { name: custom }
            definition:
              displayName: Custom
              detector: { type: regex, pattern: 'CUSTOM-[0-9]+' }
            """);
        await catalog.Initialization.BeginAsync(new(true, false), default);
        var execution = await catalog.Bootstrap.ExecutePhaseAsync(new(["initial"]), BootstrapStartupPhase.All, default, startupTargetLevel: "instance");
        Assert.IsNull(execution.Error, execution.Error);
        var tenant = await catalog.Policies.ReadAsync(catalog.TenantScope, default);
        Assert.IsTrue(tenant.Rules.Single(r => r.Rule.Id == "custom").Activation.Enabled);
        var url = tenant.Rules.Single(r => r.Rule.Id == "builtin.url");
        Assert.IsFalse(url.Activation.Enabled);
        Assert.IsTrue(url.Activation.Locked);
        Assert.ThrowsExactly<ReferencePolicyException>(() =>
            catalog.Policies.Validate(tenant, tenant.Local with { Policies = [new("builtin.url", true)] }));
    }

    [TestMethod]
    public async Task ReferenceBootstrapAppliesContextExceptionAndInvalidatesAnOlderPreview()
    {
        using var directory = new TemporaryDirectory();
        await using var catalog = await ReferenceBootstrapFixture.CreateAsync(directory.Path);
        using var system = catalog.SystemScope();
        await catalog.Initialization.BeginAsync(null, default);
        var tenant = await catalog.Policies.ReadAsync(catalog.TenantScope, default);
        var required = new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.ToolResults] = true };
        tenant = await catalog.Policies.WriteAsync(catalog.TenantScope, tenant.Revision, tenant.Local with
        {
            Policies = [new("builtin.url", Contexts: required)]
        }, default);
        catalog.Profile("url-exception", "workspace", """
            kind: RuntimeReferencePolicy
            metadata: { name: exclude-user-url }
            definition:
              ruleId: builtin.url
              contexts: { userMessages: exclude }
            """);
        catalog.Profile("blanket", "workspace", """
            kind: RuntimeReferencePolicy
            metadata: { name: disable-url }
            definition:
              ruleId: builtin.url
              enabled: false
            """);
        var target = new BootstrapApplicationTarget(catalog.TenantScope.TargetId, catalog.WorkspaceScope.TargetId);
        var selection = new BootstrapProfileSelection(["url-exception"], target);
        var denied = await catalog.Bootstrap.PreviewAsync(selection, default, Guid.NewGuid());
        Assert.IsFalse(denied.CanApply);
        var preview = await catalog.Bootstrap.PreviewAsync(selection, default, catalog.Admin);
        Assert.IsTrue(preview.CanApply, preview.Resources.Single().Message);
        Assert.HasCount(0, (await catalog.Policies.ReadAsync(catalog.WorkspaceScope, default)).Local.Policies);
        var blanket = await catalog.Bootstrap.PreviewAsync(new(["blanket"], target), default, catalog.Admin);
        Assert.IsFalse(blanket.CanApply);
        StringAssert.Contains(blanket.Resources.Single().Details!.Single().Description!, catalog.TenantScope.Value);

        var unchanged = await catalog.Bootstrap.ExecuteAsync(selection, default, preview.Digest, actorPrincipalId: catalog.Admin);
        Assert.IsNull(unchanged.Error, unchanged.Error);
        var saved = await catalog.Policies.ReadAsync(catalog.WorkspaceScope, default);
        Assert.IsFalse(saved.Local.Policies.Single().Contexts![ReferenceOrigin.UserMessages]);
        var repeated = await catalog.Bootstrap.PreviewAsync(selection, default, catalog.Admin);
        Assert.AreEqual(BootstrapResourceDisposition.Skip, repeated.Resources.Single().Disposition);
        await catalog.Policies.WriteAsync(catalog.TenantScope, tenant.Revision, tenant.Local with
        {
            Policies = [new("builtin.url", Contexts: new Dictionary<ReferenceOrigin, bool>(required)
            {
                [ReferenceOrigin.UserMessages] = true
            })]
        }, default);
        var stale = await catalog.Bootstrap.ExecuteAsync(selection, default, repeated.Digest, actorPrincipalId: catalog.Admin);
        Assert.IsNotNull(stale.Error);
        Assert.HasCount(0, stale.Resources);
        var next = await catalog.Bootstrap.PreviewAsync(selection, default, catalog.Admin);
        Assert.IsFalse(next.CanApply);
        StringAssert.Contains(next.Resources.Single().Details!.Single().Description!, catalog.TenantScope.Value);
        Assert.IsFalse((await catalog.Policies.ReadAsync(catalog.WorkspaceScope, default)).Local.Policies.Single()
            .Contexts![ReferenceOrigin.UserMessages]);
    }

    [TestMethod]
    public async Task ReferenceBootstrapRetainsInvalidDocumentLocationWithoutWriting()
    {
        using var directory = new TemporaryDirectory();
        await using var catalog = await ReferenceBootstrapFixture.CreateAsync(directory.Path);
        using var system = catalog.SystemScope();
        catalog.Profile("invalid", "instance", """
            kind: RuntimeReferenceRule
            metadata: { name: malformed }
            definition:
              displayName: Malformed
              detector: { type: regex, pattern: '[' }
            """, """
            kind: RuntimeReferenceRule
            metadata: { name: builtin.url }
            definition:
              displayName: Reserved
              detector: { type: regex, pattern: 'foo' }
            """, """
            kind: RuntimeReferencePolicy
            metadata: { name: unknown }
            definition:
              ruleId: missing
              enabled: true
            """);
        var preview = await catalog.Bootstrap.PreviewAsync(new(["invalid"]), default, catalog.Admin);

        Assert.IsFalse(preview.CanApply);
        Assert.HasCount(3, preview.Resources);
        Assert.IsTrue(preview.Resources.All(r => r.Disposition == BootstrapResourceDisposition.Invalid));
        Assert.HasCount(3, preview.Resources.Select(r => r.Location).Distinct());
        Assert.HasCount(0, (await catalog.Policies.ReadAsync(ResourceScopeRef.Instance, default)).Local.Rules);
    }

    [TestMethod]
    public async Task ReferenceCatalogPreservesIdentityAcrossSerializationScopesAndRestart()
    {
        using var directory = new TemporaryDirectory();
        const string ruleId = "crm-client";
        const string sample = "CLI-1234567890";
        var definition = new ReferenceRuleDefinition(ruleId, "Client IDs", @"\bCLI-[0-9]{10}\b");
        var decisions = new ReferenceRulePolicy(ruleId, false);
        string revision;
        Guid admin;
        ResourceScopeRef tenantScope;
        ResourceScopeRef workspaceScope;
        ResourceScopeRef siblingScope;
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            await using (var catalog = await ReferenceBootstrapFixture.CreateAsync(directory.Path))
            {
                using var system = catalog.SystemScope();
                (admin, tenantScope, workspaceScope) = (catalog.Admin, catalog.TenantScope, catalog.WorkspaceScope);
                siblingScope = await catalog.AddSiblingWorkspaceAsync();
                var initial = await catalog.Policies.ReadAsync(workspaceScope, default);
                CollectionAssert.AreEqual(new[] { "builtin.url", "builtin.uuid" },
                    initial.Rules.Select(entry => entry.Rule.Id).ToArray());
                Assert.IsEmpty(initial.Local.Policies);
                Assert.IsEmpty(initial.Local.Rules);
                Assert.IsEmpty(initial.Local.Processors);
                Assert.IsTrue(initial.Rules.All(entry => entry.Activation is { Enabled: true, Locked: false }));

                var reserved = await Assert.ThrowsExactlyAsync<ReferencePolicyException>(() =>
                    catalog.Policies.WriteAsync(workspaceScope, initial.Revision, initial.Local with
                    {
                        Rules = [definition with { Id = "builtin.url" }]
                    }, default));
                Assert.AreEqual("invalid_definition", reserved.Code);

                var loaded = await catalog.Policies.WriteAsync(workspaceScope, initial.Revision, initial.Local with
                {
                    Rules = [definition],
                    Policies = [decisions]
                }, default);
                var serialized = JsonSerializer.Serialize(loaded.Local);
                var imported = JsonSerializer.Deserialize<ReferencePolicyLayer>(serialized);
                Assert.IsNotNull(imported);
                Assert.AreEqual(definition, imported.Rules.Single());
                Assert.AreEqual(decisions, imported.Policies.Single());
                var renamed = await catalog.Policies.WriteAsync(workspaceScope, loaded.Revision, imported with
                {
                    Rules = [imported.Rules.Single() with { DisplayName = "Identifiants clients" }]
                }, default);
                revision = renamed.Revision;

                var sibling = await catalog.Policies.ReadAsync(siblingScope, default);
                Assert.IsFalse(sibling.Rules.Any(entry => entry.Rule.Id == ruleId));
                await catalog.Policies.WriteAsync(siblingScope, sibling.Revision, sibling.Local with
                {
                    Rules = [definition with { Pattern = @"\bCUSTOMER-[0-9]+\b" }]
                }, default);
                var tenant = await catalog.Policies.ReadAsync(tenantScope, default);
                var conflict = await Assert.ThrowsExactlyAsync<ReferencePolicyException>(() =>
                    catalog.Policies.WriteAsync(tenantScope, tenant.Revision, tenant.Local with { Rules = [definition] }, default));
                Assert.AreEqual("duplicate_id", conflict.Code);
            }

            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("tr-TR");
            await using var reopened = await ReferenceBootstrapFixture.CreateAsync(directory.Path,
                (admin, tenantScope, workspaceScope), new("test-enrichment", 10, [ReferenceOrigin.ToolResults]));
            var reloaded = await reopened.Policies.ReadAsync(workspaceScope, default);
            CollectionAssert.AreEqual(new[] { "builtin.url", "builtin.uuid", ruleId },
                reloaded.Rules.Select(entry => entry.Rule.Id).ToArray());
            Assert.AreEqual(revision, reloaded.Revision);
            CollectionAssert.AreEqual(new[] { "test-enrichment", ReferencePolicyEvaluator.References },
                reloaded.Processors.Select(processor => processor.Id).ToArray());
            Assert.AreEqual(decisions, reloaded.Local.Policies.Single());
            var disabled = reloaded.Rules.Single(entry => entry.Rule.Id == ruleId);
            Assert.AreEqual("Identifiants clients", disabled.Rule.DisplayName);
            Assert.IsFalse(disabled.Activation.Enabled);
            var simulator = new ReferenceSimulator(new ReferencePolicyEvaluator());
            var request = new ReferenceSimulationRequest(workspaceScope, sample, ReferenceOrigin.ToolResults);
            Assert.AreEqual(sample, simulator.Simulate(reloaded, request, default).Output);
            var isolated = simulator.Simulate(reloaded, request with { RuleId = ruleId }, default);
            Assert.AreEqual(ruleId, isolated.Matches.Single().RuleId);
            var independent = await reopened.Policies.ReadAsync(siblingScope, default);
            Assert.AreEqual(@"\bCUSTOMER-[0-9]+\b", independent.Local.Rules.Single().Pattern);
            Assert.IsEmpty(independent.Local.Policies);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    private sealed class ReferenceBootstrapFixture(
        ServiceProvider services, string directory, Guid admin, ResourceScopeRef tenantScope, ResourceScopeRef workspaceScope)
        : IAsyncDisposable
    {
        public Guid Admin { get; } = admin;
        public ResourceScopeRef TenantScope { get; } = tenantScope;
        public ResourceScopeRef WorkspaceScope { get; } = workspaceScope;
        public IRuntimeReferencePolicies Policies => services.GetRequiredService<IRuntimeReferencePolicies>();
        public RuntimeReferenceBootstrapInitialization Initialization => services.GetRequiredService<RuntimeReferenceBootstrapInitialization>();
        public DeclarativeBootstrapService Bootstrap { get; } = services.GetRequiredService<DeclarativeBootstrapService>();

        public static async Task<ReferenceBootstrapFixture> CreateAsync(string directory,
            (Guid Admin, ResourceScopeRef Tenant, ResourceScopeRef Workspace)? existing = null,
            ReferenceProcessorDefinition? contribution = null)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agentstration:Bootstrap:Path"] = directory,
            }).Build();
            var requests = new CurrentRequestContext();
            var serviceCollection = new ServiceCollection()
                .AddSingleton(TimeProvider.System)
                .AddSingleton<ICurrentRequestContext>(requests)
                .AddSingleton<IRequestContextScopeFactory>(requests)
                .AddSqliteResourceManagement($"Data Source={Path.Combine(directory, "bootstrap.db")};Pooling=False")
                .AddSingleton<IPlatformAuthorizationService, PlatformAuthorizationService>()
                .AddSingleton<ReferencePolicyEvaluator>()
                .AddSingleton<IRuntimeReferencePolicies, RuntimeReferencePolicies>()
                .AddSingleton<RuntimeReferenceBootstrapInitialization>()
                .AddSingleton<BootstrapRuntimeReferenceCatalog>()
                .AddSingleton<IBootstrapResourceHandler, RuntimeReferenceDefaultsBootstrapResourceHandler>()
                .AddSingleton<IBootstrapResourceHandler, RuntimeReferenceRuleBootstrapResourceHandler>()
                .AddSingleton<IBootstrapResourceHandler, RuntimeReferencePolicyBootstrapResourceHandler>()
                .AddSingleton(provider => new DeclarativeBootstrapService(configuration,
                    new(configuration, new TestHostEnvironment(directory)),
                    provider.GetServices<IBootstrapResourceHandler>(),
                    NullLogger<DeclarativeBootstrapService>.Instance));
            if (contribution is not null) serviceCollection.AddSingleton(contribution);
            var provider = serviceCollection.BuildServiceProvider();
            var identities = provider.GetRequiredService<IIdentityStore>();
            using var system = requests.PushSystem();
            await provider.GetRequiredService<IResourceStore>().InitializeAsync(default);
            if (existing is { } saved)
                return new(provider, directory, saved.Admin, saved.Tenant, saved.Workspace);

            var (admin, tenant, workspace) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var now = DateTimeOffset.UtcNow;
            await identities.AddPrincipalAsync(new(admin, PrincipalKind.Human, "Administrator", null, PrincipalStatus.Active, now), default);
            await identities.AddPlatformAdministratorAsync(new(admin, now), default);
            await identities.AddTenantAsync(new(tenant, "crm", "CRM", TenantStatus.Active, now), default);
            await identities.AddWorkspaceAsync(new(workspace, tenant, "customers", "Customers", WorkspaceStatus.Active, now), default);
            return new(provider, directory, admin, ResourceScopeRef.Tenant(tenant), ResourceScopeRef.Workspace(workspace));
        }

        public async Task<ResourceScopeRef> AddSiblingWorkspaceAsync()
        {
            var id = Guid.NewGuid();
            await services.GetRequiredService<IIdentityStore>().AddWorkspaceAsync(
                new(id, TenantScope.TargetId!.Value, "suppliers", "Suppliers", WorkspaceStatus.Active, DateTimeOffset.UtcNow), default);
            return ResourceScopeRef.Workspace(id);
        }

        public void Profile(string name, string scope, params string[] documents)
        {
            var profile = Directory.CreateDirectory(Path.Combine(directory, name));
            File.WriteAllText(Path.Combine(profile.FullName, "profile.yaml"), DeclarativeBootstrapTests.Profile(name, scope));
            File.WriteAllText(Path.Combine(profile.FullName, "10-runtime.yaml"),
                string.Join("\n---\n", documents.Select(document => $"apiVersion: {ResourceApiVersions.CoreV1}\n{document}")));
        }

        public IDisposable SystemScope() => services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }
}
