using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed record BootstrapAdministrationReview(string Fingerprint, ResourceRelatedAccessSnapshot? Snapshot);

/// <summary>Owner-authorized presence lookup, deliberately separate from consumer usability resolution.</summary>
public sealed class BootstrapAdministrationResources(IResourceStore store, IResourceIdentityCatalog identities,
    IResourceScopeOperations operations, ResourceRelatedAccessService related, IResourceScopeResolver scopes, IConfiguration configuration)
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public async Task<string> FingerprintAsync(ResourceAccessIdentity resource, bool collection, CancellationToken token) =>
        (await ReviewAsync(resource, collection, token)).Fingerprint;

    public async Task<BootstrapAdministrationReview> ReviewAsync(ResourceAccessIdentity resource, bool collection, CancellationToken token)
    {
        var current = await identities.GetIdentityByUidAsync(resource.Uid, token)
            ?? throw Unavailable("The reviewed resource no longer exists.");
        var snapshot = collection ? await related.GetAsync(resource.Uid, token) : null;
        var membership = snapshot?.MembershipToken ?? string.Empty;
        return new($"administration:{current.Uid}:{current.ScopeRef}:{current.Namespace}:{current.Kind}:{current.Generation}:{current.ETag}:{membership}", snapshot);
    }

    public async Task ResolveRequirementAsync(BootstrapContributionSelector selector, ResourceScopeRef consumer, CancellationToken token)
    {
        var scope = await scopes.ResolveAsync(consumer, token) ?? throw Unavailable("The consumer scope does not exist.");
        var found = new List<ResourceAccessIdentity>();
        foreach (var owner in new[] { consumer }.Concat(scope.Ancestors.Select(value => value.Ref)))
        {
            try
            {
                var identity = await RegistrationAsync(new(Id: selector.ExtensionId, InstanceId: selector.InstanceId), owner, token);
                // Tools require exact materialized membership; other families retain their normal typed resolver in the use phase.
                if (selector.Kind == "Tool")
                    _ = await ResolveAsync(new() { ExtensionRef = new(new(Id: selector.ExtensionId, InstanceId: selector.InstanceId), new(selector.Kind, selector.ContributionId)) }, owner, token);
                found.Add(identity);
            }
            catch (BootstrapDependencyException exception) when (exception.Code == "contribution_unavailable") { }
        }
        if (found.Count == 0) throw Unavailable("The required extension contribution is not materialized.");
        if (found.Count > 1) throw Invalid("The extension requirement has several installations; select instanceId explicitly.");
    }

    public async Task<ResourceAccessIdentity> ResolveAsync(BootstrapAdministrationResourceSelector selector,
        ResourceScopeRef owner, CancellationToken token)
    {
        if (selector.ExtensionRef is { } extension)
        {
            if (extension.Registration is null) throw Invalid("An exact extension registration selector is required.");
            if (selector.Kind is not null || selector.Name is not null || selector.Namespace is not null)
                throw Invalid("Use either an exact resource selector or extensionRef.");
            var registration = await RegistrationAsync(extension.Registration, owner, token);
            await AuthorizeAsync(registration, token);
            if (extension.Contribution is not { } contribution) return registration;
            if (string.IsNullOrWhiteSpace(contribution.Kind) || string.IsNullOrWhiteSpace(contribution.Id)
                || contribution.Id.Length > 256 || contribution.Kind.Length > 256) throw Invalid("A bounded exact contribution kind and ID are required.");
            var snapshot = await related.GetAsync(registration.Uid, token);
            if (identities is not IResourceAccessGraphReader reader || await reader.GetAccessGraphAsync(registration.Uid, token) is not { } graph)
                throw Invalid("The verified inventory is unavailable.");
            var matches = snapshot.Resources.Where(value => value.Resource.Kind == contribution.Kind
                && graph.Documents.TryGetValue(value.Resource.Uid, out var document)
                && ContributionId(document) == contribution.Id).ToArray();
            if (matches.Length != 1) throw Unavailable("The exact contribution is absent or ambiguous in its verified registration.");
            return matches[0].Resource;
        }
        if (string.IsNullOrWhiteSpace(selector.Kind) || string.IsNullOrWhiteSpace(selector.Name)
            || selector.Kind.Length > 256 || selector.Name.Length > 256) throw Invalid("An exact bounded resource kind and name are required.");
        var inventory = await identities.ListExactInventoryAsync(owner, token);
        var selected = inventory.SingleOrDefault(value => value.Kind == selector.Kind && value.Name == selector.Name
            && value.Namespace == (selector.Namespace ?? ResourceNamespace.Default));
        if (selected is null) throw Unavailable("The administration target is not materialized in its exact owner scope.");
        var identity = await identities.GetIdentityByUidAsync(selected.Uid, token)
            ?? throw Unavailable("The administration target no longer exists.");
        var result = ResourceAccessGraph.Identity(identity);
        await AuthorizeAsync(result, token);
        if (selector.Kind == ExtensionKinds.ExtensionRegistration)
            await EnsureEnrolledAsync(result, null, token);
        return result;
    }

    public async Task<ResourceAccessIdentity> RegistrationAsync(BootstrapAdministrationRegistration selector,
        ResourceScopeRef owner, CancellationToken token)
    {
        if ((string.IsNullOrWhiteSpace(selector.Name) ? 0 : 1) + (string.IsNullOrWhiteSpace(selector.Id) ? 0 : 1) != 1
            || selector.Name?.Length > 256 || selector.Id?.Length > 256 || selector.InstanceId == Guid.Empty)
            throw Invalid("Select one registration name or public extension ID, and an optional exact installation ID.");
        var registrations = await store.ListExactAsync<ExtensionRegistrationResource>(owner, ExtensionKinds.ExtensionRegistration, 0, 1001, token);
        var matches = registrations.Where(value => (selector.Namespace is null && selector.Id is not null || value.Value.Namespace == (selector.Namespace ?? ResourceNamespace.Default))
            && (selector.Name is not null ? value.Value.Name == selector.Name : value.Value.Definition.ExpectedExtensionId == selector.Id)).ToList();
        if (selector.InstanceId is { } instance)
        {
            var requests = await store.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance, ExtensionKinds.AepEnrollmentRequest, 0, 1001, token);
            if (requests.Count > 1000) throw Invalid("The enrollment inventory exceeds its bounded limit.");
            matches = matches.Where(value => requests.Any(request => request.Value.Definition.InstanceId == instance
                && request.Value.Definition.RegistrationName == value.Value.Name && request.Value.Definition.TargetScopeRef == owner
                && request.Value.Definition.ExtensionId == value.Value.Definition.ExpectedExtensionId)).ToList();
        }
        if (registrations.Count > 1000 || matches.Count > 1) throw Invalid("The registration selector is ambiguous; select its exact installation.");
        if (matches.Count == 0) throw Unavailable("The selected extension registration is not materialized.");
        var registration = matches[0].Value;
        var result = new ResourceAccessIdentity(registration.Uid, owner, registration.Namespace, registration.Kind);
        await EnsureEnrolledAsync(result, selector.InstanceId, token);
        return result;
    }

    private async Task EnsureEnrolledAsync(ResourceAccessIdentity registration, Guid? instance, CancellationToken token)
    {
        var inventory = await identities.GetIdentityByUidAsync(registration.Uid, token)
            ?? throw Unavailable("The registration no longer exists.");
        var requests = await store.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance, ExtensionKinds.AepEnrollmentRequest, 0, 1001, token);
        if (requests.Count > 1000) throw Invalid("The enrollment inventory exceeds its bounded limit.");
        var saved = await store.GetExactAsync<ExtensionRegistrationResource>(ScopedResourceAddress.Create(registration.OwnerScopeRef,
            registration.Namespace, registration.Kind, inventory.Name), token);
        var matching = requests.Where(value => value.Value.Definition.RegistrationName == inventory.Name
            && value.Value.Definition.ExtensionId == saved?.Value.Definition.ExpectedExtensionId
            && value.Value.Definition.TargetScopeRef == registration.OwnerScopeRef && (instance is null || value.Value.Definition.InstanceId == instance)).ToArray();
        if (matching.Length == 0 && saved?.Value.Definition is { Source: not ExtensionRegistrationSource.Manual, ExpectedExtensionId: { } publicId })
        {
            var source = configuration.GetSection($"Agentstration:Extensions:{publicId}");
            if (string.Equals(source["EnrollmentMode"], "sharedKeyFile", StringComparison.OrdinalIgnoreCase)
                || source.GetSection("Instances").GetChildren().Any(value => value["RegistrationName"] == inventory.Name
                    && string.Equals(value["EnrollmentMode"], "sharedKeyFile", StringComparison.OrdinalIgnoreCase)))
                throw Unavailable("The configured extension has not completed enrollment yet.");
        }
        if (matching.Length > 0 && !matching.Any(value => value.Value.Definition.State is AepEnrollmentState.Available or AepEnrollmentState.Disabled))
            throw Unavailable("Enrollment has not completed materializing the extension contributions.");
    }
    private Task<bool> AuthorizeAsync(ResourceAccessIdentity identity, CancellationToken token) =>
        operations.WriteAsync(identity.Kind, identity.OwnerScopeRef, "resources/write", _ => Task.FromResult(true), token);
    internal static string? ContributionId(ResourceAccessDocument document)
    {
        if (document.Payload.TryGetProperty("definition", out var definition))
        {
            if (definition.TryGetProperty("externalId", out var external) && external.ValueKind == JsonValueKind.String) return external.GetString();
            if (definition.TryGetProperty("contributionId", out var contribution) && contribution.ValueKind == JsonValueKind.String) return contribution.GetString();
        }
        // These families persist the public contribution ID as their exact name; membership above is still verified.
        return document.Identity.Kind is "ConnectedServiceType" or "StorageType" ? document.Identity.Name : null;
    }
    internal static BootstrapDependencyException Unavailable(string message) => new("contribution_unavailable", message);
    internal static DeclarativeBootstrapException Invalid(string message) =>
        new("bootstrap_administration_invalid", new ArgumentException(message));
}
