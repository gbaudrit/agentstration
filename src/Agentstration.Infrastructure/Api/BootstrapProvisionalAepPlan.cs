using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;

namespace Agentstration.Web.Hosting;

internal static class BootstrapProvisionalAepPlan
{
    internal static bool UsesStage(BootstrapVersionedComposition composition) =>
        composition.Profiles?.Any(profile => profile?.ProvisionalAep is not null) == true
        || composition.UnitRoots?.Any(unit => unit?.ProvisionalAep is not null) == true
        || composition.DependencyCandidates?.Any(unit => unit?.ProvisionalAep is not null) == true;

    internal static IReadOnlyList<BootstrapDeclarativePlanAction> AddEnrollment(IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        IReadOnlyList<BootstrapProfileRevisionEvidence> profiles)
    {
        if (actions.Any(action => action.ProvisionalCatalogues is not null))
            throw new DeclarativeBootstrapException("bootstrap_plan_aep_enrollment_invalid");
        var catalogues = profiles.Select(profile => profile.ProvisionalAep?.Pin.Catalogue)
            .Concat(profiles.SelectMany(profile => profile.UnitRoots).Select(root => root.Pin.ProvisionalAep))
            .Concat(actions.Select(action => (action.Manifest?.Catalog ?? action.UnboundPublication?.Pin)?.ProvisionalAep))
            .OfType<BootstrapProvisionalAepCataloguePin>().Distinct()
            .OrderBy(catalogue => catalogue.Namespace, StringComparer.Ordinal).ThenBy(catalogue => catalogue.Version, StringComparer.Ordinal)
            .ThenBy(catalogue => catalogue.Digest, StringComparer.Ordinal).ToArray();
        if (catalogues.Length == 0) return actions;
        var groups = catalogues.GroupBy(catalogue => catalogue.Installation.StageId).OrderBy(group => group.Key).ToArray();
        if (groups.Any(group => group.Select(catalogue => catalogue.Installation).Distinct().Count() != 1)
            || groups.Select(group => group.First().Installation.RequestId).Distinct().Count() != groups.Length)
            throw new DeclarativeBootstrapException("bootstrap_plan_aep_enrollment_invalid");
        var enrollments = groups.Select(group => new BootstrapDeclarativePlanAction(EnrollmentId(group.Key),
            BootstrapDeclarativeActionKind.Enroll, null, group.First().Installation.TargetScope, null, null, null, [], ["selected"])
        { ProvisionalCatalogues = group.ToArray() }).ToArray();
        var ids = enrollments.Select(item => item.Id).ToArray();
        return [.. enrollments, .. actions.Select(action => action with { DependsOn = [.. action.DependsOn, .. ids] })];
    }

    internal static string EnrollmentId(Guid stageId) => $"aep:enroll:{stageId:N}";

    internal static IReadOnlyDictionary<Guid, BootstrapAepInstallationPin> ConfirmedInstallations(BootstrapDeclarativeExecution execution)
    {
        var stages = execution.ApprovedPlan.Actions.Where(action => action.ProvisionalCatalogues is { Count: > 0 })
            .ToDictionary(action => action.Id, action => action.ProvisionalCatalogues![0].Installation);
        var result = new Dictionary<Guid, BootstrapAepInstallationPin>();
        foreach (var step in execution.Steps)
        {
            if (step.Receipt?.AepEnrollment is not { } receipt) continue;
            if (step.State != BootstrapDeclarativeStepState.Committed || !stages.TryGetValue(step.Id, out var stage)
                || !MatchesInstallation(stage, receipt.Installation) || !result.TryAdd(stage.StageId, receipt.Installation))
                throw new DeclarativeBootstrapException("bootstrap_execution_aep_receipt_mismatch");
        }
        return result;
    }

    internal static bool MatchesInstallation(AepProvisionalInstallationPin staged, BootstrapAepInstallationPin installed) =>
        installed.InstanceId == staged.RequestId && installed.ExtensionId == staged.ExtensionId
        && installed.ExtensionVersion == staged.ExtensionVersion && installed.Enrollment.Uid == staged.EnrollmentUid
        && installed.Enrollment.Generation > staged.EnrollmentGeneration && installed.Registration.Uid != Guid.Empty;

    internal static BootstrapVersionedComposition Bind(BootstrapVersionedComposition composition, BootstrapAepInstallationPin installation) =>
        Bind(composition, InstallationsFor(composition, installation));

    internal static BootstrapVersionedComposition Bind(BootstrapVersionedComposition composition,
        IReadOnlyDictionary<Guid, BootstrapAepInstallationPin> installations) =>
        composition with
        {
            Profiles = composition.Profiles.Select(profile => profile.ProvisionalAep is { } provisional
                && installations.TryGetValue(provisional.Catalogue.Installation.StageId, out var installation)
                    ? profile with { ProvisionalAep = null, Aep = Bind(provisional, installation) } : profile).ToArray(),
            UnitRoots = composition.UnitRoots.Select(unit => Bind(unit, installations)).ToArray(),
            DependencyCandidates = composition.DependencyCandidates?.Select(unit => Bind(unit, installations)).ToArray(),
            Selections = composition.Selections?.Select(choice => choice with { Pin = Bind(choice.Pin, installations) }).ToArray()
        };

