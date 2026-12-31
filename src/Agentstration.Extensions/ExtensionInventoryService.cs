using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Extensions;

public sealed record ExtensionInventoryItem(
    string Key,
    string? RegistrationName,
    string RegistrationNamespace,
    ResourceScopeRef? RegistrationScopeRef,
    Guid? EnrollmentInstanceId,
    string DisplayName,
    string ExtensionId,
    string? Version,
    Uri Endpoint,
    string RegistrationSource,
    bool RegistrationEnabled,
    string AvailabilityStatus,
    AepEnrollmentState? EnrollmentStatus,
    DateTimeOffset? AnnouncedAt,
    ExtensionView? Extension,
    IReadOnlyList<ExtensionInventoryConnection> Connections);

public sealed record ExtensionInventoryConnection(
    string RegistrationName,
    string RegistrationNamespace,
    ResourceScopeRef? RegistrationScopeRef,
    string DisplayName,
    Uri Endpoint,
    string Source,
    bool Enabled,
    AepEnrollmentMode EnrollmentMode,
    string AvailabilityStatus);

public sealed class ExtensionInventoryService(
    ExtensionManagementService extensions,
    IResourceStore store,
    IAuthorizationService authorization,
    IPlatformAuthorizationService platformAuthorization,
    ICurrentRequestContext requestContext,
    IResourceLifecycleStore? lifecycle = null)
{
    public Task<IReadOnlyList<ExtensionInventoryItem>> ListAsync(RequestContext context, CancellationToken cancellationToken) =>
        ReadAsync(context, null, ResourceNamespace.Default, null, null, cancellationToken);

    public async Task<ExtensionInventoryItem?> GetRegistrationAsync(RequestContext context, ResourceScopeRef? owner,
        ResourceNamespace resourceNamespace, string name, CancellationToken cancellationToken) =>
        (await ReadAsync(context, owner, resourceNamespace, name, null, cancellationToken))
            .SingleOrDefault(item => item.RegistrationName == name);

    public async Task<ExtensionInventoryItem?> GetEnrollmentAsync(RequestContext context, Guid instanceId, CancellationToken cancellationToken) =>
        (await ReadAsync(context, null, ResourceNamespace.Default, null, instanceId, cancellationToken))
            .SingleOrDefault(item => item.EnrollmentInstanceId == instanceId);

    private async Task<IReadOnlyList<ExtensionInventoryItem>> ReadAsync(RequestContext context, ResourceScopeRef? owner,
        ResourceNamespace resourceNamespace, string? name, Guid? instanceId, CancellationToken cancellationToken)
    {
        using var scopeContext = PushRequestScope(context);
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.ResourcesRead, cancellationToken);
        var isPlatformAdministrator = await platformAuthorization.IsPlatformAdministratorAsync(
            context.PrincipalId,
            cancellationToken);

        var catalogued = name is null && instanceId is null;
        var enrollmentCandidates = await ReadEnrollmentsAsync(instanceId, cancellationToken);
        var listedEnrollments = catalogued ? await lifecycle.FilterListedAsync(enrollmentCandidates, cancellationToken) : enrollmentCandidates;
        var enrollments = listedEnrollments
            .Select(value => value.Value)
            .Where(value => value.Definition.TargetScopeRef is null
                ? isPlatformAdministrator
                : IsVisibleFrom(value.Definition.TargetScopeRef, context))
            .ToArray();

        IReadOnlyList<StoredResource<ExtensionRegistrationResource>> registrations;
        if (instanceId is null)
            registrations = await ReadRegistrationsAsync(owner, resourceNamespace, name, cancellationToken);
        else if (enrollments.SingleOrDefault()?.Definition is { TargetScopeRef: { } assigned, RegistrationName: { } linkedName })
            registrations = await ReadRegistrationsAsync(assigned, ResourceNamespace.Default, linkedName, cancellationToken);
        else
            registrations = [];

        var listedRegistrations = catalogued ? await lifecycle.FilterListedAsync(registrations, cancellationToken) : registrations;
        if (catalogued && listedRegistrations.Count != registrations.Count)
        {
            var listedRegistrationIds = listedRegistrations.Select(value => value.Value.Uid).ToHashSet();
            var withdrawn = registrations.Where(value => !listedRegistrationIds.Contains(value.Value.Uid))
                .Select(value => (value.Value.ScopeRef, value.Value.Namespace, value.Value.Name)).ToHashSet();
            enrollments = enrollments.Where(value => value.Definition.RegistrationName is not { } registered
                || !withdrawn.Contains((value.Definition.TargetScopeRef, ResourceNamespace.Default, registered))).ToArray();
        }
        if (name is not null)
            enrollments = enrollments.Where(value => registrations.Any(candidate => MatchesRegistration(candidate.Value, value))).ToArray();
        var observed = await extensions.DescribeAsync(listedRegistrations, cancellationToken);

        var result = new List<ExtensionInventoryItem>(observed.Count + enrollments.Length);
        foreach (var group in observed.GroupBy(value => (value.RegistrationScopeRef, Endpoint: EndpointKey(value.Endpoint).ToUpperInvariant())))
        {
            var candidates = group.ToArray();
            var enrollment = enrollments
                .Where(value => string.Equals(EndpointKey(value.Definition.Endpoint), group.Key.Endpoint, StringComparison.OrdinalIgnoreCase)
                    && value.Definition.TargetScopeRef == group.Key.RegistrationScopeRef)
                .OrderByDescending(value => value.Definition.AnnouncedAt)
                .FirstOrDefault();
            var primary = candidates
                .OrderByDescending(value => enrollment is not null
                    && string.Equals(value.RegistrationName, enrollment.Definition.RegistrationName, StringComparison.Ordinal)
                    && value.RegistrationScopeRef == enrollment.Definition.TargetScopeRef)
                .ThenByDescending(value => string.Equals(value.Status, "available", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(value => value.RegistrationEnabled)
                .ThenByDescending(value => value.EnrollmentMode == AepEnrollmentMode.PairingCode)
                .ThenBy(value => value.RegistrationName, StringComparer.Ordinal)
                .First();
            var identity = candidates
                .OrderByDescending(value => string.Equals(value.Status, "available", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(value => value.Extension is not null);
            var availability = AggregateAvailability(candidates);
            var extension = identity is null ? primary : primary with
            {
                Status = availability,
                Extension = identity.Extension,
                Contributions = identity.Contributions,
                OptionSets = identity.OptionSets,
                Usages = identity.Usages,
                Providers = candidates.SelectMany(value => value.Providers).Distinct().ToArray(),
                Details = identity.Details
            };
            result.Add(new ExtensionInventoryItem(
                RegistrationKey(primary.RegistrationScopeRef, primary.RegistrationNamespace, primary.RegistrationName),
                primary.RegistrationName,
                primary.RegistrationNamespace,
                primary.RegistrationScopeRef,
                enrollment?.Definition.InstanceId,
                identity?.Extension?.Name ?? enrollment?.Definition.ExtensionName ?? primary.RegistrationDisplayName,
                identity?.Extension?.Id ?? enrollment?.Definition.ExtensionId ?? primary.RegistrationName,
                identity?.Extension?.Version ?? enrollment?.Definition.ExtensionVersion,
                primary.Endpoint,
                enrollment is not null ? EnrollmentSource(enrollment.Definition.EnrollmentMode) : primary.DiscoverySource,
                primary.RegistrationEnabled,
                availability,
                enrollment?.Definition.State,
                enrollment?.Definition.AnnouncedAt,
                extension,
                VisibleConnections(candidates, enrollment).Select(ToConnection).ToArray()));
        }

        var linkedInstances = result
            .Where(value => value.EnrollmentInstanceId.HasValue)
            .Select(value => value.EnrollmentInstanceId!.Value)
            .ToHashSet();
        foreach (var enrollment in enrollments.Where(value => name is null && !linkedInstances.Contains(value.Definition.InstanceId)))
        {
            result.Add(new ExtensionInventoryItem(
                EnrollmentKey(enrollment.Definition.InstanceId),
                null,
                ResourceNamespace.DefaultValue,
                enrollment.ScopeRef,
                enrollment.Definition.InstanceId,
                enrollment.Definition.ExtensionName,
                enrollment.Definition.ExtensionId,
                enrollment.Definition.ExtensionVersion,
                enrollment.Definition.Endpoint,
                EnrollmentSource(enrollment.Definition.EnrollmentMode),
                false,
                "unregistered",
                enrollment.Definition.State,
                enrollment.Definition.AnnouncedAt,
                null,
                []));
        }

        return result
            .OrderBy(value => value.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(value => value.Key, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<IReadOnlyList<StoredResource<ExtensionRegistrationResource>>> ReadRegistrationsAsync(ResourceScopeRef? owner,
        ResourceNamespace resourceNamespace, string? name, CancellationToken cancellationToken)
    {
        if (name is null)
            return await store.ListAllAsync<ExtensionRegistrationResource>(ExtensionKinds.ExtensionRegistration, cancellationToken);
        var address = new ResourceAddress(resourceNamespace, ExtensionKinds.ExtensionRegistration, name);
        var exact = owner is { } scope
            ? await store.GetExactAsync<ExtensionRegistrationResource>(new(scope, address.Namespace, address.Kind, address.Name), cancellationToken)
            : await store.GetAsync<ExtensionRegistrationResource>(new(address.Kind, address.Name, address.Namespace), cancellationToken);
        return exact is null ? [] : [exact];
    }

    private async Task<IReadOnlyList<StoredResource<AepEnrollmentRequestResource>>> ReadEnrollmentsAsync(Guid? instanceId,
        CancellationToken cancellationToken)
    {
        if (instanceId is not { } id)
            return await store.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance,
                ExtensionKinds.AepEnrollmentRequest, 0, 200, cancellationToken);
        var exact = await store.GetExactAsync<AepEnrollmentRequestResource>(new(ResourceScopeRef.Instance,
            ResourceNamespace.Default, ExtensionKinds.AepEnrollmentRequest, id.ToString("N")), cancellationToken);
        return exact is not null && exact.Value.Definition.InstanceId == id ? [exact] : [];
    }

    private static bool MatchesRegistration(ExtensionRegistrationResource registration, AepEnrollmentRequestResource enrollment) =>
        registration.Namespace.IsDefault && registration.ScopeRef == enrollment.Definition.TargetScopeRef
        && registration.Name == enrollment.Definition.RegistrationName;

    public static string RegistrationKey(ResourceScopeRef? scopeRef, string @namespace, string name) =>
        $"registration:{scopeRef?.Value ?? "visible"}:{@namespace}/{name}";
    public static string EnrollmentKey(Guid instanceId) => $"enrollment:{instanceId:N}";

    private static ExtensionInventoryConnection ToConnection(ExtensionView extension) => new(
        extension.RegistrationName,
        extension.RegistrationNamespace,
        extension.RegistrationScopeRef,
        extension.RegistrationDisplayName,
        extension.Endpoint,
        extension.EnrollmentMode == AepEnrollmentMode.PairingCode ? "pairingCode" : extension.DiscoverySource,
        extension.RegistrationEnabled,
        extension.EnrollmentMode,
        extension.Status);

    private static string AggregateAvailability(IReadOnlyList<ExtensionView> extensions)
    {
        foreach (var status in new[] { "available", "incompatible", "unavailable", "unknown", "disabled" })
            if (extensions.Any(value => string.Equals(value.Status, status, StringComparison.OrdinalIgnoreCase))) return status;
        return extensions[0].Status;
    }

    private static string EnrollmentSource(AepEnrollmentMode mode) => mode switch
    {
        AepEnrollmentMode.PairingCode => "pairingCode",
        AepEnrollmentMode.SharedKeyFile => "sharedKeyFile",
        _ => "enrollment"
    };

    private static bool IsVisibleFrom(ResourceScopeRef? targetScopeRef, RequestContext context) => targetScopeRef switch
    {
        { Kind: ResourceScopeKind.Instance } => true,
        { Kind: ResourceScopeKind.Tenant, TargetId: var targetId } => targetId == context.TenantId,
        { Kind: ResourceScopeKind.Workspace, TargetId: var targetId } => targetId == context.WorkspaceId,
        _ => false
    };

    private static IEnumerable<ExtensionView> VisibleConnections(
        IReadOnlyList<ExtensionView> candidates,
        AepEnrollmentRequestResource? enrollment)
    {
        if (string.IsNullOrWhiteSpace(enrollment?.Definition.RegistrationName)) return candidates;
        return candidates.Where(value =>
            string.Equals(value.RegistrationName, enrollment.Definition.RegistrationName, StringComparison.Ordinal)
            || value.DiscoverySource is not ("configuration" or "aspire"));
    }

    private static string EndpointKey(Uri endpoint) => endpoint.GetComponents(
        UriComponents.SchemeAndServer | UriComponents.Path,
        UriFormat.Unescaped).TrimEnd('/');

    private IRequestContextScopeFactory RequestScopes() => requestContext as IRequestContextScopeFactory
        ?? throw new InvalidOperationException("Extension inventory requires a mutable Control Plane request context.");

    private IDisposable PushRequestScope(RequestContext context) => requestContext.AccessMode switch
    {
        ControlPlaneAccessMode.Instance => RequestScopes().PushInstance(context),
        ControlPlaneAccessMode.Tenant => RequestScopes().PushTenant(
            context.PrincipalId,
            context.TenantId,
            context.Restriction),
        ControlPlaneAccessMode.TenantAdministration => RequestScopes().PushTenantAdministration(context),
        _ => RequestScopes().Push(context)
    };
}
