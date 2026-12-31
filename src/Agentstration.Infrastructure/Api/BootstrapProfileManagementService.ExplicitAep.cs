using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    internal async Task<BootstrapDeclarativePlan> AuthorizeExplicitAepPlanAsync(BootstrapDeclarativePlan plan, string policy,
        CancellationToken cancellationToken)
    {
        if (aepPolicies is null || plan.Target.ExistingScope is not { } target || plan.Actions.Any(action => action.ProvisionalCatalogues is not null))
            throw new DeclarativeBootstrapException("bootstrap_policy_selection_invalid");
        var profiles = plan.Profiles.Select(profile => profile.Aep?.Pin).OfType<BootstrapAepProfilePin>().ToArray();
        var units = plan.Actions.Select(action => action.Manifest?.Catalog).OfType<BootstrapCatalogUnitPin>()
            .Where(unit => unit.Aep is not null).Distinct().ToArray();
        if (profiles.Select(profile => profile.Catalogue).Concat(units.Select(unit => unit.Aep!)).Distinct().Take(2).ToArray()
            is not [var catalogue])
            throw new DeclarativeBootstrapException("bootstrap_policy_selection_invalid");

        using var system = scopes.PushSystem();
        var selected = catalogue.Installation;
        var stored = await store.GetExactAsync<AepEnrollmentRequestResource>(new(ResourceScopeRef.Instance, ResourceNamespace.Default,
            ExtensionKinds.AepEnrollmentRequest, selected.InstanceId.ToString("N")), cancellationToken);
        if (stored?.Value.Definition is not { State: AepEnrollmentState.Available } enrollment
            || enrollment.InstanceId != selected.InstanceId || enrollment.ExtensionId != selected.ExtensionId
            || enrollment.ExtensionVersion != selected.ExtensionVersion || enrollment.TargetScopeRef != target
            || stored.Value.Uid != selected.Enrollment.Uid || stored.Value.Generation != selected.Enrollment.Generation
            || stored.ETag != selected.Enrollment.ETag)
            throw new DeclarativeBootstrapException("bootstrap_policy_catalogue_changed");

        var origin = new ExtensionDeclarativeCatalogueOrigin(catalogue.Namespace, catalogue.Version, catalogue.Digest);
        var effectCount = Math.Max(1, plan.Actions.Count(action => action.Kind != BootstrapDeclarativeActionKind.Retain));
        var request = new ExtensionDeclarativePolicyRequest(policy, selected.ExtensionId, selected.InstanceId, selected.ExtensionVersion,
            enrollment.Endpoint, target, origin, ExtensionDeclarativeOperation.ExplicitProfile, effectCount);
        var profileUnits = plan.Profiles.Where(profile => profile.Aep is not null)
            .SelectMany(profile => profile.UnitRoots).Select(root => root.Pin).ToHashSet();
        var requests = profiles.Select(profile => request with { Profile = new(profile.Name, profile.Version, profile.Locale, profile.Digest) })
            .Concat(units.Where(unit => !profileUnits.Contains(unit)).Select(unit => request with
            { Operation = ExtensionDeclarativeOperation.RequiredDependency, Dependency = Address(unit) })).Distinct().ToArray();
        var decisions = new List<ExtensionDeclarativePolicyDecision>(requests.Length);
        try
        {
            foreach (var exact in requests)
                decisions.Add(await aepPolicies.AuthorizeDeclarativeAsync(exact, cancellationToken));
            if (decisions.Select(decision => decision.Policy).Distinct().Count() != 1)
                throw new DeclarativeBootstrapException("enrollment_policy_changed");
        }
        catch (AepEnrollmentException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }

        var approval = new BootstrapExplicitAepApproval(plan.Fingerprint, decisions.AsReadOnly());
        return plan with { ExplicitAep = approval, Fingerprint = ExplicitAepFingerprint(approval) };
    }

    internal static string ExplicitAepFingerprint(BootstrapExplicitAepApproval approval) =>
        ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(approval, JsonSerializerOptions.Web));

    private async Task RequireDeclarativeAepAuthorityAsync(BootstrapApplicationResource application, BootstrapDeclarativePlan plan,
        CancellationToken cancellationToken)
    {
        await RequireAutomaticAepAuthorityAsync(plan, cancellationToken);
        await RequireExplicitAepAuthorityAsync(plan, application.Definition.StartedAt, cancellationToken);
    }

    private async Task RequireExplicitAepAuthorityAsync(BootstrapDeclarativePlan plan, DateTimeOffset started,
        CancellationToken cancellationToken)
    {
        if (plan.ExplicitAep is not { } approval) return;
        if (aepPolicies is null || approval.Decisions.Count == 0 || plan.Fingerprint != ExplicitAepFingerprint(approval)
            || approval.Decisions.Any(decision => started.AddSeconds(decision.TimeoutSeconds) <= timeProvider.GetUtcNow()))
            throw new BootstrapApprovedPreflightException("bootstrap_policy_approval_expired");
        try
        {
            using var system = scopes.PushSystem();
            foreach (var decision in approval.Decisions)
                await aepPolicies.RevalidateDeclarativeAsync(decision, cancellationToken);
        }
        catch (AepEnrollmentException exception) { throw new BootstrapApprovedPreflightException(exception.Code, exception); }
    }
}
