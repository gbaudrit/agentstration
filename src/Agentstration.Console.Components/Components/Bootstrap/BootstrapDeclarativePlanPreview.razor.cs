using Agentstration.Bootstrap.Contracts;
using Agentstration.Resources;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components.Bootstrap;

public partial class BootstrapDeclarativePlanPreview
{
    private const int PageSize = 25;
    private int actionPage = 1;
    private string? fingerprint;

    [Parameter, EditorRequired] public BootstrapDeclarativePlan Plan { get; set; } = default!;

    protected override void OnParametersSet()
    {
        if (fingerprint == Plan.Fingerprint) return;
        fingerprint = Plan.Fingerprint;
        actionPage = 1;
    }

    private bool UsesRemoteProvider => Plan.Profiles.Any(profile => profile.Aep is not null || profile.ProvisionalAep is not null)
        || Plan.Actions.Any(action => action.Kind is BootstrapDeclarativeActionKind.Discover or BootstrapDeclarativeActionKind.Enroll
            || action.StoreToolActivation is not null || CataloguePin(action)?.Aep is not null);

    private static BootstrapCatalogUnitPin? CataloguePin(BootstrapDeclarativePlanAction action) =>
        action.Manifest?.Catalog ?? action.UnboundPublication?.Pin ?? action.Unlist?.AepPredecessor;

    private string ActionSummary => string.Join(" · ", Plan.Actions.GroupBy(action => action.Kind)
        .Select(group => T("PlanActionTotal", T($"PlanAction.{group.Key}"), group.Count())));

    private IEnumerable<PlanFact> ProfileEvidence(BootstrapProfileRevisionEvidence profile)
    {
        if (profile.Aep is { Pin: var aep })
        {
            yield return Fact("PlanOrigin", T("PlanOriginAep"), false);
            foreach (var fact in AepEvidence(aep.Catalogue)) yield return fact;
            yield return Fact("PlanPath", $"{aep.Name}/{aep.Version}/{aep.Locale}");
        }
        else if (profile.ProvisionalAep is { Pin: var staged })
        {
            foreach (var fact in AepStageEvidence(staged.Catalogue)) yield return fact;
            yield return Fact("PlanPath", $"{staged.Name}/{staged.Version}/{staged.Locale}");
        }
        else if (profile.Pack is { } pack)
        {
            foreach (var fact in PackEvidence(pack)) yield return fact;
        }
        else if (profile.Source is { } source)
        {
            yield return Fact("PlanOrigin", T("PlanOriginSource"), false);
            yield return Fact("PlanCatalogue", $"{source.Publisher}/{source.SourceName}@{source.SourceVersion}/{source.CatalogName}");
            yield return Fact("PlanPublicationScope", source.ScopeRef.Value);
            yield return Fact("PlanSourceVersion", $"{source.SourceUid:D} · {source.SourceVersionUid:D} · {source.Channel}");
            yield return Fact("PlanSnapshot", $"{source.SnapshotUid:D} · {source.SnapshotDigest}");
            yield return Fact("PlanPath", source.Path);
        }
        else
        {
            yield return Fact("PlanOrigin", T("PlanOriginLocal"), false);
        }
        yield return Fact("PlanContentDigest", profile.ContentDigest);
    }

