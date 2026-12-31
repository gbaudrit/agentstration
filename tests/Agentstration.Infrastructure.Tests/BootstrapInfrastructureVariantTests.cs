using Agentstration.Bootstrap.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapInfrastructureVariantTests
{
    [TestMethod]
    [DataRow("ollama", "bootstrap-ollama")]
    [DataRow("foundry", "foundry")]
    public async Task NantesOwnsTwoStableWorkspaceRolesAndSelectsOneInstanceProvider(string variant, string provider)
    {
        var catalog = DeployedCatalog();
        var profiles = await catalog.LoadAsync(["nantes-infrastructure"], CancellationToken.None);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapVariantSelection.Select(profiles, null, out _));

        var selected = BootstrapVariantSelection.Select(profiles, variant, out var active).Single();

        Assert.AreEqual(variant, active);
        Assert.AreEqual(BootstrapProfileScope.Workspace, selected.Summary.Scope);
        var inputs = profiles.Single().Summary.InfrastructureModelInputs!.Where(input => input.Variant == variant).ToArray();
        Assert.HasCount(2, inputs);
        Assert.IsTrue(inputs.All(input => input.Provider == new ResourceReference(provider, ResourceScopeRef.Instance, ResourceNamespace.Default)));
        Assert.AreEqual(variant == "ollama" ? "Agentstration:Bootstrap:Parameters:NantesOllamaModel" : "Agentstration:Bootstrap:Parameters:NantesFoundryChatModel",
            inputs.Single(input => input.Role == BootstrapModelRole.ToolChat).Configuration);
        var classification = inputs.Single(input => input.Role == BootstrapModelRole.JsonClassification);
        Assert.AreEqual(variant == "ollama" ? "Agentstration:Bootstrap:Parameters:NantesOllamaModel" : "Agentstration:Bootstrap:Parameters:NantesFoundryClassificationModel",
            classification.Configuration);
        Assert.AreEqual("JsonObject", classification.OutputFormat);
        CollectionAssert.AreEqual(new[] { "nantes-tool-chat", "nantes-json-classifier" }, selected.Resources.Select(item => item.Resource.Metadata.Name).ToArray());
        CollectionAssert.AreEquivalent(new[] { BootstrapModelRole.ToolChat, BootstrapModelRole.JsonClassification },
            selected.SelectedVariant!.ModelRoles.Select(role => role.Role).ToArray());
        foreach (var source in selected.Resources)
        {
            Assert.AreEqual(ModelResourceKinds.ModelProfile, source.Resource.Kind);
            var reference = source.Resource.Definition.GetProperty("provider");
            Assert.AreEqual(provider, reference.GetProperty("name").GetString());
            Assert.AreEqual(ResourceScopeRef.Instance.Value, reference.GetProperty("scopeRef").GetString());
        }
        BootstrapVariantSelection.ValidateRoleTargets([selected], BootstrapProfileScope.Workspace, new(Guid.NewGuid(), Guid.NewGuid()));
    }

    [TestMethod]
    public async Task FoundryAdministrativeVersionAndFixedProfilesKeepTheirNativeScope()
    {
        var profiles = await DeployedCatalog().LoadAsync(["foundry"], CancellationToken.None);
        Assert.AreSame(profiles, BootstrapVariantSelection.Select(profiles, null, out var active));
        Assert.IsNull(active);
        var profile = profiles.Single();
        Assert.IsNull(profile.Summary.InfrastructureModelInputs);
        Assert.AreEqual("2.0.0", profile.Summary.Version);
        Assert.AreEqual(BootstrapProfileScope.Instance, profile.Summary.Scope);
        Assert.AreEqual("Agentstration.Extensions.Foundry", profile.Resources.Single().Resource.Definition.GetProperty("extension").GetProperty("id").GetString());
        CollectionAssert.AreEqual(new[] { ResourceScopeKind.Instance }, ResourceScopePolicy.AllowedScopes(ModelResourceKinds.ModelProvider).ToArray());
        CollectionAssert.AreEqual(new[] { ResourceScopeKind.Instance }, ResourceScopePolicy.AllowedScopes(RuntimeProfileResourceKinds.RuntimeProfile).ToArray());
        Assert.Contains(ResourceScopeKind.Workspace, ResourceScopePolicy.AllowedScopes(ModelResourceKinds.ModelProfile));
    }

    [TestMethod]
    public async Task InfrastructureChoiceUsesOperatorThenProfileThenDescriptorPrecedence()
    {
        var profile = (await DeployedCatalog().LoadAsync(["nantes-infrastructure"], CancellationToken.None)).Single();
        profile = profile with { Summary = profile.Summary with { Infrastructure = profile.Summary.Infrastructure! with { DefaultVariant = "ollama" } } };

        _ = BootstrapVariantSelection.Select([profile], null, out var fromDescriptor);
        _ = BootstrapVariantSelection.Select([profile with { VariantOverride = "foundry" }], null, out var fromProfile);
        _ = BootstrapVariantSelection.Select([profile with { VariantOverride = "foundry" }], "ollama", out var fromOperator);

        Assert.AreEqual("ollama", fromDescriptor);
        Assert.AreEqual("foundry", fromProfile);
        Assert.AreEqual("ollama", fromOperator);
    }

    [TestMethod]
    public async Task DescriptorOnlyParsingChecksVariantFilesAgainstTheVerifiedIndex()
    {
        var catalog = DeployedCatalog();
        var profile = (await catalog.LoadAsync(["nantes-infrastructure"], CancellationToken.None)).Single();
        var descriptor = await File.ReadAllBytesAsync(Path.Combine(profile.DirectoryPath, "profile.yaml"));
        var snapshot = new BootstrapProfileFilesSnapshot(profile.Summary.Name, profile.DirectoryPath, profile.Summary.Digest,
            new Dictionary<string, byte[]> { ["profile.yaml"] = descriptor }, descriptor.LongLength);

        var parsed = BootstrapProfileCatalog.ReadProfile(snapshot, CancellationToken.None, ["10-ollama.yaml", "20-foundry.yaml"]);

        Assert.IsNotNull(parsed.Summary.Infrastructure);
        Assert.IsEmpty(parsed.Resources);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapProfileCatalog.ReadProfile(snapshot, CancellationToken.None, ["10-ollama.yaml"]));
    }

    [TestMethod]
    [DataRow(ModelResourceKinds.ModelProvider)]
    [DataRow(RuntimeProfileResourceKinds.RuntimeProfile)]
    public async Task TheInstanceInfrastructureGrantCoversOnlyItsChosenWorkspace(string kind)
    {
        var instance = new ResourceScope(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null);
        var tenant = new ResourceScope(2, ResourceScopeRef.Tenant(Guid.NewGuid()), ResourceScopeKind.Tenant, "tenant", instance.Id);
        var allowed = new ResourceScope(3, ResourceScopeRef.Workspace(Guid.NewGuid()), ResourceScopeKind.Workspace, "allowed", tenant.Id);
        var other = new ResourceScope(4, ResourceScopeRef.Workspace(Guid.NewGuid()), ResourceScopeKind.Workspace, "other", tenant.Id);
        var scopes = new Mock<IResourceScopeResolver>();
        scopes.Setup(resolver => resolver.ResolveAsync(instance.Ref, It.IsAny<CancellationToken>())).ReturnsAsync(new ResolvedResourceScope(instance, []));
        scopes.Setup(resolver => resolver.ResolveAsync(allowed.Ref, It.IsAny<CancellationToken>())).ReturnsAsync(new ResolvedResourceScope(allowed, [tenant, instance]));
        scopes.Setup(resolver => resolver.ResolveAsync(other.Ref, It.IsAny<CancellationToken>())).ReturnsAsync(new ResolvedResourceScope(other, [tenant, instance]));
        var identity = new ResourceAccessIdentity(Guid.NewGuid(), instance.Ref, ResourceNamespace.Default, kind, 2);
        var inventory = new Mock<IResourceIdentityCatalog>();
        inventory.Setup(catalog => catalog.GetIdentityByUidAsync(identity.Uid, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceIdentitySnapshot(identity.Uid, instance.Ref, identity.Namespace, kind, "native", 2, null, "current"));
        var policies = new Mock<IResourceAccessPolicyStore>();
        var policy = new ResourceAccessPolicy(identity, [new(allowed.Ref, [ResourceAccessAction.Use])]);
        policies.Setup(store => store.GetAsync(identity.Uid, instance.Ref, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResourceAccessPolicy(policy, "grant", DateTimeOffset.UnixEpoch));
        var access = new ResourceAccessPolicyService(inventory.Object, policies.Object, scopes.Object,
            Mock.Of<IResourceScopeOperations>(), Mock.Of<ISecurityAuditWriter>());

        Assert.IsTrue((await access.EvaluateReadOnlyAsync(identity, allowed.Ref, ResourceAccessAction.Use, CancellationToken.None)).Allowed);
        Assert.IsFalse((await access.EvaluateReadOnlyAsync(identity, other.Ref, ResourceAccessAction.Use, CancellationToken.None)).Allowed);
        Assert.IsFalse((await access.EvaluateReadOnlyAsync(identity, allowed.Ref, ResourceAccessAction.Discover, CancellationToken.None)).Allowed);
    }

    [TestMethod]
    public void RequiredRoleCapabilitiesCannotBeSubstitutedOrInferredFromAnUnavailableProvider()
    {
        var definition = new ModelProfileProperties { DisplayName = "Example", Provider = new("foundry"), Model = new() { Name = "deployment" } };
        var profile = new ModelProfileResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ModelResourceKinds.ModelProfile,
            Metadata = new() { Name = "chat" },
            Definition = definition
        };
        var result = new ModelProfileResolution(profile, null, new("available", null), null, "available", [])
        {
            EffectiveCapabilities = new(new(), new(), new(CapabilitySupport.Native), new(CapabilitySupport.Native), new())
        };

        Assert.IsTrue(BootstrapVariantSelection.SupportsRole(BootstrapModelRole.ToolChat, result));
        Assert.IsFalse(BootstrapVariantSelection.SupportsRole(BootstrapModelRole.JsonClassification, result));
        Assert.IsFalse(BootstrapVariantSelection.SupportsRole(BootstrapModelRole.ToolChat, result with { Status = "unavailable" }));
        var json = result with { Profile = profile with { Definition = definition with { Output = new() { Format = ModelOutputFormat.JsonObject } } } };
        Assert.IsTrue(BootstrapVariantSelection.SupportsRole(BootstrapModelRole.JsonClassification, json));
        Assert.IsFalse(BootstrapVariantSelection.SupportsRole(BootstrapModelRole.JsonClassification,
            json with { EffectiveCapabilities = json.EffectiveCapabilities! with { StructuredOutput = new(CapabilitySupport.Partial) } }));
    }

    private static BootstrapProfileCatalog DeployedCatalog()
    {
        DirectoryInfo? root = new(Environment.CurrentDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "deploy", "bootstrap", "profiles")))
            root = root.Parent;
        Assert.IsNotNull(root);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Agentstration:Bootstrap:Path"] = Path.Combine(root.FullName, "deploy", "bootstrap", "profiles") }).Build();
        return new(configuration, Mock.Of<IHostEnvironment>());
    }
}
