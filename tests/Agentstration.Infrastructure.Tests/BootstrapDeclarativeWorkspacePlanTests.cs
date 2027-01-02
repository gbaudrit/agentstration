using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Parameters;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapDeclarativeWorkspacePlanTests
{
    [TestMethod]
    public async Task FutureWorkspacePreviewChecksItsTenantAndPinsKnownEffectsWithoutAssigningAnOwner()
    {
        var actor = Guid.Parse("64274d84-f415-453f-9249-44977025e791");
        var tenant = Guid.Parse("d53c96d9-09cb-4608-952c-e0b734e3a8b7");
        var tenantScope = ResourceScopeRef.Tenant(tenant);
        var bytes = """
            {"apiVersion":"agentstration.io/v1","kind":"Parameter","metadata":{"name":"caption"},
             "definition":{"displayName":"Caption","valueType":"string","value":"Nantes"}}
            """u8.ToArray();
        using var manifest = JsonDocument.Parse(bytes);
        var reader = new ResourceManifestCatalogReader([new ParameterManifestDefinitionValidator()]);
        var reference = new ResourceCatalogReference(new("local", "city"), new("Parameter", ResourceNamespace.Default, "caption", "1.0.0"));
        var pin = new BootstrapCatalogUnitPin(reference, ResourceManifestCatalogReader.Digest("test index"u8),
            ResourceManifestCatalogReader.Digest(bytes), ResourceManifestCatalogReader.CanonicalDigest(manifest.RootElement),
            Guid.Parse("eb6d22d2-b677-4cc9-8500-9373ccf33168"));
        var indexed = reader.ReadManifest(new(reference.Catalog, pin.IndexDigest), new()
        {
            Identity = reference.Manifest,
            Path = "caption.json",
            ContentDigest = pin.ContentDigest,
            CanonicalDigest = pin.CanonicalDigest
        }, bytes);
        var settings = new ConfigurationBuilder().Build();
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(host => host.ContentRootPath).Returns(Path.GetTempPath());
        var catalogue = new BootstrapProfileCatalog(settings, environment.Object);
        var reads = 0;
        var loader = new BootstrapCompositionLoader(catalogue,
            (_, _, _) => throw new InvalidOperationException("This fixture selects no Source profiles."),
            (_, _, _) => throw new InvalidOperationException("A future Workspace does not select an existing admission target."),
            new(reader), loadProspectiveUnit: (selection, owner, _) =>
            {
                Assert.AreEqual(pin, selection);
                Assert.AreEqual(tenantScope, owner);
                reads++;
                return Task.FromResult(new BootstrapLoadedUnit(indexed));
            });
        var bootstrap = new DeclarativeBootstrapService(settings, catalogue, [], NullLogger<DeclarativeBootstrapService>.Instance,
            compositions: loader);
        var platform = new Mock<IPlatformAuthorizationService>(MockBehavior.Strict);
        platform.Setup(service => service.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var contexts = new Mock<IRequestContextScopeFactory>(MockBehavior.Strict);
        contexts.Setup(service => service.PushTenant(actor, tenant)).Returns(Mock.Of<IDisposable>());
        var workspace = new BootstrapWorkspaceDestinationRequest(tenant, "nantes-b", "Nantes B");
        var destinations = new Mock<IBootstrapWorkspaceDestinationService>(MockBehavior.Strict);
        destinations.Setup(service => service.PreviewAsync(workspace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BootstrapWorkspaceDestination(tenant, "Cities", new("cities", "nantes-b"), "Nantes B", []));
        var resources = new Mock<IResourceStore>(MockBehavior.Strict);
        var service = new BootstrapProfileManagementService(catalogue, null!, bootstrap, Mock.Of<IIdentityStore>(), platform.Object,
            contexts.Object, resources.Object, Mock.Of<ISecurityAuditWriter>(), TimeProvider.System, new(), workspaceDestinations: destinations.Object);
        var selection = new BootstrapProfileSelection([])
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, [], [pin]),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.DependenciesOnly, 2, new(tenant, "nantes-b", "Nantes B"))
        };

        var preview = await service.PreviewAsync(selection, actor, default);
        var plan = preview.DeclarativePlan!;

        Assert.IsTrue(plan.CanApprove, string.Join(',', plan.Issues.Select(issue => issue.Code)));
        Assert.AreEqual(plan.Fingerprint, preview.Digest);
        Assert.AreEqual(1, reads);
        Assert.IsNull(plan.Target.ExistingScope);
        Assert.AreEqual(workspace.Name, plan.Target.PlannedWorkspace?.Name);
        Assert.AreEqual(BootstrapDeclarativeActionKind.CreateWorkspace, plan.Actions[0].Kind);
        Assert.AreEqual(tenantScope, plan.Actions[0].Owner);
        Assert.AreEqual(pin, plan.Actions[1].UnboundPublication?.Pin);
        Assert.IsNull(plan.Actions[1].Owner);
        Assert.IsTrue(plan.Actions[1].Deferred);
        resources.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task FutureWorkspacePreviewPinsFoundryModelInputsAndOrdersTheBorrowedProviderAfterWorkspaceCreation()
    {
        const string inputName = "Agentstration:Bootstrap:Parameters:NantesFoundryChatModel";
        using var root = new TemporaryProfile();
        await File.WriteAllTextAsync(Path.Combine(root.ProfilePath, "profile.yaml"), """
            apiVersion: agentstration.io/v1
            kind: BootstrapProfile
            metadata: { name: nantes }
            definition: { version: 1.0.0, targetScope: workspace }
            """);
        await File.WriteAllTextAsync(Path.Combine(root.ProfilePath, "model.yaml"), $$"""
            apiVersion: agentstration.io/v1
            kind: ModelProfile
            metadata: { name: nantes-tool-chat }
            definition:
              displayName: Nantes tool chat
              provider: { name: foundry, scopeRef: /instance }
              model: { name: { valueFrom: { configuration: {{inputName}}, type: string } } }
            """);
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agentstration:Bootstrap:Path"] = root.DirectoryPath
        }).Build();
        var catalogue = new BootstrapProfileCatalog(settings, Mock.Of<IHostEnvironment>());
        var profile = (await catalogue.LoadAsync(["nantes"], default)).Single().Summary;
        var loader = new BootstrapCompositionLoader(catalogue,
            (_, _, _) => throw new InvalidOperationException("This fixture selects no Source profiles."),
            (_, _, _) => throw new InvalidOperationException("This fixture selects no catalogue units."),
            new(new ResourceManifestCatalogReader([])));
        var bootstrap = new DeclarativeBootstrapService(settings, catalogue, [], NullLogger<DeclarativeBootstrapService>.Instance,
            compositions: loader);
        var actor = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var tenantScope = ResourceScopeRef.Tenant(tenant);
        var platform = new Mock<IPlatformAuthorizationService>(MockBehavior.Strict);
        platform.Setup(service => service.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var contexts = new Mock<IRequestContextScopeFactory>(MockBehavior.Strict);
        contexts.Setup(service => service.PushTenant(actor, tenant)).Returns(Mock.Of<IDisposable>());
        var destinations = new Mock<IBootstrapWorkspaceDestinationService>(MockBehavior.Strict);
        destinations.Setup(service => service.PreviewAsync(new(tenant, "nantes-b", "Nantes B"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BootstrapWorkspaceDestination(tenant, "Cities", new("cities", "nantes-b"), "Nantes B", []));
        var provider = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, ModelResourceKinds.ModelProvider, "foundry");
        var external = new Mock<IResourceGraphExternalResolver>(MockBehavior.Strict);
        external.Setup(reader => reader.ResolveAsync(It.Is<ResourceGraphLookup>(lookup => lookup.Consumer.ScopeRef == tenantScope
            && lookup.TargetKind == provider.Kind && lookup.Reference.Resource.Name == provider.Name
            && lookup.Reference.Resource.ScopeRef == provider.ScopeRef), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceGraphExternalTarget(provider, new(Guid.NewGuid(), 3, "provider-etag"), []));
        var resources = new Mock<IResourceStore>(MockBehavior.Strict);
        var service = new BootstrapProfileManagementService(catalogue, null!, bootstrap, Mock.Of<IIdentityStore>(), platform.Object,
            contexts.Object, resources.Object, Mock.Of<ISecurityAuditWriter>(), TimeProvider.System, new(),
            workspaceDestinations: destinations.Object, planDependencyReader: external.Object);
        var selection = new BootstrapProfileSelection([])
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
                [new(profile.Version, profile.Digest, LocalProfile: profile.Name)], []),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 2, new(tenant, "nantes-b", "Nantes B"))
        };

        var missing = await service.PreviewAsync(selection, actor, default);
        Assert.IsFalse(missing.CanApply);
        Assert.AreEqual(inputName, missing.Inputs.Single().Configuration);
        Assert.IsFalse(missing.Inputs.Single().Configured);

        BootstrapInputSelection Input(string model) => new(profile.Name, inputName, "literal", JsonSerializer.SerializeToElement(model));
        var first = await service.PreviewAsync(selection with { Inputs = [Input("foundry-model-a")] }, actor, default);
        var changed = await service.PreviewAsync(selection with { Inputs = [Input("foundry-model-b")] }, actor, default);
        Assert.IsTrue(first.CanApply, string.Join(',', first.DeclarativePlan!.Issues.Select(issue => issue.Code)));
        Assert.IsTrue(first.Inputs.Single().Configured);
        Assert.AreNotEqual(first.Digest, changed.Digest);
        var actions = first.DeclarativePlan.Actions;
        Assert.AreEqual(BootstrapDeclarativeActionKind.CreateWorkspace, actions[0].Kind);
        Assert.AreEqual(BootstrapDeclarativeActionKind.Retain, actions[1].Kind);
        CollectionAssert.Contains(actions[1].DependsOn.ToArray(), actions[0].Id);
        Assert.IsNotNull(actions[2].UnboundPublication?.ConfigurationDigest);
        resources.VerifyNoOtherCalls();
    }

    private sealed class TemporaryProfile : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("bootstrap-prospective-inputs-");
        public string DirectoryPath => root.FullName;
        public string ProfilePath => Directory.CreateDirectory(Path.Combine(root.FullName, "nantes")).FullName;
        public void Dispose() => root.Delete(recursive: true);
    }
}
