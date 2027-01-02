using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapDeclarationHistoryTests
{
    [TestMethod]
    [DataRow(false, BootstrapDeclarativeActionKind.Create)]
    [DataRow(true, BootstrapDeclarativeActionKind.Create)]
    [DataRow(true, BootstrapDeclarativeActionKind.Update)]
    public async Task ReopensAnExactApprovedApplicationAndFindsItsResourceOrEnrollment(bool withProfile, BootstrapDeclarativeActionKind kind)
    {
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var other = ResourceScopeRef.Workspace(Guid.NewGuid());
        var actor = Guid.NewGuid();
        var applicationId = Guid.NewGuid();
        var uid = Guid.NewGuid();
        var registration = Guid.NewGuid();
        var now = DateTimeOffset.UnixEpoch;
        var digest = new string('b', 64);
        var catalogue = new BootstrapAepCataloguePin(new("fixture.aep", "1.0.0", Guid.NewGuid(), new(registration, 1, "registered"),
            new(Guid.NewGuid(), 1, "enrolled")), "resource-fixtures", "1.0.0", digest);
        var unit = new BootstrapCatalogUnitPin(new(new("aep.fixture.aep", "resource-fixtures"),
            new("Parameter", ResourceNamespace.Default, "caption", "1.0.0")), digest, digest, digest)
        { Aep = catalogue };
        var address = new ScopedResourceAddress(scope, ResourceNamespace.Default, "Parameter", "caption");
        BootstrapProfileRevisionEvidence[] profiles = withProfile
            ? [new("example", "1.0.0", digest, digest, null, [new(unit)])] : [];
        var updated = kind == BootstrapDeclarativeActionKind.Update;
        var action = new BootstrapDeclarativePlanAction("caption", kind, address.Address, scope,
            new(address, digest, unit), updated ? new(uid, 1, "original", null) : null,
            ResourceGovernance.User, [], withProfile ? ["profile:example"] : ["selected"]);
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, new(BootstrapDeclarativeSelectionMode.Explicit, 1),
            new(BootstrapProfileScope.Workspace, scope, null), null, profiles, [action], [], default);
        var journal = BootstrapDeclarativeJournal.Approve(applicationId, plan, plan.Fingerprint, actor);
        journal = BootstrapDeclarativeJournal.Claim(journal, "fixture", now, TimeSpan.FromSeconds(30));
        journal = BootstrapDeclarativeJournal.Begin(journal, journal.Lease!, action.Id, now);
        journal = BootstrapDeclarativeJournal.Commit(journal, journal.Lease!, action.Id,
            new(journal.Steps[0].Key, address, new(uid, updated ? 2 : 1, "confirmed", null)), now) with
        { Lease = null };
        var document = new BootstrapApplicationResource
        {
            Kind = BootstrapKinds.BootstrapApplication,
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = scope,
            Metadata = new() { Name = applicationId.ToString("N") },
            Definition = new()
            {
                StartedAt = now,
                CompletedAt = now,
                ActorPrincipalId = actor,
                Status = BootstrapApplicationStatus.Succeeded,
                DeclarativeExecution = journal
            }
        };
        var stored = new StoredResource<BootstrapApplicationResource>(document, "journal", now);
        var store = new Mock<IResourceStore>();
        store.Setup(service => service.GetExactAsync<BootstrapApplicationResource>(
                new ScopedResourceAddress(scope, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, document.Name),
                It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        store.Setup(service => service.ListExactAsync<BootstrapApplicationResource>(scope, BootstrapKinds.BootstrapApplication,
            0, 100, It.IsAny<CancellationToken>())).ReturnsAsync([stored]);
        var scopes = new Mock<IRequestContextScopeFactory>();
        scopes.Setup(factory => factory.PushSystem()).Returns(Mock.Of<IDisposable>());
        var resolver = new Mock<IResourceScopeResolver>();
        resolver.Setup(service => service.ResolveAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResourceScopeRef owner, CancellationToken _) => new ResolvedResourceScope(new(1, owner, owner.Kind, owner.TargetKey, null), []));
        var identities = new Mock<IResourceIdentityCatalog>();
        identities.Setup(service => service.ListExactInventoryAsync(scope, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var access = new Mock<IResourceScopeOperations>();
        access.Setup(service => service.WriteAsync(BootstrapKinds.BootstrapApplication, scope, AuthorizationPermissions.ResourcesRead,
                It.IsAny<Func<CancellationToken, Task<ScopedBootstrapApplication?>>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ResourceScopeRef _, string _, Func<CancellationToken, Task<ScopedBootstrapApplication?>> read, CancellationToken token) => read(token));
        access.Setup(service => service.WriteAsync(BootstrapKinds.BootstrapApplication, scope, AuthorizationPermissions.ResourcesRead,
                It.IsAny<Func<CancellationToken, Task<IReadOnlyList<ScopedBootstrapApplication>>>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ResourceScopeRef _, string _, Func<CancellationToken, Task<IReadOnlyList<ScopedBootstrapApplication>>> read, CancellationToken token) => read(token));
        access.Setup(service => service.WriteAsync(BootstrapKinds.BootstrapApplication, other, AuthorizationPermissions.ResourcesRead,
                It.IsAny<Func<CancellationToken, Task<ScopedBootstrapApplication?>>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ResourceScopeAccessDeniedException(other));

        var service = new BootstrapVersionHistory(store.Object, scopes.Object, null!, new EphemeralDataProtectionProvider(),
            TimeProvider.System, new(), resolver.Object, identities.Object, Mock.Of<IWorkplaceRepository>(), access.Object);
        var history = await service.GetAsync(scope, applicationId, default);
        Assert.IsNotNull(history);
        Assert.HasCount(profiles.Length, history.Versions);
        Assert.AreEqual(plan.Fingerprint, history.Declaration?.Fingerprint);
        Assert.AreEqual(uid, history.Declaration?.Effects.Single().Receipt?.Revision?.Uid);
        Assert.AreEqual(registration, history.Declaration?.Effects.Single().Action.Manifest?.Catalog?.Aep?.Installation.Registration.Uid);
        Assert.AreEqual(updated ? BootstrapResourceDisposition.Update : BootstrapResourceDisposition.Create, history.Resources.Single().Disposition);
        Assert.AreEqual(updated ? new BootstrapDeclarationEffectCounts(0, 1, 0) : new BootstrapDeclarationEffectCounts(1, 0, 0),
            history.Declaration?.CommittedEffects);
        Assert.IsFalse(history.Resources.Single().ResourceAvailable);
        Assert.AreEqual(applicationId, (await service.FindDeclarationsAsync(scope, new(ResourceUid: uid), default)).Single().Id);
        Assert.AreEqual(applicationId, (await service.FindDeclarationsAsync(scope, new(ExtensionRegistrationUid: registration), default)).Single().Id);
        Assert.IsNull(await service.GetAsync(other, applicationId, default));
        store.Verify(store => store.GetExactAsync<BootstrapApplicationResource>(It.Is<ScopedResourceAddress>(value => value.ScopeRef == other),
            It.IsAny<CancellationToken>()), Times.Never());
    }
}
