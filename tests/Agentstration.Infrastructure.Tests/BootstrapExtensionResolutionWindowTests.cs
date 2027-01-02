using Agentstration.Extensions.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapExtensionResolutionWindowTests
{
    private const int WindowSize = 1000;
    private static readonly Uri Endpoint = new("http://localhost/");

    [TestMethod]
    public async Task CompleteWindowsAtTheLimitRetainTheExactEnrollment()
    {
        var fixture = CreateFixture();
        var resolved = await fixture.Resolver.ResolveExtensionAsync(fixture.Selector, fixture.Scope, default);

        Assert.AreEqual(fixture.Expected, resolved.Reference);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task IncompleteRegistrationOrEnrollmentWindowsAreRejected(bool registrations, bool changed)
    {
        var problem = changed ? Window.ChangedBoundary : Window.Overflow;
        var fixture = CreateFixture(registrations ? problem : Window.Complete, registrations ? Window.Complete : problem);

        var error = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() =>
            fixture.Resolver.ResolveExtensionAsync(fixture.Selector, fixture.Scope, default));

        Assert.AreEqual("extension_resolution_limit", error.Code);
    }

    private static (BootstrapExtensionReferenceResolver Resolver, BootstrapExtensionSelector Selector,
        ResourceScopeRef Scope, ResourceReference Expected) CreateFixture(
        Window registrationWindow = Window.Complete, Window enrollmentWindow = Window.Complete)
    {
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var registrations = Enumerable.Range(0, Count(registrationWindow))
            .Select(index => new StoredResource<ExtensionRegistrationResource>(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = $"fixture-{index:D4}" },
                ScopeRef = scope,
                Definition = new()
                {
                    DisplayName = $"Fixture {index}",
                    Endpoint = Endpoint,
                    ExpectedExtensionId = $"extension.fixture-{index:D4}",
                    EnrollmentMode = AepEnrollmentMode.SharedKeyFile
                }
            }, "registration-revision", DateTimeOffset.UnixEpoch)).ToArray();
        var requests = Enumerable.Range(0, Count(enrollmentWindow))
            .Select(index => (Index: index, InstanceId: Guid.NewGuid()))
            .Select(entry => new StoredResource<AepEnrollmentRequestResource>(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.AepEnrollmentRequest,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = entry.InstanceId.ToString("N") },
                ScopeRef = ResourceScopeRef.Instance,
                Definition = new()
                {
                    InstanceId = entry.InstanceId,
                    ExtensionId = $"extension.fixture-{entry.Index:D4}",
                    ExtensionName = $"Fixture {entry.Index}",
                    ExtensionVersion = "1.0.0",
                    Endpoint = Endpoint,
                    EnrollmentMode = AepEnrollmentMode.SharedKeyFile,
                    RegistrationName = $"fixture-{entry.Index:D4}",
                    TargetScopeRef = scope,
                    State = AepEnrollmentState.Available
                }
            }, "enrollment-revision", DateTimeOffset.UnixEpoch)).ToArray();

        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        store.Setup(value => value.ListVisibleAsync<ExtensionRegistrationResource>(scope,
                ExtensionKinds.ExtensionRegistration, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((ResourceScopeRef _, string _, int skip, int take, CancellationToken _) =>
                ReadPageAsync(registrations, registrationWindow, skip, take));
        store.Setup(value => value.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance,
                ExtensionKinds.AepEnrollmentRequest, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((ResourceScopeRef _, string _, int skip, int take, CancellationToken _) =>
                ReadPageAsync(requests, enrollmentWindow, skip, take));

        var selected = registrations[WindowSize - 1].Value;
        return (new(store.Object, []), new()
        {
            Id = selected.Definition.ExpectedExtensionId!,
            InstanceId = requests[WindowSize - 1].Value.Definition.InstanceId
        }, scope, new(selected.Name, scope, selected.Namespace));
    }

    private static int Count(Window window) => window == Window.Overflow ? WindowSize + 1 : WindowSize;

    private static Task<IReadOnlyList<StoredResource<T>>> ReadPageAsync<T>(
        IReadOnlyList<StoredResource<T>> rows, Window window, int skip, int take) where T : Resource
    {
        var page = rows.Skip(skip).Take(Math.Min(take, WindowSize)).ToArray();
        if (window == Window.ChangedBoundary && skip == WindowSize - 1 && page.Length == 1)
            page[0] = page[0] with { ETag = "changed-revision" };
        return Task.FromResult<IReadOnlyList<StoredResource<T>>>(page);
    }

    private enum Window { Complete, Overflow, ChangedBoundary }
}