    internal static bool Equivalent(BootstrapDeclarativePlan approved, BootstrapDeclarativePlan installed, string actionId,
        BootstrapAepInstallationPin installation)
    {
        var stage = approved.Actions.SingleOrDefault(action => action.Id == actionId)?.ProvisionalCatalogues?.FirstOrDefault();
        return stage is not null && Equivalent(approved, installed, new Dictionary<Guid, BootstrapAepInstallationPin>
        { [stage.Installation.StageId] = installation });
    }

    internal static bool Equivalent(BootstrapDeclarativePlan approved, BootstrapDeclarativePlan installed,
        IReadOnlyDictionary<Guid, BootstrapAepInstallationPin> installations)
    {
        if (!installed.CanApprove || approved.Format != installed.Format || approved.ActorPrincipalId != installed.ActorPrincipalId
            || approved.Mode != installed.Mode || approved.Target != installed.Target || approved.Variant != installed.Variant
            || approved.MaximumEffects != installed.MaximumEffects || approved.NativeEvidenceDigest != installed.NativeEvidenceDigest
            || Digest(approved.PackDeployments) != Digest(installed.PackDeployments))
            return false;

        var mapped = installations.Keys.Select(EnrollmentId).ToHashSet(StringComparer.Ordinal);
        var actions = approved.Actions.Where(action => !mapped.Contains(action.Id)).Select(action => action with
        {
            DependsOn = action.DependsOn.Where(id => !mapped.Contains(id)).ToArray(),
            Manifest = action.Manifest is { Catalog: { } unit } manifest ? manifest with { Catalog = Bind(unit, installations) } : action.Manifest,
            UnboundPublication = action.UnboundPublication is { Pin: { } pin } publication
                ? publication with { Pin = Bind(pin, installations) } : action.UnboundPublication
        }).ToArray();
        if (Digest(actions.OrderBy(action => action.Id, StringComparer.Ordinal))
            != Digest(installed.Actions.OrderBy(action => action.Id, StringComparer.Ordinal))) return false;

        var changedProfiles = approved.Profiles.Where(profile => IsBound(profile.ProvisionalAep?.Pin.Catalogue)
            || profile.UnitRoots.Any(root => IsBound(root.Pin.ProvisionalAep))).Select(profile => profile.Profile).ToHashSet(StringComparer.Ordinal);
        var profiles = approved.Profiles.Select(profile =>
        {
            if (profile.ProvisionalAep is { } provisional && installations.TryGetValue(provisional.Pin.Catalogue.Installation.StageId, out var installation))
                profile = profile with { ProvisionalAep = null, Aep = new(Bind(provisional.Pin, installation), provisional.Files) };
            return profile with
            {
                UnitRoots = profile.UnitRoots.Select(root => root with { Pin = Bind(root.Pin, installations) }).ToArray(),
                CompositionDigest = changedProfiles.Contains(profile.Profile) ? string.Empty : profile.CompositionDigest
            };
        }).ToArray();
        var installedProfiles = installed.Profiles.Select(profile => changedProfiles.Contains(profile.Profile)
            ? profile with { CompositionDigest = string.Empty } : profile).ToArray();
        return Digest(profiles) == Digest(installedProfiles);

        bool IsBound(BootstrapProvisionalAepCataloguePin? pin) => pin is not null && installations.ContainsKey(pin.Installation.StageId);
    }

    private static IReadOnlyDictionary<Guid, BootstrapAepInstallationPin> InstallationsFor(BootstrapVersionedComposition composition,
        BootstrapAepInstallationPin installation) => composition.Profiles.Select(profile => profile.ProvisionalAep?.Catalogue)
        .Concat(composition.UnitRoots.Select(unit => unit.ProvisionalAep))
        .Concat((composition.DependencyCandidates ?? []).Select(unit => unit.ProvisionalAep))
        .OfType<BootstrapProvisionalAepCataloguePin>().Select(pin => pin.Installation.StageId).Distinct()
        .ToDictionary(stage => stage, _ => installation);

    private static BootstrapCatalogUnitPin Bind(BootstrapCatalogUnitPin unit, IReadOnlyDictionary<Guid, BootstrapAepInstallationPin> installations) =>
        unit.ProvisionalAep is { } provisional && installations.TryGetValue(provisional.Installation.StageId, out var installation)
            ? unit with { ProvisionalAep = null, Aep = Bind(provisional, installation) }
            : unit;

    private static BootstrapAepProfilePin Bind(BootstrapProvisionalAepProfilePin profile, BootstrapAepInstallationPin installation) =>
        new(Bind(profile.Catalogue, installation), profile.Name, profile.Version, profile.Locale, profile.Digest);

    private static BootstrapAepCataloguePin Bind(BootstrapProvisionalAepCataloguePin catalogue, BootstrapAepInstallationPin installation)
    {
        if (!MatchesInstallation(catalogue.Installation, installation))
            throw new DeclarativeBootstrapException("bootstrap_execution_aep_receipt_mismatch");
        return new(installation, catalogue.Namespace, catalogue.Version, catalogue.Digest);
    }

    private static string Digest<T>(T value) => ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));
}
