using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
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
}