    private IEnumerable<PlanFact> ActionFacts(BootstrapDeclarativePlanAction action)
    {
        yield return Fact("PlanActionId", action.Id);
        if (action.Owner is { } owner)
            yield return Fact("Target", owner.Value);
        else if (Plan.Target.PlannedWorkspace is { } workspace)
            yield return Fact("Target", T("PlanSymbolicAction", workspace.Name), false);

        var catalog = CataloguePin(action);
        var source = action.Manifest?.Source ?? action.UnboundPublication?.Source;
        var pack = action.ExpectedPack ?? action.UnboundPublication?.Pack;
        var governance = action.ExpectedGovernance;
        if (pack is not null)
        {
            foreach (var fact in PackEvidence(pack)) yield return fact;
        }
        else if (catalog?.Aep is { } aep)
        {
            yield return Fact("PlanOrigin", T("PlanOriginAep"), false);
            foreach (var fact in AepEvidence(aep)) yield return fact;
        }
        else if (catalog?.ProvisionalAep is { } staged)
        {
            foreach (var fact in AepStageEvidence(staged)) yield return fact;
        }
        else if (action.ProvisionalCatalogues is { Count: > 0 } releases)
        {
            foreach (var release in releases)
                foreach (var fact in AepStageEvidence(release)) yield return fact;
        }
        else if (source is not null || catalog?.Source is not null)
        {
            yield return Fact("PlanOrigin", T("PlanOriginSource"), false);
        }
        else if (catalog?.LocalInstallationUid is { } installation)
        {
            yield return Fact("PlanOrigin", T("PlanOriginLocal"), false);
            yield return Fact("PlanInstallation", installation.ToString("D"));
        }
        else if (action.Manifest is not null || action.UnboundPublication is not null)
        {
            yield return Fact("PlanOrigin", T("PlanOriginProfileDeclaration"), false);
        }
        else if (governance is not null)
        {
            yield return Fact("PlanOrigin", T($"PlanNativeOrigin.{governance.Origin.Kind}"), false);
            if (governance.Origin.Reference is { } reference) yield return Fact("PlanOriginReference", reference);
            if (governance.Origin.Version is { } version) yield return Fact("ProfileVersion", version);
        }

        if (catalog is { Reference: var referencePin })
        {
            var identity = referencePin.Manifest;
            yield return Fact("PlanCatalogue", $"{referencePin.Catalog.Provider}/{referencePin.Catalog.Name}");
            yield return Fact("PlanPublication", $"{identity.Namespace}/{identity.Kind}/{identity.Name}@{identity.Version}/{identity.Locale}");
            yield return Fact("PlanCatalogueDigest", catalog.IndexDigest);
        }
        if (source is not null)
        {
            yield return Fact("PlanSourceVersion", $"{source.SourceUid:D} · {source.SourceVersion} · {source.SourceVersionUid:D} · {source.Channel}");
            yield return Fact("PlanSnapshot", $"{source.SnapshotUid:D} · {source.SnapshotDigest}");
        }
        else if (catalog?.Source is { } sourcePin)
        {
            yield return Fact("PlanPublicationScope", sourcePin.Selection.ScopeRef.Value);
            yield return Fact("PlanSourceVersion", $"{sourcePin.SourceUid:D} · {sourcePin.Selection.SourceVersionUid:D} · {sourcePin.Selection.Channel}");
            yield return Fact("PlanSnapshot", $"{sourcePin.Selection.SnapshotUid:D} · {sourcePin.SnapshotDigest}");
        }
        if (action.Manifest?.ManifestPath is { } path) yield return Fact("PlanPath", path);
        if ((action.Manifest?.ContentDigest ?? action.UnboundPublication?.ContentDigest) is { } digest)
            yield return Fact("PlanContentDigest", digest);

        if (governance?.ManagedBy is { } managed)
        {
            yield return Fact("PlanAuthority", T($"PlanAuthorityKind.{managed.Kind}"), false);
            yield return Fact("PlanAuthorityReference", managed.Version is { } version ? $"{managed.Reference}@{version}" : managed.Reference);
        }
        else if (pack is not null)
        {
            yield return Fact("PlanAuthority", T("PlanAuthorityKind.PackInstallation"), false);
        }
        else if ((action.Manifest?.ManagementIntent ?? action.UnboundPublication?.ManagementIntent) is { } intent)
        {
            yield return Fact("PlanAuthority", T($"PlanManagementIntent.{intent}"), false);
        }
        else if (governance is not null)
        {
            yield return Fact("PlanAuthority", T("PlanManagementIntent.Editable"), false);
        }
        else if (action.Deferred)
        {
            yield return Fact("PlanAuthority", T("PlanDeferredCheck"), false);
        }

        if (action.ExpectedRevision is { } revision)
        {
            yield return Fact("PlanRevisionUid", revision.Uid.ToString("D"));
            if (revision.Generation is { } generation) yield return Fact("PlanGeneration", generation.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (revision.Version is { } version) yield return Fact("ProfileVersion", version);
            if (revision.ETag is { } etag) yield return Fact("PlanETag", etag);
        }
        if (action.StoreProfilePublication is { } publication)
        {
            yield return Fact("PlanStoreDraft", publication.Definition.ToString());
            yield return Fact("PlanPublication", publication.Version);
            yield return Fact("PlanContentDigest", publication.Digest);
        }
        if (action.StoreToolActivation is { } activation)
        {
            yield return Fact("PlanPublication", $"{activation.Request.Profile} · {activation.Request.ProfileUid:D}");
            yield return Fact("PlanContentDigest", activation.Request.ProfileDigest);
            yield return Fact("PlanStoreOperation", activation.Request.Operation);
            if (activation.Request.OperationProfile is { } profile)
                yield return Fact("PlanStoreOperationProfile", $"{profile}@{activation.Request.OperationProfileVersion}");
            yield return Fact("PlanInstallation", $"{activation.Installation} · {activation.InstallationUid:D}");
            yield return Fact("PlanStoreMappingDigest", activation.MappingDigest);
        }
        if (action.Unlist?.SuccessorActionId is { } successorId
            && Plan.Actions.FirstOrDefault(candidate => candidate.Id == successorId)?.Manifest is { Target: var successor })
            yield return Fact("PlanReplacementSuccessor", successor.ToString());
        if (action.Delete is { ImpactBasis: "tool-category-presentation-only" })
            yield return Fact("PlanDeleteImpactBasis", T("PlanDeleteToolCategoryImpact"), false);
    }

    private IEnumerable<PlanFact> SchemaMigrationFacts(BootstrapSchemaMigrationPreview migration)
    {
        var previous = migration.Selection.PreviousPublication;
        var consumer = migration.Selection.Consumer;
        yield return Fact("PlanSchemaCompatibility", T($"PlanSchemaCompatibility.{migration.Status}"), false);
        yield return Fact("PlanPreviousSchemaPublication", $"{previous.Address} · {previous.Version}");
        yield return Fact("PlanSuccessorSchemaPublication", $"{migration.SuccessorPublication} · {migration.SuccessorVersion}");
        yield return Fact("PlanSchemaConsumer", $"{consumer.Address} · {consumer.Uid:D}");
        if (migration.Selection.ApplyRebind)
            yield return Fact("PlanSchemaMigrationAction", T("PlanSchemaRebindRequested"), false);
    }

    private static bool HasPackVariantChange(BootstrapApprovedPackDeployment deployment) =>
        deployment.VariantComparison is { } comparison
        && !string.Equals(comparison.ActiveVariant, comparison.RequestedVariant, StringComparison.Ordinal);

    private IEnumerable<PlanFact> PackVariantEvidence(BootstrapApprovedPackDeployment deployment, BootstrapPackVariantComparison comparison)
    {
        yield return Fact("PlanPackVariantArchive", $"{deployment.Archive.Identity}@{deployment.Archive.Version}");
        yield return Fact("PlanPackCurrentVariant", comparison.ActiveVariant ?? T("PlanPackNoVariant"), comparison.ActiveVariant is not null);
        yield return Fact("PlanPackRequestedVariant", comparison.RequestedVariant ?? T("PlanPackNoVariant"), comparison.RequestedVariant is not null);
        foreach (var change in comparison.ModelChanges ?? [])
        {
            yield return Fact($"PlanPackModelRole.{change.Role}", change.Profile);
            yield return Fact("PlanPackActiveModelBinding", ModelBinding(change.Active, change.ActiveModel), false);
            yield return Fact("PlanPackRequestedModelBinding", ModelBinding(change.Requested, change.RequestedModel), false);
        }
        foreach (var consumer in comparison.AffectedConsumers ?? [])
        {
            var version = consumer.Publication?.Revision.Version ?? consumer.Current.Version;
            yield return Fact("PlanPackAffectedResource", version is null ? consumer.Address.ToString() : $"{consumer.Address} · {version}");
            if (consumer.ProposedPublicationVersion is { } proposed)
                yield return Fact("PlanPackSuccessorRevision", proposed);
            if (consumer.RequiresReferenceUpdate)
                yield return Fact("PlanPackReferenceUpdate", T("PlanPackReferenceUpdateRequired"), false);
        }
    }

    private string ModelBinding(BootstrapPackVariantModelBinding? binding, BootstrapPackVariantResolvedModel? resolved)
    {
        if (binding is null) return T("PlanPackNoModelBinding");
        return string.Join(" · ", new[]
        {
            ResourceName(binding.ModelProfile), binding.Provider is { } provider ? ResourceName(provider) : null,
            resolved?.Model ?? binding.FixedModel ?? binding.Configuration, resolved is null ? binding.DefaultModel : null,
            resolved?.OutputFormat ?? binding.OutputFormat,
            resolved is null ? null : T(resolved.SupportsRole ? "PlanPackRoleCompatible" : "PlanPackRoleUnverified"),
            resolved is { Tools: not null } or { StructuredOutput: not null }
                ? T("PlanPackModelCapabilities", resolved.Tools ?? "—", resolved.StructuredOutput ?? "—") : null,
            resolved?.Processing == "remote" ? T("PlanPackRemoteModel") : null
        }.Where(value => value is not null));
    }

    private static string ResourceName(ResourceReference resource) => $"{resource.Namespace ?? ResourceNamespace.Default}/{resource.Name}";

    private IEnumerable<PlanFact> PackUpgradeEvidence(BootstrapApprovedPackDeployment deployment, BootstrapPackUpgradeEvidence upgrade)
    {
        yield return Fact("PlanPreviousPackArchive", $"{upgrade.PreviousArchive.Identity}@{upgrade.PreviousArchive.Version} · {upgrade.PreviousArchive.ArchiveDigest}");
        yield return Fact("PlanNextPackArchive", $"{deployment.Archive.Identity}@{deployment.Archive.Version} · {deployment.Archive.ArchiveDigest}");
        if (deployment.DeploymentUid is { } uid) yield return Fact("PlanPackDeploymentUid", uid.ToString("D"));
        foreach (var profile in upgrade.ActiveProfiles)
            yield return Fact("PlanRetainedPackProfile", $"{profile.Profile} · {profile.Uid:D}");
    }

    private IEnumerable<PlanFact> PackEvidence(BootstrapPackProfilePin pack)
    {
        var selection = pack.Selection;
        yield return Fact("PlanOrigin", T("PlanOriginPack"), false);
        yield return Fact("PlanPublication", $"{selection.Archive.Identity}@{selection.Archive.Version}");
        yield return Fact("PlanPath", selection.Path);
        yield return Fact("PlanArchiveDigest", selection.Archive.ArchiveDigest);
        if (pack.Build is { } build)
        {
            yield return Fact("PlanPublicationScope", build.Owner.Value);
            yield return Fact("PlanBuild", $"{build.ProjectUid:D}/{build.BuildUid:D}");
        }
        if (selection.Source is { } source)
        {
            yield return Fact("PlanPublicationScope", source.Selection.ScopeRef.Value);
            yield return Fact("PlanSourceVersion", $"{source.SourceUid:D} · {source.Selection.SourceVersionUid:D} · {source.Selection.Channel}");
            yield return Fact("PlanSnapshot", $"{source.Selection.SnapshotUid:D} · {source.SnapshotDigest}");
        }
    }

    private IEnumerable<PlanFact> AepEvidence(BootstrapAepCataloguePin aep)
    {
        yield return Fact("PlanInstallation", $"{aep.Installation.ExtensionId}@{aep.Installation.ExtensionVersion} · {aep.Installation.InstanceId:D}");
        yield return Fact("PlanRegistration", RevisionLabel(aep.Installation.Registration));
        yield return Fact("PlanEnrollment", RevisionLabel(aep.Installation.Enrollment));
        yield return Fact("PlanCatalogue", $"{aep.Namespace}@{aep.Version}");
        yield return Fact("PlanCatalogueDigest", aep.Digest);
    }

    private IEnumerable<PlanFact> AepStageEvidence(BootstrapProvisionalAepCataloguePin release)
    {
        var stage = release.Installation;
        yield return Fact("PlanOrigin", T("PlanOriginAep"), false);
        yield return Fact("PlanAepStage", $"{stage.ExtensionId}@{stage.ExtensionVersion} · {stage.StageId:D}");
        yield return Fact("PlanAepStageExpiry", stage.ExpiresAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture), false);
        yield return Fact("PlanPublicationScope", stage.TargetScope.Value);
        yield return Fact("PlanCatalogue", $"{release.Namespace}@{release.Version}");
        yield return Fact("PlanCatalogueDigest", release.Digest);
    }

    private static string RevisionLabel(BootstrapAepResourceRevision revision) =>
        FormattableString.Invariant($"{revision.Uid:D} · {revision.Generation} · {revision.ETag}");

    private string? ReasonLabel(string reason) => reason switch
    {
        "selected" => T("PlanReason.Selected"),
        "dependency" => T("PlanReason.Dependency"),
        "target" => T("PlanReason.Target"),
        "replacement" => T("PlanReason.Replacement"),
        _ when reason.StartsWith("profile:", StringComparison.Ordinal) => T("PlanReason.Profile", reason["profile:".Length..]),
        _ => null
    };

    private string IssueLabel(string code)
    {
        var label = Localizer[$"PlanIssue.{code}"];
        return label.ResourceNotFound ? T("PlanIssue.Unrecognized", code) : label.Value;
    }

    private string ImpactAssessment(string assessment)
    {
        var label = Localizer[$"PlanImpactAssessment.{assessment}"];
        return label.ResourceNotFound ? assessment : label.Value;
    }

    private string T(string key, params object[] arguments) => Localizer[key, arguments].Value;
    private PlanFact Fact(string key, string value, bool isCode = true) => new(T(key), value, isCode);
    private sealed record PlanFact(string Label, string Value, bool IsCode);
}
