using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Aep.Client;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Models;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Agentstration.Web.Hosting;

public sealed class DeclarativeBootstrapException(string message, Exception? innerException = null)
    : BootstrapRequestException(message, innerException);

public sealed partial class DeclarativeBootstrapService(
    IConfiguration configuration,
    BootstrapProfileCatalog catalog,
    IEnumerable<IBootstrapResourceHandler> resourceHandlers,
    ILogger<DeclarativeBootstrapService> logger,
    SourceBootstrapProfileLoader? sourceProfiles = null,
    IBootstrapExtensionReferenceResolver? extensionReferences = null,
    BootstrapStartupState? startup = null,
    BootstrapResourcePreparation? resourcePreparation = null,
    TimeProvider? timeProvider = null,
    BootstrapVersionHistory? versionHistory = null,
    IResourceGovernanceContext? governance = null,
    BootstrapCompositionLoader? compositions = null,
    ModelProfileManagementService? modelProfiles = null,
    BootstrapAepManagedTypes? managedTypes = null)
{
    private readonly BootstrapExtensionReferencePreparation extensionPreparation = new(extensionReferences);
    internal const string ProfileRevisionChanged = "bootstrap_profile_revision_changed";
    private const string ConfigurationSection = "Agentstration:Bootstrap";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IReadOnlyDictionary<string, IBootstrapResourceHandler> handlers = resourceHandlers
        .ToDictionary(handler => handler.Kind, StringComparer.Ordinal);

    public async Task<int> ApplyAsync(CancellationToken cancellationToken)
    {
        var options = configuration.GetSection(ConfigurationSection).Get<DeclarativeBootstrapOptions>() ?? new();
        if (!options.InitialBootstrapEnabled || options.InitialProfiles.Count == 0) return 0;
        return await ApplyProfilesAsync(options.InitialProfiles, cancellationToken);
    }

    public async Task<int> ApplyProfilesAsync(IReadOnlyList<string> profiles, CancellationToken cancellationToken)
    {
        if (profiles.Count == 0) return 0;
        var execution = await ExecuteAsync(new(profiles), cancellationToken);
        if (execution.Error is not null) throw new DeclarativeBootstrapException(execution.Error);
        return execution.Resources.Count;
    }

    internal Task ValidateVersionsAsync(IReadOnlyList<LoadedBootstrapProfile> profiles, CancellationToken token)
    {
        RequireInlineProfiles(profiles);
        RequireApprovedPackSelection(profiles);
        RequireDeclarativeProfilePlan(profiles);
        return versionHistory?.ValidateAsync(profiles, null, token) ?? Task.CompletedTask;
    }

    internal Task<BootstrapProfileSummary> ReadPackProfileAsync(BootstrapPinnedProfile selection, CancellationToken cancellationToken) =>
        (compositions ?? throw new DeclarativeBootstrapException("Versioned Bootstrap compositions are not configured."))
            .ReadPackProfileAsync(selection, cancellationToken);

    public Task<BootstrapCompositionPreview> PreviewAsync(BootstrapProfileSelection selection, CancellationToken cancellationToken,
        Guid? actorPrincipalId = null) =>
        PreviewPhaseAsync(selection, BootstrapStartupPhase.All, cancellationToken, actorPrincipalId: actorPrincipalId);

    internal Task<BootstrapCompositionPreview> PreviewUpgradeAsync(BootstrapProfileSelection selection,
        IReadOnlyDictionary<ScopedResourceAddress, BootstrapRetainedProjectionFlow>? projectionFlows,
        Guid actor, CancellationToken cancellationToken) => PreviewPhaseAsync(selection, BootstrapStartupPhase.All, cancellationToken,
            actorPrincipalId: actor, projectionFlows: projectionFlows);

    internal Task<BootstrapProfileSummary> ReadAepProfileSummaryAsync(BootstrapAepProfilePreviewRequest request, ResourceScopeRef target,
        CancellationToken cancellationToken) =>
        (compositions ?? throw new DeclarativeBootstrapException("bootstrap_aep_profile_selection_unavailable"))
            .ReadAepProfileSummaryAsync(request, target, cancellationToken);

    internal async Task<IReadOnlyList<AppliedBootstrapVersion>> RegisterCompositionAsync(
        BootstrapProfileSelection selection, CancellationToken cancellationToken)
    {
        ValidateVersionedSelection(selection);
        if (selection.Composition is not { Profiles.Count: > 0, UnitRoots.Count: 0 } composition
            || selection.Variant is not null || composition.Profiles.Any(profile => profile?.Variant is not null)
            || composition.Selections is { Count: > 0 } || selection.Bindings is { Count: > 0 } || selection.Inputs is { Count: > 0 })
            throw new DeclarativeBootstrapException("Version registration requires exact profiles and their immutable unit declarations.");
        if (compositions is null || versionHistory is null)
            throw new DeclarativeBootstrapException("Bootstrap profile version registration is not configured.");
        await using var loaded = await compositions.LoadAsync(composition, selection.Target, cancellationToken, prepareResources: false);
        await versionHistory.ValidateAsync(loaded.Profiles, null, cancellationToken);
        return await versionHistory.RegisterAsync(loaded.Profiles, null, cancellationToken);
    }

    private async Task<BootstrapCompositionPreview> PreviewPhaseAsync(
        BootstrapProfileSelection selection, BootstrapStartupPhase phase, CancellationToken cancellationToken,
        IReadOnlyList<string>? startupPaths = null, Guid? actorPrincipalId = null, string? startupTargetLevel = null,
        IReadOnlyDictionary<ScopedResourceAddress, BootstrapRetainedProjectionFlow>? projectionFlows = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        BootstrapInputSelectionValidation.Validate(selection.Inputs);
        if (selection.Bindings?.Any(binding => binding.TargetProfile is not null) == true)
            throw new DeclarativeBootstrapException("Profile-relative bindings require a Bootstrap plan.");
        if (selection.Composition is not null)
            ValidateVersionedSelection(selection);
        else if (selection.Source is null && selection.Profiles.Count == 0)
            throw new DeclarativeBootstrapException("At least one bootstrap profile must be selected.");
        if (selection.Source is not null && selection.Profiles.Count != 0)
            throw new DeclarativeBootstrapException("Local and Source Bootstrap profiles cannot be composed in one application.");
        await using var loadedSelection = await LoadAsync(selection, cancellationToken, phase, startupPaths);
        var profiles = loadedSelection.Profiles;
        RequireApprovedPackSelection(profiles);
        if (selection.Composition is null) RequireDeclarativeProfilePlan(profiles);
        if (versionHistory is not null)
            await versionHistory.ValidateAsync(profiles.Where(profile => !profile.UnitOnly).ToArray(),
                loadedSelection.SourceProvenance, cancellationToken);
        var scope = loadedSelection.CompositionScope ?? profiles[0].Summary.Scope;
        var incompatible = profiles.FirstOrDefault(profile => profile.Summary.Scope != scope);
        if (incompatible is not null)
            throw new DeclarativeBootstrapException(
                $"Bootstrap profile '{incompatible.Summary.Name}' has scope '{incompatible.Summary.Scope}' and cannot be composed with scope '{scope}'.");
        ValidateTarget(scope, selection.Target);
        if (phase == BootstrapStartupPhase.All)
            BootstrapVariantSelection.ValidateRoleTargets(profiles, scope, selection.Target);
        var fingerprints = new List<string>();
        if (loadedSelection.Composition is { } compositionEvidence)
            fingerprints.Add(compositionEvidence.Digest);
        var bindings = await ResolveBindingsAsync(profiles, selection, fingerprints, cancellationToken, phase != BootstrapStartupPhase.All);

        var planning = new BootstrapPlanningContext();
        var inputs = new List<BootstrapConfigurationInput>();
        var resources = new List<BootstrapResourcePreview>();
        var retainedTargets = new HashSet<ScopedResourceAddress>();
        var orderedProfiles = selection.DeclarativePlanOptions is null ? profiles : OrderPlanProfiles(loadedSelection, scope,
            BootstrapExtensionReferencePreparation.ConsumerScope(new("@composition", string.Empty, scope, selection.Target)));
        foreach (var profile in orderedProfiles)
        {
            var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath, profile.Summary.Scope, selection.Target)
            { Inputs = selection.Inputs ?? [], ActorPrincipalId = actorPrincipalId };
            foreach (var source in profile.Resources)
            {
                BootstrapResourceDocument resource;
                var exactTarget = PlanAddress(selection, operation, source.Resource);
                try
                {
                    resource = ResolveResource(source, profile, bindings);
                    resource = await extensionPreparation.ResolveDocumentAsync(resource,
                        handlers.TryGetValue(resource.Kind, out var owner) ? owner.ExtensionReferencePaths : [],
                        BootstrapExtensionReferencePreparation.ConsumerScope(operation), fingerprints, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    resources.Add(new(profile.Summary.Name, source.Location, source.Resource.Kind, source.Resource.Metadata.Name,
                        BootstrapResourceDisposition.Invalid, exception.Message)
                    { ExactTarget = exactTarget });
                    continue;
                }
                if (!handlers.TryGetValue(resource.Kind, out var handler))
                {
                    resources.Add(new(profile.Summary.Name, source.Location, resource.Kind, resource.Metadata.Name,
                        BootstrapResourceDisposition.Invalid, $"Unknown bootstrap resource kind '{resource.Kind}'.")
                    { ExactTarget = exactTarget });
                    continue;
                }
                if (!handler.SupportsProfileScope(profile.Summary.Scope))
                {
                    resources.Add(new(profile.Summary.Name, source.Location, resource.Kind, resource.Metadata.Name,
                        BootstrapResourceDisposition.Invalid, $"Resource scope '{handler.Scope}' does not match profile scope '{profile.Summary.Scope}'.")
                    { ExactTarget = exactTarget });
                    continue;
                }
                try
                {
                    var original = resource;
                    var deferred = HasDeferredGraphDependency(loadedSelection, exactTarget, retainedTargets,
                        allowRetainedOutputs: selection.DeclarativePlanOptions?.PackUpgrade is not null);
                    if (deferred && selection.DeclarativePlanOptions?.PackUpgrade is not null
                        && handler is StoreProfileBootstrapResourceHandler && exactTarget is { } draft
                        && StoreProfileBootstrapResourceHandler.CanValidateDraftWithPlannedStorage(resource, draft, planning))
                        deferred = false;
                    if (!deferred && resourcePreparation is not null)
                        (resource, deferred) = await resourcePreparation.PrepareAsync(resource, operation, planning, false, inputs, fingerprints, cancellationToken);
                    var retainedFlow = exactTarget is { } scoped && profile.CompositionRevision?.Pack is { } supplier
                        && supplier.Selection.Archive.Identity == selection.DeclarativePlanOptions?.PackUpgrade?.PreviousArchive.Identity
                        ? projectionFlows?.GetValueOrDefault(scoped) : null;
                    var plan = deferred ? new BootstrapResourcePlanResult(BootstrapResourceDisposition.Create, BootstrapResourcePreparation.PendingDependencies(resource))
                        : handler is ProjectionBootstrapResourceHandler projection && retainedFlow is not null
                            ? await projection.PlanRetainedVariantAsync(resource, operation, planning, retainedFlow, cancellationToken)
                            : await handler.PlanAsync(resource, operation, planning, cancellationToken);
                    if (!deferred)
                        await BootstrapVariantSelection.ValidateCapabilitiesAsync(profiles, resource,
                            BootstrapExtensionReferencePreparation.ConsumerScope(operation), modelProfiles, cancellationToken);
                    planning.Register(original.Kind, original.Metadata.Name, original.Metadata.Namespace.Value, original);
                    resources.Add(new(profile.Summary.Name, source.Location, resource.Kind, resource.Metadata.Name,
                        plan.Disposition, deferred ? "bootstrap_validation_after_dependencies" : null, Details: plan.Details)
                    { ExactTarget = exactTarget, ValidationDeferred = deferred || resource.Kind == "ConnectedServiceOperationDiscovery" && plan.Disposition == BootstrapResourceDisposition.Create });
                    if (plan.Disposition == BootstrapResourceDisposition.Skip && exactTarget is { } retained)
                        retainedTargets.Add(retained);
                }
                catch (AepProtocolException exception) when (startupTargetLevel is not null && exception.Code == "aep_discovery_timeout")
                {
                    var id = BootstrapStartupState.ResourceId(startupTargetLevel, profile.Summary.Name, source.Location);
                    startup?.ObserveOperation(id, "resource_validation", "failed");
                    startup?.FinishResource(id, "failed", BootstrapFailureDiagnostics.Describe(exception));
                    startup?.ObserveResource(resource.Kind, resource.Metadata.Name, "failed");
                    throw;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    resources.Add(new(profile.Summary.Name, source.Location, resource.Kind, resource.Metadata.Name,
                        BootstrapResourceDisposition.Invalid, exception.Message)
                    { ExactTarget = exactTarget });
                }
            }
        }

        if (selection.Inputs is { } selections && (selections.Count > 128
            || selections.GroupBy(input => (input.Profile, input.Configuration)).Any(group => group.Count() > 1)
            || selections.Any(input => !inputs.Any(declaration => declaration.Profile == input.Profile && declaration.Configuration == input.Configuration))))
            throw new DeclarativeBootstrapException("bootstrap_input_selection_invalid");
        return new(
            profiles.Where(profile => !profile.UnitOnly).Select(profile => profile.Summary).ToArray(),
            scope,
            selection.Target,
            bindings,
            ComputeDigest(profiles, scope, selection.Target, bindings, loadedSelection.SourceProvenance, fingerprints),
            resources,
            loadedSelection.SourceProvenance)
        {
            Inputs = inputs.Distinct().ToArray(),
            Composition = loadedSelection.Composition,
            ActiveVariant = BootstrapVariantSelection.Active(profiles),
            NativePlanEvidenceDigest = selection.DeclarativePlanOptions is null ? null : Agentstration.ResourceManagement.ResourceManifestCatalogReader.CanonicalDigest(
                JsonSerializer.SerializeToElement(fingerprints.Skip(1).Order(StringComparer.Ordinal).ToArray(), JsonOptions))
        };
    }

    public Task<BootstrapExecutionResult> ExecuteAsync(
        BootstrapProfileSelection selection, CancellationToken cancellationToken,
        string? expectedDigest = null,
        Func<BootstrapExecutionProgress, CancellationToken, Task>? reportProgress = null,
        bool waitForDependencies = false, Guid? actorPrincipalId = null, Guid? correlationId = null,
        Func<bool>? cancellationRequested = null) =>
        ExecutePhaseAsync(selection, BootstrapStartupPhase.All, cancellationToken,
            expectedDigest: expectedDigest, reportProgress: reportProgress, waitForDependencies: waitForDependencies, actorPrincipalId: actorPrincipalId,
            correlationId: correlationId, cancellationRequested: cancellationRequested);

    internal async Task<BootstrapExecutionResult> ExecutePhaseAsync(
        BootstrapProfileSelection selection, BootstrapStartupPhase phase, CancellationToken cancellationToken,
        IReadOnlyList<string>? expectedProfileDigests = null,
        string? expectedDigest = null,
        Func<BootstrapExecutionProgress, CancellationToken, Task>? reportProgress = null,
        string? startupTargetLevel = null, bool waitForDependencies = false, Guid? actorPrincipalId = null,
        IReadOnlyList<string>? startupPaths = null,
        Guid? applicationId = null, Guid? correlationId = null, Func<bool>? cancellationRequested = null)
    {
        var preview = await PreviewPhaseAsync(selection, phase, cancellationToken, startupPaths, actorPrincipalId, startupTargetLevel);
        if (selection.Composition is not null)
            return new(preview, [], "Versioned Bootstrap compositions are available for preview and version registration.");
        if (expectedProfileDigests is not null && !preview.Profiles.Select(profile => profile.Digest)
            .SequenceEqual(expectedProfileDigests, StringComparer.Ordinal))
            return new(preview, [], "The Bootstrap catalog changed after structural preparation.");
        if (expectedDigest is not null && !string.Equals(preview.Digest, expectedDigest, StringComparison.Ordinal))
            return new(preview, [], "The bootstrap catalog or target changed after preview. Preview the application again.");
        var invalid = preview.Resources.FirstOrDefault(resource => resource.Disposition == BootstrapResourceDisposition.Invalid);
        if (invalid is null && !preview.CanApply) return new(preview, [], "bootstrap_configuration_required");
        if (actorPrincipalId is null && preview.Resources.FirstOrDefault(resource => resource.Kind == "ConnectedServiceOperationDiscovery") is { } discovery)
        {
            if (startupTargetLevel is not null)
            {
                var id = BootstrapStartupState.ResourceId(startupTargetLevel, discovery.Profile, discovery.Location);
                startup?.ObserveOperation(id, "resource_validation", "failed");
                startup?.FinishResource(id, "failed");
                startup?.ObserveResource(discovery.Kind, discovery.Name, "failed");
            }
            return new(preview, [], "bootstrap_discovery_actor_required");
        }
        if (invalid is not null)
        {
            if (startupTargetLevel is not null)
            {
                var id = BootstrapStartupState.ResourceId(startupTargetLevel, invalid.Profile, invalid.Location);
                startup?.ObserveOperation(id, "resource_validation", "failed");
                startup?.FinishResource(id, "failed");
            }
            return new(preview, [], $"Bootstrap resource '{invalid.Kind}/{invalid.Name}' from '{invalid.Location}' is invalid: {invalid.Message}");
        }

        await using var loadedSelection = await LoadAsync(selection, cancellationToken, phase, startupPaths);
        var loaded = loadedSelection.Profiles;
        RequireApprovedPackSelection(loaded);
        var fingerprints = new List<string>();
        var bindings = await ResolveBindingsAsync(loaded, selection, fingerprints, cancellationToken, phase != BootstrapStartupPhase.All);
        var prepared = new Dictionary<string, BootstrapResourceDocument>(StringComparer.Ordinal);
        var preparationPlanning = new BootstrapPlanningContext();
        foreach (var profile in loaded)
        {
            var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath, profile.Summary.Scope, selection.Target)
            { Inputs = selection.Inputs ?? [] };
            foreach (var source in profile.Resources)
            {
                var resource = ResolveResource(source, profile, bindings);
                var resolved = await extensionPreparation.ResolveDocumentAsync(resource,
                    handlers[resource.Kind].ExtensionReferencePaths,
                    BootstrapExtensionReferencePreparation.ConsumerScope(operation), fingerprints, cancellationToken);
                prepared.Add(source.Location, resolved);
                if (resourcePreparation is not null)
                    _ = await resourcePreparation.PrepareAsync(resolved, operation, preparationPlanning, false, [], fingerprints, cancellationToken);
                preparationPlanning.Register(resolved.Kind, resolved.Metadata.Name, resolved.Metadata.Namespace.Value, resolved);
            }
        }
        var executionDigest = ComputeDigest(loaded, preview.Scope, selection.Target, bindings, loadedSelection.SourceProvenance, fingerprints);
        if (!string.Equals(executionDigest, preview.Digest, StringComparison.Ordinal))
            return new(preview, [], "The bootstrap catalog changed while the application was being prepared. Preview the application again.");
        var scope = BootstrapExtensionReferencePreparation.ConsumerScope(new(
            loaded[0].Summary.Name, loaded[0].DirectoryPath, preview.Scope, preview.Target));
        var journalId = applicationId ?? Guid.NewGuid();
        IReadOnlyList<AppliedBootstrapVersion> versions = versionHistory is null ? [] : await versionHistory.RegisterAsync(loaded, loadedSelection.SourceProvenance, cancellationToken);
        if (versionHistory is not null)
            await versionHistory.BeginAsync(journalId, correlationId ?? journalId, scope,
                startupTargetLevel is null ? BootstrapApplicationSource.Manual : BootstrapApplicationSource.Startup,
                versions, bindings, cancellationToken);

        Task RecordAsync(IReadOnlyList<BootstrapAppliedResource> results, BootstrapApplicationStatus? status) =>
            versionHistory?.RecordAsync(scope, journalId, results, status, CancellationToken.None) ?? Task.CompletedTask;

        var resources = new List<BootstrapAppliedResource>();
        var executionPlanning = new BootstrapPlanningContext();
        try
        {
            foreach (var (profile, index) in loaded.Select((profile, index) => (profile, index)))
            {
                var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath, profile.Summary.Scope, selection.Target, WaitForDependencies: phase == BootstrapStartupPhase.Resources || waitForDependencies)
                { Inputs = selection.Inputs ?? [], ActorPrincipalId = actorPrincipalId };
                foreach (var source in profile.Resources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var resource = source.Resource;
                    if (reportProgress is not null)
                        await reportProgress(new(preview, resources.ToArray(),
                            new(profile.Summary.Name, source.Location, resource.Kind, resource.Metadata.Name, BootstrapResourceDisposition.Create)), cancellationToken);
                    string? error = null;
                    string? observationId = null;
                    BootstrapAppliedResource? outcome = null;
                    var version = versions.Count == 0 ? null : versions[index];
                    var created = new List<BootstrapAppliedResource>();
                    BootstrapAppliedResource Row(BootstrapResourceDisposition disposition, string? message = null) =>
                        new(profile.Summary.Name, source.Location, resource.Kind, resource.Metadata.Name, disposition, message)
                        { ProfileId = version?.ProfileId, Version = version?.Version, OwnerScope = scope, Namespace = resource.Metadata.Namespace };
                    try
                    {
                        resource = prepared[source.Location];
                        if (startupTargetLevel is not null)
                            observationId = startup?.StartResource(startupTargetLevel, profile.Summary.Name, source.Location,
                                resource.Kind, resource.Metadata.Name, resource.Metadata.Namespace.Value);
                        var resourceOperation = observationId is { } id
                            ? operation with { ObserveOperation = (code, state) => startup!.ObserveOperation(id, code, state), StartupResourceId = id, StartupProfileDigest = profile.Summary.Digest }
                            : operation;
                        var stageStartedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
                        string? currentStage = null;
                        string? currentRun = null;
                        resourceOperation = resourceOperation with
                        {
                            ReportStage = async (stage, run, token) =>
                            {
                                if (stage != currentStage) stageStartedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
                                currentStage = stage;
                                currentRun = run ?? currentRun;
                                resourceOperation.ObserveOperation?.Invoke(stage, "running");
                                if (observationId is { } startupId && resource.Kind == "ConnectedServiceOperationDiscovery")
                                    startup?.ObserveDiscovery(startupId, stage, currentRun, stageStartedAt,
                                        DataSourceProfileBootstrapResourceHandler.TargetScope(resourceOperation).Value);
                                if (reportProgress is not null)
                                    await reportProgress(new(preview, resources.ToArray(), new(profile.Summary.Name, source.Location,
                                        resource.Kind, resource.Metadata.Name, BootstrapResourceDisposition.Create))
                                    { Operation = new(stage, stageStartedAt, currentRun) }, token);
                            }
                        };
                        var declared = resource;
                        if (resourcePreparation is not null)
                            (resource, _) = await resourcePreparation.PrepareAsync(resource, resourceOperation, executionPlanning, true, [], [], cancellationToken);
                        await BootstrapVariantSelection.ValidateCapabilitiesAsync(loaded, resource,
                            BootstrapExtensionReferencePreparation.ConsumerScope(resourceOperation), modelProfiles, cancellationToken);
                        if (phase == BootstrapStartupPhase.Resources) startup?.ObserveResource(resource.Kind, resource.Metadata.Name);
                        using var attribution = version is null ? null : governance?.PushBootstrap(
                            new(version.ProfileId, profile.Summary.Name, version.Version, journalId, scope, source.Location),
                            (kind, ns, name, _) => kind == resource.Kind && ns == resource.Metadata.Namespace && name == resource.Metadata.Name,
                            (owner, ns, kind, name, uid) => created.Add(Row(BootstrapResourceDisposition.Create) with
                            {
                                Kind = kind,
                                Name = name,
                                OwnerScope = owner,
                                Namespace = ns,
                                ResourceUid = uid
                            }));
                        var result = await handlers[resource.Kind].ApplyAsync(resource, resourceOperation, cancellationToken);
                        executionPlanning.Register(declared.Kind, declared.Metadata.Name, declared.Metadata.Namespace.Value, declared);
                        if (observationId is not null) startup?.FinishResource(observationId, result switch
                        {
                            BootstrapResourceApplyResult.Created => "created",
                            BootstrapResourceApplyResult.Skipped => "skipped",
                            _ => "conflict"
                        });
                        if (phase == BootstrapStartupPhase.Resources)
                            startup?.ObserveResource(resource.Kind, resource.Metadata.Name, result switch
                            {
                                BootstrapResourceApplyResult.Created => "created",
                                BootstrapResourceApplyResult.Skipped => "skipped",
                                _ => "conflict"
                            });
                        var disposition = result switch
                        {
                            BootstrapResourceApplyResult.Created => BootstrapResourceDisposition.Create,
                            BootstrapResourceApplyResult.Skipped => BootstrapResourceDisposition.Skip,
                            BootstrapResourceApplyResult.Conflict => BootstrapResourceDisposition.Conflict,
                            _ => throw new InvalidOperationException($"Unsupported bootstrap result '{result}'.")
                        };
                        var actual = created.FirstOrDefault(row => row.Kind == resource.Kind && row.Name == resource.Metadata.Name
                            && row.Namespace == resource.Metadata.Namespace);
                        var manifestOutcome = Row(disposition);
                        outcome = actual ?? manifestOutcome;
                        resources.Add(manifestOutcome);
                        if (actual is not null) created.Remove(actual);
                        LogResult(result, resource, source.Location);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        var diagnostic = Agentstration.Infrastructure.Bootstrap.BootstrapFailureDiagnostics.Describe(exception);
                        if (observationId is not null) startup?.FinishResource(observationId, "failed", diagnostic);
                        if (phase == BootstrapStartupPhase.Resources) startup?.ObserveResource(resource.Kind, resource.Metadata.Name, "failed");
                        logger.LogWarning("Bootstrap resource {ResourceKind}/{ResourceName} at {Location} failed ({ExceptionType}, {ReasonCode}, diagnostic {DiagnosticId}).",
                            resource.Kind, resource.Metadata.Name, source.Location, exception.GetType().Name, diagnostic.Code, diagnostic.DiagnosticId);
                        var message = "bootstrap_resource_failed";
                        outcome = Row(BootstrapResourceDisposition.Failed, message) with { Failure = diagnostic };
                        resources.Add(outcome);
                        error = message;
                    }
                    finally
                    {
                        await RecordAsync(outcome is null ? created : [outcome, .. created], null);
                    }
                    if (reportProgress is not null)
                        await reportProgress(new(preview, resources.ToArray(), null), CancellationToken.None);
                    if (error is not null)
                    {
                        await RecordAsync([], BootstrapApplicationStatus.Failed);
                        return new(preview, resources, error);
                    }
                }
            }
            if (phase is BootstrapStartupPhase.All or BootstrapStartupPhase.Resources)
                await RecordAsync([], BootstrapApplicationStatus.Succeeded);
            return new(preview, resources);
        }
        catch (OperationCanceledException)
        {
            await RecordAsync([], cancellationRequested?.Invoke() == true ? BootstrapApplicationStatus.Cancelled : BootstrapApplicationStatus.Interrupted);
            throw;
        }
        catch
        {
            await RecordAsync([], BootstrapApplicationStatus.Failed);
            throw;
        }
    }

    private static void ValidateTarget(BootstrapProfileScope scope, BootstrapApplicationTarget? target)
    {
        if (scope == BootstrapProfileScope.Instance && target is not null)
            throw new DeclarativeBootstrapException("Instance bootstrap profiles cannot receive a Tenant or Workspace target.");
        if (scope == BootstrapProfileScope.Tenant && target?.TenantId is null)
            throw new DeclarativeBootstrapException("Tenant bootstrap profiles require a Tenant target.");
        if (scope == BootstrapProfileScope.Workspace && (target?.TenantId is null || target.WorkspaceId is null))
            throw new DeclarativeBootstrapException("Workspace bootstrap profiles require a Tenant and Workspace target.");
    }

    private static string ComputeDigest(
        IReadOnlyList<LoadedBootstrapProfile> profiles,
        BootstrapProfileScope scope,
        BootstrapApplicationTarget? target,
        IReadOnlyList<BootstrapBindingSelection> bindings,
        BootstrapSourceProvenance? source,
        IReadOnlyList<string>? fingerprints = null)
    {
        var lines = new List<string>
        {
            scope.ToString(),
            target?.TenantId?.ToString("D") ?? string.Empty,
            target?.WorkspaceId?.ToString("D") ?? string.Empty
        };
        if (fingerprints is not null) lines.AddRange(fingerprints.Select(value => $"resolved:{value}"));
        if (BootstrapVariantSelection.Active(profiles) is { } variant) lines.Add($"variant:{variant}");
        lines.AddRange(profiles.Select(profile => $"{profile.Summary.Name}:{profile.Summary.Digest}"));
        lines.AddRange(bindings.Select(binding =>
            $"{binding.Profile}:{binding.Name}:{binding.Target.Name}:{binding.Target.Namespace?.Value ?? string.Empty}:{binding.Target.ScopeRef?.Value ?? string.Empty}"));
        if (source is not null)
        {
            lines.AddRange([
                source.ScopeRef.ToString(), source.SourceUid.ToString("D"), source.Publisher, source.SourceName,
                source.SourceVersionUid.ToString("D"), source.SourceVersion, source.SourceVersionDigest,
                source.Channel, source.ProviderRevision, source.SnapshotUid.ToString("D"), source.SnapshotDigest,
                source.CatalogKind, source.CatalogName, source.CatalogPath, source.EntryName, source.Locale, source.Path
            ]);
            if (source.Registry is { } registry)
            {
                lines.AddRange([
                    registry.Selection.RegistrationUid.ToString("D"), registry.Selection.ObservationId.ToString("D"),
                    registry.Selection.CatalogName, registry.IndexDigest, registry.CatalogDigest,
                    registry.ExpectedManifestDigest, registry.FinalManifestUrl.AbsoluteUri
                ]);
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))).ToLowerInvariant();
    }

    private async Task<LoadedBootstrapSelection> LoadAsync(
        BootstrapProfileSelection selection, CancellationToken cancellationToken,
        BootstrapStartupPhase phase = BootstrapStartupPhase.All, IReadOnlyList<string>? startupPaths = null)
    {
        if (selection.Composition is { } composition)
        {
            if (phase != BootstrapStartupPhase.All || startupPaths is not null)
                throw new DeclarativeBootstrapException("Phased startup uses local catalog profiles.");
            return await (compositions ?? throw new DeclarativeBootstrapException("Versioned Bootstrap compositions are not configured."))
                .LoadAsync(composition, selection.Target, cancellationToken, variant: selection.Variant, profileBindings: selection.Bindings);
        }
        if (phase != BootstrapStartupPhase.All && selection.Source is not null)
            throw new DeclarativeBootstrapException("Phased initial Bootstrap uses local catalog profiles.");
        if (selection.Source is { } source)
        {
            var sourceSelection = await (sourceProfiles ?? throw new DeclarativeBootstrapException("Source Bootstrap profiles are not configured."))
                .LoadAsync(source, cancellationToken);
            try
            {
                var profiles = BootstrapVariantSelection.Select(sourceSelection.Profiles, selection.Variant, out _);
                RequireInlineProfiles(profiles);
                ValidateExpectedProfiles(selection.ExpectedProfiles, profiles);
                return new(profiles, sourceSelection.SourceProvenance, retainedSources: [sourceSelection]);
            }
            catch
            {
                await sourceSelection.DisposeAsync();
                throw;
            }
        }
        var loaded = startupPaths is null ? await catalog.LoadAsync(selection.Profiles, cancellationToken)
            : await catalog.LoadDirectoriesAsync(startupPaths, cancellationToken);
        loaded = BootstrapVariantSelection.Select(loaded, selection.Variant, out _);
        RequireInlineProfiles(loaded);
        ValidateExpectedProfiles(selection.ExpectedProfiles, loaded);
        return new(phase == BootstrapStartupPhase.All ? loaded : loaded.Select(profile => profile with
        {
            Resources = profile.Resources.Where(item => Includes(phase, item.Resource.Kind)).ToArray()
        }).ToArray());
    }

    internal async Task<BootstrapCompositionDependencyEvidence> DiscoverPolicyDependenciesAsync(BootstrapProfileSelection selection,
        Func<ScopedResourceAddress, string?, CancellationToken, Task<BootstrapCatalogUnitPin?>> findUnit, CancellationToken cancellationToken)
    {
        if (selection.Composition is not { } composition || compositions is null)
            throw new DeclarativeBootstrapException("bootstrap_plan_composition_unavailable");
        await using var loaded = await compositions.LoadAsync(composition, selection.Target, cancellationToken,
            findPolicyUnit: findUnit, profileBindings: selection.Bindings);
        return loaded.Composition?.Dependencies ?? throw new DeclarativeBootstrapException("bootstrap_plan_dependencies_unavailable");
    }

    internal async Task<BootstrapVersionedComposition?> PinDeclarativeSelectionAsync(
        BootstrapProfileSelection selection, CancellationToken cancellationToken)
    {
        if (selection.Composition is not null || selection.Applications is { Count: > 0 }
            || (selection.Profiles.Count == 0) == (selection.Source is null))
            return null;

        await using var loaded = await LoadAsync(selection, cancellationToken);
        var bundled = ContainsBundledPack(loaded.Profiles);
        if (!bundled && !loaded.Profiles.Any(profile => profile.Summary.RequiresDeclarativePlan)) return null;
        var scope = bundled ? BootstrapProfileScope.Workspace : loaded.Profiles[0].Summary.Scope;
        if (loaded.Profiles.Any(profile => profile.Summary.Scope != scope))
            throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid");

        var pins = loaded.Profiles.Select(profile => new BootstrapPinnedProfile(profile.Summary.Version, profile.Summary.Digest,
            LocalProfile: selection.Source is null ? profile.Summary.Name : null, Source: selection.Source)).ToArray();
        return new(BootstrapCompositionContract.Format, scope, pins, []);
    }

    private static bool ContainsBundledPack(IEnumerable<LoadedBootstrapProfile> profiles) =>
        profiles.Any(profile => profile.Resources.Any(source => source.Resource.Kind == PackBootstrapKinds.PackInstallation));

    private static void RequireApprovedPackSelection(IReadOnlyList<LoadedBootstrapProfile> profiles)
    {
        if (ContainsBundledPack(profiles))
            throw new DeclarativeBootstrapException("bootstrap_pack_declarative_plan_required");
    }

    private static void RequireDeclarativeProfilePlan(IReadOnlyList<LoadedBootstrapProfile> profiles)
    {
        if (profiles.Any(profile => profile.Summary.RequiresDeclarativePlan))
            throw new DeclarativeBootstrapException("bootstrap_declarative_plan_required");
    }

    private static void ValidateVersionedSelection(BootstrapProfileSelection selection)
    {
        if (selection.Profiles.Count != 0 || selection.Source is not null || selection.Applications is { Count: > 0 }
            || selection.ExpectedProfiles is not null)
            throw new DeclarativeBootstrapException("Select versioned Bootstrap roots using the composition field.");
    }

    internal static void ValidateExpectedProfiles(IReadOnlyList<BootstrapProfileRevision>? expected, IReadOnlyList<LoadedBootstrapProfile> profiles)
    {
        if (expected is not null && (expected.Count != profiles.Count || !profiles.Select(profile => Revision(profile.Summary)).SequenceEqual(expected)))
            throw new DeclarativeBootstrapException(ProfileRevisionChanged);
    }

    internal static BootstrapProfileRevision Revision(BootstrapProfileSummary profile) => new(profile.Name, profile.Version, profile.Digest);

    private static void RequireInlineProfiles(IReadOnlyList<LoadedBootstrapProfile> profiles)
    {
        if (profiles.Any(profile => BootstrapVariantSelection.UnitRoots(profile).Count != 0))
            throw new DeclarativeBootstrapException("Profiles declaring unit roots require a versioned Bootstrap composition.");
    }

    private async Task<IReadOnlyList<BootstrapBindingSelection>> ResolveBindingsAsync(
        IReadOnlyList<LoadedBootstrapProfile> profiles,
        BootstrapProfileSelection application,
        List<string> fingerprints,
        CancellationToken cancellationToken, bool onlyUsedBindings = false)
    {
        var selections = application.Bindings ?? [];
        var selected = new Dictionary<(string Profile, string Name), BootstrapBindingSelection>();
        foreach (var selection in selections)
        {
            if (!selected.TryAdd((selection.Profile, selection.Name), selection))
                throw new DeclarativeBootstrapException($"Bootstrap binding '{selection.Profile}/{selection.Name}' was selected more than once.");
        }

        var resolved = new List<BootstrapBindingSelection>();
        foreach (var profile in profiles)
        {
            var usedBindings = BootstrapExtensionReferencePreparation.UsedBindings(profile);
            foreach (var binding in profile.Summary.Bindings)
            {
                selected.Remove((profile.Summary.Name, binding.Name), out var explicitSelection);
                if (onlyUsedBindings && !usedBindings.Contains(binding.Name)) continue;
                if (explicitSelection is not null && binding.ExtensionTarget is not null)
                    throw new DeclarativeBootstrapException($"Bootstrap binding '{profile.Summary.Name}/{binding.Name}' selects a public contribution; change extensionTarget rather than supplying a local-name override.");
                JsonElement? targetValue = null;
                var target = explicitSelection?.Target ?? binding.DefaultTarget;
                if (target is null && binding.ExtensionTarget is { } extensionTarget)
                {
                    if (!usedBindings.Contains(binding.Name)) continue;
                    try
                    {
                        var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath,
                            profile.Summary.Scope, application.Target);
                        var resolvedTarget = await extensionPreparation.ResolveAsync(extensionTarget,
                            BootstrapExtensionReferencePreparation.ConsumerScope(operation), cancellationToken);
                        target = resolvedTarget.Reference;
                        targetValue = resolvedTarget.TargetValue;
                        fingerprints.Add(resolvedTarget.Fingerprint);
                    }
                    catch (BootstrapDependencyException exception)
                    {
                        var consumers = profile.Resources.Where(source => BootstrapExtensionReferencePreparation
                            .UsedBindings(profile with { Resources = [source] }).Contains(binding.Name))
                            .Select(source => $"{source.Location}: {source.Resource.Kind}/{source.Resource.Metadata.Name}");
                        throw new DeclarativeBootstrapException(
                            $"Bootstrap binding '{profile.Summary.Name}/{binding.Name}' used by {string.Join(", ", consumers)} requires extension '{extensionTarget.ExtensionId}' installation '{extensionTarget.InstanceId}', {extensionTarget.Kind}/{extensionTarget.ContributionId} version '{extensionTarget.Version}' [{exception.Code}]: {exception.Message}", exception);
                    }
                }
                if (target is null)
                {
                    if (binding.Required)
                        throw new DeclarativeBootstrapException($"Bootstrap binding '{profile.Summary.Name}/{binding.Name}' requires a target.");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(target.Name))
                    throw new DeclarativeBootstrapException($"Bootstrap binding '{profile.Summary.Name}/{binding.Name}' requires a target name.");
                if (binding.TargetKind == BootstrapBindingTargetKind.ModelProvider && target.ScopeRef != ResourceScopeRef.Instance)
                    throw new DeclarativeBootstrapException($"Bootstrap binding '{profile.Summary.Name}/{binding.Name}' requires an exact Instance Model Provider.");
                if (profile.Summary.Scope == BootstrapProfileScope.Instance
                    && binding.TargetKind is BootstrapBindingTargetKind.Parameter or BootstrapBindingTargetKind.Secret
                    && target.ScopeRef != ResourceScopeRef.Instance)
                    throw new DeclarativeBootstrapException($"Bootstrap binding '{profile.Summary.Name}/{binding.Name}' requires an exact Instance target.");
                resolved.Add(new(
                    profile.Summary.Name,
                    binding.Name,
                    new ResourceReference(target.Name, target.ScopeRef, target.Namespace ?? ResourceNamespace.Default), targetValue));
            }
        }
        if (selected.Count > 0)
        {
            var unknown = selected.Keys.OrderBy(value => value.Profile, StringComparer.Ordinal)
                .ThenBy(value => value.Name, StringComparer.Ordinal).First();
            throw new DeclarativeBootstrapException($"Bootstrap binding '{unknown.Profile}/{unknown.Name}' is not declared by the selected profiles.");
        }
        return resolved;
    }

    internal async Task<IReadOnlyList<BootstrapExtensionRequirement>> GetExtensionRequirementsAsync(
        BootstrapProfileSelection selection, CancellationToken cancellationToken, IReadOnlyList<string>? startupPaths = null)
    {
        await using var loaded = await LoadAsync(selection, cancellationToken, startupPaths: startupPaths);
        var requirements = new List<BootstrapExtensionRequirement>();
        foreach (var profile in loaded.Profiles)
        {
            ValidateTarget(profile.Summary.Scope, selection.Target);
            var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath,
                profile.Summary.Scope, selection.Target);
            requirements.AddRange(BootstrapExtensionReferencePreparation.Requirements(profile, operation, handlers, selection.Bindings ?? []));
        }
        return requirements;
    }

    private static BootstrapResourceDocument ResolveResource(
        BootstrapResourceSource source,
        LoadedBootstrapProfile profile,
        IReadOnlyList<BootstrapBindingSelection> bindings)
    {
        var definition = JsonNode.Parse(source.Resource.Definition.GetRawText())
            ?? throw new DeclarativeBootstrapException($"Bootstrap resource '{source.Location}' requires a definition.");
        var resolved = ResolveNode(definition, profile, bindings, source.Location);
        return source.Resource with { Definition = JsonSerializer.SerializeToElement(resolved, JsonOptions) };
    }

    internal static BootstrapResourceDocument ResolveModelProviderBinding(BootstrapResourceDocument resource,
        BootstrapProfileSummary? profile, IReadOnlyList<BootstrapBindingSelection>? selections)
    {
        if (resource.Kind != ModelResourceKinds.ModelProfile || profile is null
            || BootstrapInfrastructureInputs.Binding(resource.Definition) is not { } name
            || profile.Bindings.SingleOrDefault(binding => binding.Name == name) is not { TargetKind: BootstrapBindingTargetKind.ModelProvider } binding)
            return resource;
        var target = selections?.SingleOrDefault(selection => selection.Profile == profile.Name && selection.Name == name)?.Target
            ?? binding.DefaultTarget;
        if (target is null || target.ScopeRef != ResourceScopeRef.Instance || string.IsNullOrWhiteSpace(target.Name))
            throw new DeclarativeBootstrapException($"Bootstrap binding '{profile.Name}/{name}' requires an exact Instance Model Provider.");
        var definition = JsonNode.Parse(resource.Definition.GetRawText())!.AsObject();
        definition["provider"] = JsonSerializer.SerializeToNode(target with { Namespace = target.Namespace ?? ResourceNamespace.Default }, JsonOptions);
        return resource with { Definition = JsonSerializer.SerializeToElement(definition, JsonOptions) };
    }

    private static JsonNode? ResolveNode(
        JsonNode? node,
        LoadedBootstrapProfile profile,
        IReadOnlyList<BootstrapBindingSelection> bindings,
        string location)
    {
        if (node is JsonObject value)
        {
            if (value.Count == 1 && value.TryGetPropertyValue("binding", out var bindingNode))
            {
                if (bindingNode is not JsonValue bindingValue || !bindingValue.TryGetValue<string>(out var bindingName))
                    throw new DeclarativeBootstrapException($"Bootstrap binding reference in '{location}' must contain only a string 'binding' property.");
                if (!profile.Summary.Bindings.Any(binding => string.Equals(binding.Name, bindingName, StringComparison.Ordinal)))
                    throw new DeclarativeBootstrapException($"Bootstrap resource '{location}' references undeclared binding '{bindingName}'.");
                var selection = bindings.FirstOrDefault(binding =>
                    string.Equals(binding.Profile, profile.Summary.Name, StringComparison.Ordinal)
                    && string.Equals(binding.Name, bindingName, StringComparison.Ordinal));
                if (selection is null)
                    throw new DeclarativeBootstrapException($"Bootstrap resource '{location}' references unresolved optional binding '{bindingName}'.");
                var declaration = profile.Summary.Bindings.Single(binding => string.Equals(binding.Name, bindingName, StringComparison.Ordinal));
                if (declaration.TargetKind == BootstrapBindingTargetKind.ConnectedService)
                    return new JsonObject { ["resourceRef"] = JsonSerializer.SerializeToNode(selection.Target, JsonOptions) };
                if (declaration.TargetKind is BootstrapBindingTargetKind.Parameter or BootstrapBindingTargetKind.Secret)
                {
                    if (selection.Target.ScopeRef is not { } scopeRef || scopeRef == default)
                        throw new DeclarativeBootstrapException($"Bootstrap binding '{profile.Summary.Name}/{bindingName}' requires an exact scoped target.");
                    var kind = declaration.TargetKind == BootstrapBindingTargetKind.Parameter
                        ? "Parameter"
                        : "Secret";
                    return new JsonObject
                    {
                        ["address"] = new JsonObject
                        {
                            ["namespace"] = (selection.Target.Namespace ?? ResourceNamespace.Default).Value,
                            ["kind"] = kind,
                            ["name"] = selection.Target.Name
                        },
                        ["scopeRef"] = scopeRef.Value
                    };
                }
                return selection.TargetValue is { } valueTarget
                    ? JsonNode.Parse(valueTarget.GetRawText())
                    : JsonSerializer.SerializeToNode(selection.Target, JsonOptions);
            }
            foreach (var property in value.ToArray())
            {
                var resolved = ResolveNode(property.Value, profile, bindings, location);
                if (!ReferenceEquals(resolved, property.Value)) value[property.Key] = resolved;
            }
            return value;
        }
        if (node is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                var current = array[index];
                var resolved = ResolveNode(current, profile, bindings, location);
                if (!ReferenceEquals(resolved, current)) array[index] = resolved;
            }
        }
        return node;
    }

    private void LogResult(BootstrapResourceApplyResult result, BootstrapResourceDocument resource, string location)
    {
        if (!logger.IsEnabled(LogLevel.Information)) return;
        switch (result)
        {
            case BootstrapResourceApplyResult.Created:
                logger.LogInformation("Created bootstrap resource {BootstrapKind}/{BootstrapName} from {BootstrapFile}", resource.Kind, resource.Metadata.Name, location);
                break;
            case BootstrapResourceApplyResult.Skipped:
                logger.LogInformation("Skipped existing bootstrap resource {BootstrapKind}/{BootstrapName} from {BootstrapFile}", resource.Kind, resource.Metadata.Name, location);
                break;
            case BootstrapResourceApplyResult.Conflict:
                logger.LogWarning("Skipped conflicting bootstrap resource {BootstrapKind}/{BootstrapName} from {BootstrapFile}; existing state was preserved", resource.Kind, resource.Metadata.Name, location);
                break;
        }
    }
}

public sealed class DeclarativeBootstrapOptions
{
    public string? Path { get; set; }
    public bool InitialBootstrapEnabled { get; set; }
    public bool EnableAdditionalSettingsBootstrap { get; set; }
    public List<BootstrapInitialProfileReference> ProfileReferences { get; set; } = [];
    public List<string> InitialProfiles { get; set; } = [];
    public TimeSpan ExtensionDependencyTimeout { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan ModelDependencyTimeout { get; set; } = TimeSpan.FromMinutes(2);
    public List<BootstrapInitialApplication> InitialApplications { get; set; } = [];
    public List<string> AepDependencyPlans { get; set; } = [];
}

public static class DeclarativeBootstrapServiceProviderExtensions
{
    public static async Task ApplyDeclarativeBootstrapAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DeclarativeBootstrapService>().ApplyAsync(cancellationToken);
    }
}
