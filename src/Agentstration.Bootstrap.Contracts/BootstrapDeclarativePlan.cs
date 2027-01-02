using System.Text.Json.Serialization;
using Agentstration.Extensions.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Bootstrap.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<BootstrapDeclarativeSelectionMode>))]
public enum BootstrapDeclarativeSelectionMode
{
    [JsonStringEnumMemberName("explicit")] Explicit,
    [JsonStringEnumMemberName("dependenciesOnly")] DependenciesOnly
}

public sealed record BootstrapProspectiveWorkspace(Guid TenantId, string Name, string? DisplayName = null);

public sealed record BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode Mode,
    int MaximumEffects, BootstrapProspectiveWorkspace? PlannedWorkspace = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AepPolicy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapUnlistRequest? Unlist { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapDeleteRequest? Delete { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapReplacementRequest? Replace { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapStoreProfilePublicationRequest? PublishStoreProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapStoreToolActivationRequest? ActivateStoreTool { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapAepToolMaterializationRequest? MaterializeAepTool { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackUpgradeRequest? PackUpgrade { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackVariantSwitchRequest? PackVariantSwitch { get; init; }
}

public sealed record BootstrapDeclarativePlanTarget(BootstrapProfileScope Scope, ResourceScopeRef? ExistingScope,
    BootstrapProspectiveWorkspace? PlannedWorkspace);

[JsonConverter(typeof(JsonStringEnumConverter<BootstrapDeclarativeActionKind>))]
public enum BootstrapDeclarativeActionKind
{
    [JsonStringEnumMemberName("create")] Create,
    [JsonStringEnumMemberName("update")] Update,
    [JsonStringEnumMemberName("retain")] Retain,
    [JsonStringEnumMemberName("createWorkspace")] CreateWorkspace,
    [JsonStringEnumMemberName("discover")] Discover,
    [JsonStringEnumMemberName("enroll")] Enroll,
    [JsonStringEnumMemberName("unlist")] Unlist,
    [JsonStringEnumMemberName("delete")] Delete
}

public sealed record BootstrapDeclarativePlanAction(string Id, BootstrapDeclarativeActionKind Kind,
    ResourceAddress? Resource, ResourceScopeRef? Owner, BootstrapCompositionRootEvidence? Manifest,
    BootstrapCompositionDependencyRevision? ExpectedRevision, ResourceGovernance? ExpectedGovernance,
    IReadOnlyList<string> DependsOn, IReadOnlyList<string> Reasons, bool Deferred = false)
{
    public BootstrapSymbolicPublication? UnboundPublication { get; init; }
    public BootstrapPackProfilePin? ExpectedPack { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScopedResourceAddress? RetainedPackVariantModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BootstrapProvisionalAepCataloguePin>? ProvisionalCatalogues { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BootstrapPackConsumer>? PackConsumers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapUnlistApproval? Unlist { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapDeleteApproval? Delete { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapStoreProfilePublicationApproval? StoreProfilePublication { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapSchemaPublicationApproval? SchemaPublication { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapSchemaMigrationApproval? SchemaMigration { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapStoreToolActivationApproval? StoreToolActivation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapAepToolMaterializationApproval? AepToolMaterialization { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackVariantAction? PackVariant { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapRetainedProjectionFlow? RetainedProjectionFlow { get; init; }
}

public sealed record BootstrapUnlistRequest(ResourceLifecycleTarget Target);

public sealed record BootstrapDeleteRequest(ResourceLifecycleTarget Target)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackDeleteSelection? PackDeployment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BootstrapPackDeleteTarget>? AdditionalPackTargets { get; init; }
}

public sealed record BootstrapPackDeleteSelection(PackIdentity Identity, Guid DeploymentUid, Guid ProfileDeploymentUid);

public sealed record BootstrapPackDeleteTarget(ResourceLifecycleTarget Target, Guid ProfileDeploymentUid);

/// <summary>Exact family deletion supported by a specific native impact boundary.</summary>
public sealed record BootstrapDeleteApproval(ResourceLifecycleTarget Target, string ImpactBasis, BootstrapUnlistImpact ObservedGraph)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackDeleteEvidence? PackDeployment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackDefinitionRemovalImpact? NativeImpact { get; init; }
}

public sealed record BootstrapPackDeleteEvidence(BootstrapPackDeleteSelection Selection, Guid ActiveApplicationUid, string DeploymentETag);

public sealed record BootstrapStoreProfilePublicationRequest(ScopedResourceAddress Definition, Guid DefinitionUid, string Version);

public sealed record BootstrapStoreProfilePublicationApproval(ScopedResourceAddress Definition,
    BootstrapCompositionDependencyRevision Draft, string Version, string Digest);

public sealed record BootstrapStoreToolActivationRequest(ScopedResourceAddress Profile, Guid ProfileUid,
    string ProfileDigest, string Operation, string? OperationProfile = null, string? OperationProfileVersion = null);

public sealed record BootstrapStoreToolActivationApproval(BootstrapStoreToolActivationRequest Request,
    ScopedResourceAddress Installation, Guid InstallationUid, long InstallationGeneration,
    BootstrapCompositionDependencyRevision Provider, string MappingDigest);

public sealed record BootstrapAepToolMaterializationRequest(BootstrapAepInstallationPin Installation, string ContributionId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnableOnCreate { get; init; }
}

public sealed record BootstrapAepToolMaterializationApproval(BootstrapAepToolMaterializationRequest Request,
    ScopedResourceAddress Registration, ScopedResourceAddress Provider, ScopedResourceAddress Tool, string MappingDigest, string DescriptorDigest);

public sealed record BootstrapReplacementRequest(ResourceLifecycleTarget Predecessor)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapCatalogUnitPin? AepPredecessor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SuccessorPublicationVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapSchemaMigrationRequest? SchemaMigration { get; init; }
}

public sealed record BootstrapSchemaPublicationApproval(string DraftActionId, ScopedResourceAddress Draft, string Version);

public sealed record BootstrapSchemaMigrationRequest(ResourceLifecycleTarget PreviousPublication, ResourceLifecycleTarget Consumer)
{
    /// <summary>Requests a separate journaled Data Source update when the proposed output Schema is compatible.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyRebind { get; init; }
}

public sealed record BootstrapSchemaMigrationApproval(BootstrapSchemaMigrationRequest Selection,
    BootstrapCompositionDependencyRevision PreviousPublication, long PreviousSchemaGeneration, string DefinitionHash,
    string BeforeImpactDigest, string ExpectedAfterImpactDigest, string BindingDigest);

[JsonConverter(typeof(JsonStringEnumConverter<BootstrapSchemaMigrationStatus>))]
public enum BootstrapSchemaMigrationStatus
{
    [JsonStringEnumMemberName("unverified")] Unverified,
    [JsonStringEnumMemberName("compatible")] Compatible,
    [JsonStringEnumMemberName("incompatible")] Incompatible
}

/// <summary>Read-only compatibility of one exact Data Source dataset output Schema reference.</summary>
public sealed record BootstrapSchemaMigrationPreview(BootstrapSchemaMigrationRequest Selection, BootstrapSchemaMigrationStatus Status,
    ScopedResourceAddress SuccessorPublication, string SuccessorVersion, string SuccessorDefinitionHash,
    BootstrapCompositionDependencyRevision? PreviousRevision, string? PreviousDefinitionHash, BootstrapCompositionDependencyRevision? ConsumerRevision,
    IReadOnlyList<BootstrapUnlistImpactPath> PinnedPublications);

public sealed record BootstrapUnlistImpactPath(IReadOnlyList<string> Nodes, string Assessment);

public sealed record BootstrapUnlistImpact(string Root, string Digest, IReadOnlyList<BootstrapUnlistImpactPath> Paths,
    bool Truncated, bool HasCycles, bool GloballyComplete, IReadOnlyList<string> Limitations);

public sealed record BootstrapUnlistApproval(ResourceLifecycleTarget Target, string? ExpectedLifecycleETag,
    string ExpectedUnlistedStateDigest, BootstrapUnlistImpact Impact)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapCatalogUnitPin? AepPredecessor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SuccessorActionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SuccessorPublicationActionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapSchemaMigrationPreview? SchemaMigration { get; init; }
}

public sealed record BootstrapPackConsumer(PackIdentity Identity, string Profile);

public sealed record BootstrapPackUpgradeRequest(Guid DeploymentUid, PackArchivePin PreviousArchive);

public sealed record BootstrapPackVariantSwitchRequest(Guid DeploymentUid, Guid ActiveApplicationUid, PackArchivePin Archive);

public enum BootstrapPackVariantEffectKind { RetainProvider, CreateModel, PublishAgent, QualifyWorkflow, ActivateWorkflow, RebindProjection }

public sealed record BootstrapPackVariantAction(BootstrapPackVariantEffectKind Kind, ScopedResourceAddress Declaration,
    BootstrapPackVariantNativeRevision? SourcePublication = null, string? SuccessorVersion = null,
    BootstrapPackVariantResolvedModel? Model = null, string? DefinitionDigest = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackProjectionProducerSwitch? StoreProducer { get; init; }
}

public sealed record BootstrapPackProjectionProducerSwitch(ScopedResourceAddress Declaration,
    BootstrapPackVariantNativeRevision Ledger, BootstrapPackVariantNativeRevision Current, Guid BindingUid, string ManifestFingerprint);

public sealed record BootstrapRetainedProjectionFlow(Guid ApplicationUid, string ActionKey, string SourceVersion,
    BootstrapPackVariantNativeRevision Projection, BootstrapPackVariantNativeRevision Flow, string DefinitionHash);

public sealed record BootstrapPackUpgradeEvidence(PackArchivePin PreviousArchive, Guid ActiveApplicationUid,
    IReadOnlyList<PackProfileDeployment> ActiveProfiles)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RetainedPartialApplicationUid { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BootstrapPackDerivedUpgradeEvidence>? RetainedDerivedEffects { get; init; }
}

public sealed record BootstrapPackDerivedUpgradeEvidence(string ActionId,
    IReadOnlyList<BootstrapDerivedNativeRevision> Outputs, IReadOnlyList<BootstrapDerivedNativeRevision> DiscoveryHistory);

public sealed record BootstrapPackVariantModelBinding(ResourceReference ModelProfile, ResourceReference? Provider,
    string? Configuration, string? FixedModel, string? DefaultModel, string? OutputFormat);

public sealed record BootstrapPackVariantModelChange(string Profile, BootstrapModelRole Role,
    BootstrapPackVariantModelBinding? Active, BootstrapPackVariantModelBinding? Requested)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackVariantResolvedModel? ActiveModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackVariantResolvedModel? RequestedModel { get; init; }
}

public sealed record BootstrapPackVariantNativeRevision(ScopedResourceAddress Address, BootstrapCompositionDependencyRevision Revision);

public sealed record BootstrapPackVariantResolvedModel(string Model, string? OutputFormat, string Status, string Processing,
    string? Tools, string? StructuredOutput, bool SupportsRole, string? Contribution, bool? LoopbackExtension,
    BootstrapPackVariantNativeRevision? ProfileRevision, BootstrapPackVariantNativeRevision? ProviderRevision,
    BootstrapPackVariantNativeRevision? ModelRevision, BootstrapPackVariantNativeRevision? ExtensionRevision);

public sealed record BootstrapPackVariantConsumerRevision(ScopedResourceAddress Address, BootstrapCompositionDependencyRevision Current,
    BootstrapPackVariantNativeRevision? Publication, IReadOnlyList<ScopedResourceAddress> Dependencies)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProposedPublicationVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresReferenceUpdate { get; init; }
}

public sealed record BootstrapPackVariantComparison(Guid ActiveApplicationUid, string? ActiveVariant, string? RequestedVariant)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BootstrapPackVariantModelChange>? ModelChanges { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BootstrapPackVariantConsumerRevision>? AffectedConsumers { get; init; }
}

public sealed record BootstrapApprovedPackDeployment(PackArchivePin Archive, string? Variant, IReadOnlyList<string> Profiles,
    Guid? DeploymentUid, string? ETag)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackUpgradeEvidence? Upgrade { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackVariantComparison? VariantComparison { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackDeploymentVariantTransition? VariantTransition { get; init; }
}

public sealed record BootstrapSymbolicPublication(string ContentDigest, BootstrapCatalogUnitPin? Pin,
    SourceCatalogProvenance? Source, string? BindingDigest, ResourceManifestManagementIntent? ManagementIntent = null,
    BootstrapPackProfilePin? Pack = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConfigurationDigest { get; init; }
}

public sealed record BootstrapDeclarativePlanIssue(string Code, string? ActionId = null, bool BlocksApproval = true);

public sealed record BootstrapAepConnectionPrerequisite(ScopedResourceAddress Address, BootstrapCompositionDependencyRevision Revision);

public sealed record BootstrapAutomaticAepApproval(string PlanFingerprint, DateTimeOffset ExpiresAt,
    IReadOnlyList<ExtensionDeclarativePolicyDecision> Decisions, IReadOnlyList<BootstrapAepConnectionPrerequisite> ConnectionPrerequisites);

public sealed record BootstrapExplicitAepApproval(string PlanFingerprint, IReadOnlyList<ExtensionDeclarativePolicyDecision> Decisions);

public sealed record BootstrapDeclarativePlan(string Format, string Fingerprint, Guid ActorPrincipalId,
    BootstrapDeclarativeSelectionMode Mode, BootstrapDeclarativePlanTarget Target, string? Variant, int MaximumEffects,
    IReadOnlyList<BootstrapProfileRevisionEvidence> Profiles, IReadOnlyList<BootstrapDeclarativePlanAction> Actions,
    IReadOnlyList<BootstrapDeclarativePlanIssue> Issues, string? NativeEvidenceDigest = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BootstrapApprovedPackDeployment>? PackDeployments { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapAutomaticAepApproval? AutomaticAep { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapExplicitAepApproval? ExplicitAep { get; init; }
    public bool CanApprove => Issues.All(issue => !issue.BlocksApproval);
}
