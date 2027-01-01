using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    private PackVariantChoice? maintenanceVariant;
    private PackDeletionChoice? maintenanceDeletion;
    private string selectedPackVariant = string.Empty;
    private readonly HashSet<Guid> selectedPackDefinitions = [];

    private async Task<PackDeploymentInventoryDetails?> ReadPackDeploymentAsync(MaintenanceRoute route,
        ResourceScopeRef owner, CancellationToken token)
    {
        if (owner.Kind != ResourceScopeKind.Workspace || route.Publisher is not { Length: > 0 and <= 60 }
            || route.Name is not { Length: > 0 and <= 60 }
            || !Guid.TryParseExact(route.Uid, "D", out var profileUid) || profileUid == Guid.Empty
            || !Guid.TryParseExact(route.Installation, "D", out var installationUid) || installationUid == Guid.Empty
            || Services.GetService<IPacksClient>() is not { } packs) return null;

        var identity = new PackIdentity(route.Publisher, route.Name);
        var inventory = await packs.GetDeploymentInventoryAsync(owner, identity, profileUid, token);
        var row = inventory.Deployment;
        return row.Target == owner && row.Identity == identity && row.Deployment.Uid == profileUid && row.InstallationUid == installationUid
            && row.ActiveRelease is not null && row.LatestAttempt?.Status != PackDeploymentAttemptStatus.Running ? inventory : null;
    }

    private static async Task<IReadOnlyList<PackDeploymentInventoryRow>?> ReadActivePackDeploymentsAsync(IPacksClient packs,
        ResourceScopeRef owner, PackIdentity identity, CancellationToken token)
    {
        var active = new List<PackDeploymentInventoryRow>();
        var seen = new HashSet<PackDeploymentInventoryCursor>();
        PackDeploymentInventoryCursor? cursor = null;
        do
        {
            var page = await packs.ListDeploymentInventoryAsync(owner, 100, cursor, token);
            active.AddRange(page.Items.Where(row => row.Target == owner && row.Identity == identity && row.ActiveRelease is not null));
            cursor = page.Next;
            if (cursor is not null && !seen.Add(cursor)) return null;
        } while (cursor is not null);
        return active;
    }

    private async Task<PackVariantChoice?> ReadPackVariantAsync(PackDeploymentInventoryRow row, BootstrapApplicationTarget? target,
        CancellationToken token)
    {
        if (row.ActiveRelease is not { } release || row.ActiveVariant is not { } current
            || row.ActiveApplicationId is not { } activeId || activeId == Guid.Empty
            || target is not { WorkspaceId: { } workspace } || workspace != row.Target.TargetId
            || Services.GetService<IPacksClient>() is not { } packs) return null;
        var archive = new PackArchivePin(row.Identity, release.Version, "sha256:" + release.ArchiveSha256);
        var application = await Client.GetScopedApplicationAsync(activeId, row.Target, token);
        if (application is not { Declaration: { } journal, Status: BootstrapApplicationStatus.Succeeded }
            || application.Id != activeId || application.Scope != row.Target || journal.Variant != current) return null;
        var active = await ReadActivePackDeploymentsAsync(packs, row.Target, row.Identity, token);
        if (active is not { Count: > 0 } || active.All(profile => profile.Deployment != row.Deployment)
            || active.Any(profile => profile.InstallationUid != row.InstallationUid || profile.ActiveRelease != release
                || profile.ActiveVariant != current || profile.ActiveApplicationId != activeId
                || profile.LatestAttempt?.Status == PackDeploymentAttemptStatus.Running)
            || active.Select(profile => profile.Deployment.Profile).Distinct(StringComparer.Ordinal).Count() != active.Count) return null;

        var revisions = application.Versions.Select(version => version.Composition).OfType<BootstrapProfileRevisionEvidence>()
            .Where(revision => revision.Pack?.Selection.Archive == archive).ToArray();
        if (revisions.Length != active.Count) return null;
        var pins = new List<BootstrapPinnedProfile>();
        var available = new List<IReadOnlyList<string>>();
        foreach (var deployment in active.OrderBy(profile => profile.Deployment.Profile, StringComparer.Ordinal))
        {
            if (revisions.Where(profile => profile.Profile == deployment.Deployment.Profile).ToArray() is not [var matched])
                return null;
            var pin = new BootstrapPinnedProfile(matched.Version, matched.ContentDigest) { Pack = matched.Pack };
            var summary = pin.Pack?.Bundle is null ? await Client.GetPackProfileAsync(pin, token)
                : await ReadBundledVariantProfileAsync(pin, matched.Profile, target, current, token);
            if (summary is not { Valid: true, Scope: BootstrapProfileScope.Workspace } || summary.Name != matched.Profile
                || summary.Version != pin.Version || summary.Digest != pin.Digest) return null;
            if (summary.Infrastructure is { } infrastructure)
                available.Add(infrastructure.Variants.Select(variant => variant.Name).ToArray());
            pins.Add(pin);
        }
        if (available.Count == 0) return null;
        var alternatives = available[0].Where(name => name != current && available.All(list => list.Contains(name, StringComparer.Ordinal)))
            .Distinct(StringComparer.Ordinal).ToArray();
        return alternatives.Length == 0 ? null : new(row.Target, row.InstallationUid, activeId, archive, current, pins, alternatives);
    }

    private async Task<BootstrapProfileSummary?> ReadBundledVariantProfileAsync(BootstrapPinnedProfile pin, string profile,
        BootstrapApplicationTarget target, string currentVariant, CancellationToken token)
    {
        // The standalone profile lookup has no destination; a bundled archive must be reopened in its Workspace.
        var observed = await Client.PreviewAsync(new([], target)
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, [pin], []),
            Variant = currentVariant
        }, token);
        return observed.Profiles.Where(summary => summary.Name == profile).ToArray() is [var matching] ? matching : null;
    }

    private Task PreviewPackVariantAsync() => maintenanceVariant is { } choice
        && choice.Alternatives.Contains(selectedPackVariant, StringComparer.Ordinal)
        ? ReviewMaintenanceAsync(new([], maintenanceTarget)
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, choice.Profiles, []),
            Variant = selectedPackVariant,
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 512)
        }) : Task.CompletedTask;

    private static PackDeletionChoice? BuildPackDeletion(PackDeploymentInventoryDetails inventory)
    {
        var row = inventory.Deployment;
        var targets = inventory.ManagedInventory.Where(resource => BootstrapMaintenanceNavigation.CanSelectPackDefinition(row.Target, resource))
            .Select(resource => new ResourceLifecycleTarget(resource.Uid, new(resource.Owner, resource.Namespace, resource.Kind, resource.Name)))
            .OrderBy(target => target.Address.Kind, StringComparer.Ordinal).ThenBy(target => target.Address.Name, StringComparer.Ordinal).ToArray();
        return targets.Length > 0 && targets.Select(target => target.Uid).Distinct().Count() == targets.Length
            ? new(row.Target, new(row.Identity, row.InstallationUid, row.Deployment.Uid), targets) : null;
    }

    private void SelectPackDefinition(Guid uid, bool selected)
    {
        if (selected) selectedPackDefinitions.Add(uid);
        else selectedPackDefinitions.Remove(uid);
    }

    private Task PreviewPackDeletionAsync()
    {
        if (maintenanceDeletion is not { } choice || selectedPackDefinitions.Count is < 1 or > 512) return Task.CompletedTask;
        var targets = choice.Targets.Where(target => selectedPackDefinitions.Contains(target.Uid)).ToArray();
        if (targets.Length != selectedPackDefinitions.Count) return Task.CompletedTask;
        var request = new BootstrapDeleteRequest(targets[0]) { PackDeployment = choice.Selection };
        if (targets.Length > 1)
            request = request with
            {
                AdditionalPackTargets = targets.Skip(1).Select(target => new BootstrapPackDeleteTarget(target,
                choice.Selection.ProfileDeploymentUid)).ToArray()
            };
        return ReviewMaintenanceAsync(new([], maintenanceTarget)
        {
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, targets.Length) { Delete = request }
        });
    }

    private static bool MatchesDeletionSelection(BootstrapDeclarativePlan plan, BootstrapDeleteRequest request)
    {
        if (request.PackDeployment is not { } pack)
            return plan.Actions is [{ Kind: BootstrapDeclarativeActionKind.Delete, Delete: { PackDeployment: null, Target: var target } }]
                && target == request.Target && request.AdditionalPackTargets is not { Count: > 0 };

        var expected = new[] { (request.Target, pack) }.Concat((request.AdditionalPackTargets ?? []).Select(item =>
            (item.Target, pack with { ProfileDeploymentUid = item.ProfileDeploymentUid }))).ToHashSet();
        if (plan.Actions.Count != 1 + (request.AdditionalPackTargets?.Count ?? 0) || plan.Actions.Count != expected.Count
            || plan.Actions[0].Delete?.PackDeployment is not { DeploymentETag.Length: > 0 } first
            || first.ActiveApplicationUid == Guid.Empty) return false;
        return plan.Actions.All(action => action is
        { Kind: BootstrapDeclarativeActionKind.Delete, Delete: { Target: var target, PackDeployment: { } evidence } }
            && action.Owner == target.Address.ScopeRef && action.Resource == target.Address.Address
            && action.ExpectedRevision?.Uid == target.Uid && evidence.ActiveApplicationUid == first.ActiveApplicationUid
            && evidence.DeploymentETag == first.DeploymentETag && expected.Remove((target, evidence.Selection)));
    }

    private sealed record PackVariantChoice(ResourceScopeRef Owner, Guid InstallationUid, Guid ActiveApplicationId, PackArchivePin Archive, string Current,
        IReadOnlyList<BootstrapPinnedProfile> Profiles, IReadOnlyList<string> Alternatives);

    private sealed record PackDeletionChoice(ResourceScopeRef Owner, BootstrapPackDeleteSelection Selection,
        IReadOnlyList<ResourceLifecycleTarget> Targets);
}
