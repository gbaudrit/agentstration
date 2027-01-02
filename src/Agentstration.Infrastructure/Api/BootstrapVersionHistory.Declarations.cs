using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapVersionHistory
{
    internal static string DeclarativeProfileId(BootstrapProfileRevisionEvidence revision) =>
        ProfileId(revision.Profile, revision, revision.Source);

    public async Task<IReadOnlyList<ScopedBootstrapApplication>> FindDeclarationsAsync(ResourceScopeRef scope,
        BootstrapHistoryLink link, CancellationToken cancellationToken)
    {
        if ((link.ResourceUid.HasValue == link.ExtensionRegistrationUid.HasValue)
            || link.ResourceUid == Guid.Empty || link.ExtensionRegistrationUid == Guid.Empty)
            throw new BootstrapRequestException("bootstrap_history_link_invalid");
        return await MatchDeclarationsAsync(scope, execution => MatchesLink(execution, link), cancellationToken);
    }

    private Task<IReadOnlyList<ScopedBootstrapApplication>> MatchDeclarationsAsync(ResourceScopeRef scope,
        Func<BootstrapDeclarativeExecution, bool> matches, CancellationToken cancellationToken) =>
        ReadDeclarationsAsync<IReadOnlyList<ScopedBootstrapApplication>>(scope, async (resolved, token) =>
        {
            var results = new List<ScopedBootstrapApplication>();
            var inventory = new Dictionary<ResourceScopeRef, IReadOnlyDictionary<Guid, ResourceInventoryEntry>>();
            foreach (var owner in DeclarationOwners(resolved))
            {
                const int pageSize = 100;
                for (var offset = 0; ; offset += pageSize)
                {
                    var page = await store.ListExactAsync<BootstrapApplicationResource>(owner, BootstrapKinds.BootstrapApplication,
                        offset, pageSize, token);
                    foreach (var application in page)
                        if (BelongsTo(application.Value, scope) && matches(application.Value.Definition.DeclarativeExecution!))
                            results.Add(await WithAvailableResourcesAsync(ProjectDeclaration(application.Value, scope), inventory, token));
                    if (page.Count < pageSize) break;
                }
            }
            return results.OrderByDescending(item => item.StartedAt).ThenBy(item => item.Id).ToArray();
        }, [], cancellationToken);

    private Task<ScopedBootstrapApplication?> GetDeclarationAsync(ResourceScopeRef scope, Guid id, CancellationToken cancellationToken) =>
        ReadDeclarationsAsync<ScopedBootstrapApplication?>(scope, async (resolved, token) =>
        {
            foreach (var owner in DeclarationOwners(resolved))
            {
                var saved = await store.GetExactAsync<BootstrapApplicationResource>(
                    Address(owner, BootstrapKinds.BootstrapApplication, id.ToString("N")), token);
                if (saved is not null && BelongsTo(saved.Value, scope))
                    return await WithAvailableResourcesAsync(ProjectDeclaration(saved.Value, scope), [], token);
            }
            return null;
        }, null, cancellationToken);

    private async Task<T> ReadDeclarationsAsync<T>(ResourceScopeRef scope, Func<ResolvedResourceScope, CancellationToken, Task<T>> read,
        T unavailable, CancellationToken cancellationToken)
    {
        if (historyScopes is null) return unavailable;
        try
        {
            if (historyContext?.AccessMode == ControlPlaneAccessMode.Instance && historyAuthorization is not null
                && await historyAuthorization.IsPlatformAdministratorAsync(historyContext.Current.PrincipalId, cancellationToken))
                return await ReadRequestedScopeAsync(cancellationToken);
            return await historyScopes.WriteAsync(BootstrapKinds.BootstrapApplication, scope, AuthorizationPermissions.ResourcesRead,
                ReadRequestedScopeAsync, cancellationToken);
        }
        catch (Exception exception) when (exception is ResourceScopeAccessDeniedException or ResourceScopePolicyException or AuthorizationDeniedException)
        {
            return unavailable;
        }

        async Task<T> ReadRequestedScopeAsync(CancellationToken token)
        {
            using var system = scopes.PushSystem();
            var resolved = await scopeResolver.ResolveAsync(scope, token);
            return resolved is null ? unavailable : await read(resolved, token);
        }
    }

    private static IEnumerable<ResourceScopeRef> DeclarationOwners(ResolvedResourceScope scope)
    {
        yield return scope.Scope.Ref;
        if (scope.Scope.Ref.Kind == ResourceScopeKind.Workspace && scope.Ancestors.FirstOrDefault(item =>
                item.Kind == ResourceScopeKind.Tenant) is { } tenant)
            yield return tenant.Ref;
    }

    private static bool BelongsTo(BootstrapApplicationResource application, ResourceScopeRef scope) =>
        application.Definition.DeclarativeExecution is { } execution
        && (application.ScopeRef == scope || execution.CreatedWorkspace?.WorkspaceId is { } workspace
            && ResourceScopeRef.Workspace(workspace) == scope);

    private static bool MatchesLink(BootstrapDeclarativeExecution execution, BootstrapHistoryLink link)
    {
        if (link.ResourceUid is { } resource)
            return execution.Steps.Any(step => step.Receipt?.Revision?.Uid == resource);
        var registration = link.ExtensionRegistrationUid;
        return execution.Steps.Any(step => step.Receipt?.AepEnrollment?.Installation.Registration.Uid == registration)
            || execution.ApprovedPlan.Profiles.Any(profile => profile.Aep?.Pin.Catalogue.Installation.Registration.Uid == registration
                   || profile.UnitRoots.Any(root => root.Pin.Aep?.Installation.Registration.Uid == registration))
            || execution.ApprovedPlan.Actions.Any(action =>
                (action.Manifest?.Catalog?.Aep ?? action.UnboundPublication?.Pin?.Aep)?.Installation.Registration.Uid == registration);
    }

    private static IReadOnlyList<BootstrapProfileRevisionEvidence> DeclarationRevisions(BootstrapDeclarativeExecution execution) =>
        execution.Steps.FirstOrDefault(step => step.Receipt?.AepEnrollment?.Plan is not null)?.Receipt?.AepEnrollment?.Plan?.Profiles
            ?? execution.ApprovedPlan.Profiles;

    private static ScopedBootstrapApplication ProjectDeclaration(BootstrapApplicationResource application, ResourceScopeRef scope)
    {
        var definition = application.Definition;
        var execution = definition.DeclarativeExecution!;
        var plan = execution.ApprovedPlan;
        var versions = DeclarationRevisions(execution).Select(revision => new AppliedBootstrapVersion(DeclarativeProfileId(revision), revision.Version,
            plan.Target.Scope, revision.ContentDigest, definition.StartedAt, revision.Source)
        { Composition = revision }).ToArray();
        var effects = plan.Actions.Join(execution.Steps, action => action.Id, step => step.Id,
            (action, step) => new BootstrapDeclarationEffect(action, step.State, step.Receipt, step.Attempts, step.Code, step.CompletedAt),
            StringComparer.Ordinal).ToArray();
        var rows = new List<BootstrapAppliedResource>();
        foreach (var effect in effects)
        {
            if (effect.Action.Resource is not { } address) continue;
            var profile = versions.FirstOrDefault(version => effect.Action.Reasons.Contains("profile:" + version.Composition!.Profile,
                StringComparer.Ordinal));
            var disposition = effect.State switch
            {
                BootstrapDeclarativeStepState.Committed => effect.Action.Kind switch
                {
                    BootstrapDeclarativeActionKind.Update => BootstrapResourceDisposition.Update,
                    BootstrapDeclarativeActionKind.Delete => BootstrapResourceDisposition.Delete,
                    BootstrapDeclarativeActionKind.Unlist => BootstrapResourceDisposition.Unlist,
                    _ => BootstrapResourceDisposition.Create
                },
                BootstrapDeclarativeStepState.Retained => BootstrapResourceDisposition.Skip,
                BootstrapDeclarativeStepState.Failed or BootstrapDeclarativeStepState.Blocked => BootstrapResourceDisposition.Failed,
                _ => (BootstrapResourceDisposition?)null
            };
            if (disposition is null) continue;
            rows.Add(new(profile?.Composition?.Profile ?? string.Empty, effect.Action.Manifest?.ManifestPath ?? string.Empty,
                address.Kind, address.Name, disposition.Value, effect.Code)
            {
                ProfileId = profile?.ProfileId,
                Version = profile?.Version,
                OwnerScope = effect.Receipt?.Address?.ScopeRef ?? effect.Action.Owner,
                Namespace = address.Namespace,
                ResourceUid = effect.Receipt?.Revision?.Uid,
                Pack = (effect.Action.ExpectedPack?.Selection.Archive.Identity
                    ?? effect.Action.Delete?.PackDeployment?.Selection.Identity)?.ToString()
            });
        }
        return new(execution.ApplicationId, execution.ApplicationId, scope, definition.Source, definition.StartedAt,
            definition.CompletedAt, definition.Status, versions, [], rows)
        {
            Declaration = new(plan.Fingerprint, plan.ActorPrincipalId, plan.Mode, plan.Target, plan.Variant, effects,
                definition.SupersedesApplicationId)
        };
    }
}
