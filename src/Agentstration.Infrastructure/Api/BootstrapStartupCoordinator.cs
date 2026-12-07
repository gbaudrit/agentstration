using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Agentstration.Web.Hosting;

public sealed class BootstrapStartupCoordinator(
    IConfiguration configuration,
    BootstrapProfileCatalog catalog,
    DeclarativeBootstrapService bootstrap,
    ExtensionEnrollmentPolicyService policies,
    AepAutomaticEnrollmentService automaticEnrollment,
    AepEnrollmentSettingsService enrollmentSettings,
    IBootstrapExtensionReferenceResolver references,
    IIdentityStore identities,
    IRequestContextScopeFactory scopes,
    IOperationalTopologyProvisioner operationalTopology,
    IWorkspacePlatformResourceProvisioner platformResources,
    TimeProvider timeProvider,
    BootstrapStartupState startup,
    ILogger<BootstrapStartupCoordinator> logger,
    AdditionalSettingsSnapshot? additionalSettings = null,
    BootstrapVersionHistory? versionHistory = null)
{
    private sealed record InitialApplication(
        IReadOnlyList<string> Profiles, string TargetLevel, IReadOnlyList<LoadedBootstrapProfile> Snapshot,
        IReadOnlyList<string> Paths, IReadOnlyList<BootstrapBindingSelection> Bindings)
    {
        public Guid ApplicationId { get; } = Guid.NewGuid();
        public ResourceScopeRef? Scope { get; set; }
    }

    public async Task ExecuteAsync(Func<CancellationToken, Task> discoverConfiguredExtensions, CancellationToken cancellationToken)
    {
        using var system = scopes.PushSystem();
        var options = configuration.GetSection("Agentstration:Bootstrap").Get<DeclarativeBootstrapOptions>() ?? new();
        if (!options.InitialBootstrapEnabled)
        {
            await automaticEnrollment.ActivateAsync(cancellationToken);
            startup.MoveTo("finalization");
            return;
        }
        var blocks = new List<DeclarativeBootstrapOptions> { options };
        if (options.EnableAdditionalSettingsBootstrap)
            foreach (var file in additionalSettings?.Files ?? [])
            {
                var block = configuration.GetSection(file.Identity + ":Bootstrap").Get<DeclarativeBootstrapOptions>() ?? new();
                if (block.InitialBootstrapEnabled) blocks.Add(block);
            }
        var applications = new List<InitialApplication>();
        foreach (var block in blocks)
        {
            if (block.ExtensionDependencyTimeout < TimeSpan.FromSeconds(1)
                || block.ExtensionDependencyTimeout > TimeSpan.FromMinutes(30))
                throw new DeclarativeBootstrapException("Bootstrap ExtensionDependencyTimeout must be between one second and thirty minutes.");
            if (block.InitialApplications.Count + block.ProfileReferences.Count > 16)
                throw new DeclarativeBootstrapException("Bootstrap supports at most sixteen additional initial applications per source.");
            if (block.InitialProfiles.Count > 0)
                applications.Add(await PrepareAsync(Paths(block, block.InitialProfiles), "/instance", [], cancellationToken));
            foreach (var application in block.InitialApplications)
                applications.Add(await PrepareAsync(Paths(block, application.Profiles), application.TargetLevel, application.Bindings, cancellationToken));
            foreach (var reference in block.ProfileReferences)
                applications.Add(await PrepareAsync([reference.Path], reference.TargetLevel, reference.Bindings, cancellationToken));
        }
        // Stable ordering preserves Core/file order inside each scope and phase.
        applications = applications.OrderBy(value => value.Snapshot[0].Summary.Scope).ToList();

        foreach (var application in applications)
            foreach (var profile in application.Snapshot)
                foreach (var source in profile.Resources)
                    startup.RegisterResource(application.TargetLevel, profile.Summary.Name, source.Location,
                        source.Resource.Kind is "PlatformAdministrator" or "Tenant" or "Workspace" or "PrincipalDefaultContext" ? "topology"
                            : source.Resource.Kind == ExtensionKinds.ExtensionEnrollmentPolicy ? "extensions" : "resources",
                        source.Resource.Kind, source.Resource.Metadata.Name, source.Resource.Metadata.Namespace.Value);

        var correlation = Guid.NewGuid();
        try
        {
            foreach (var application in applications.Where(value => value.Snapshot[0].Summary.Scope == BootstrapProfileScope.Instance))
                await ApplyPhaseAsync(new(application.Profiles, Bindings: application.Bindings), BootstrapStartupPhase.Topology, application, correlation, cancellationToken);
            await operationalTopology.EnsureAllAsync(cancellationToken);
            startup.MoveTo("workers");
            startup.OpenWorkerCommunication();
            startup.MoveTo("builtins");
            await platformResources.EnsureAllAsync(cancellationToken);
            startup.MoveTo("extensions");
            if (configuration.GetValue("Agentstration:Extensions:DiscoverOnStartup", false))
                await discoverConfiguredExtensions(cancellationToken);
            foreach (var application in applications.Where(value => value.Snapshot[0].Summary.Scope == BootstrapProfileScope.Instance))
                await ApplyPhaseAsync(new(application.Profiles, Bindings: application.Bindings), BootstrapStartupPhase.Policies, application, correlation, cancellationToken);
            await automaticEnrollment.ActivateAsync(cancellationToken);
            startup.EnableAdministration();

            var selections = new List<BootstrapProfileSelection>();
            foreach (var application in applications)
                selections.Add(await SelectAsync(application, cancellationToken));
            var requirements = new List<BootstrapExtensionRequirement>();
            for (var index = 0; index < selections.Count; index++)
                requirements.AddRange(await bootstrap.GetExtensionRequirementsAsync(selections[index], cancellationToken, applications[index].Paths));
            await WaitForContributionsAsync(requirements, options.ExtensionDependencyTimeout, cancellationToken);
            startup.MoveTo("resources");

            // Re-read the bounded catalog before dependent resource mutation. Never apply
            // a different file set merely because the extension took time to arrive.
            foreach (var application in applications)
            {
                var current = await catalog.LoadDirectoriesAsync(application.Paths, cancellationToken);
                if (!current.Select(value => value.Summary.Digest)
                    .SequenceEqual(application.Snapshot.Select(value => value.Summary.Digest), StringComparer.Ordinal))
                    throw new DeclarativeBootstrapException("The Bootstrap catalog changed while waiting for extension contributions.");
            }
            for (var index = 0; index < selections.Count; index++)
            {
                var selection = selections[index];
                var context = await ResolveApplicationContextAsync(selection, cancellationToken);
                using var operation = context is null ? scopes.PushSystem()
                    : selection.Target!.WorkspaceId is not null ? scopes.Push(context)
                    : scopes.PushTenant(context.PrincipalId, context.TenantId);
                var actor = context?.PrincipalId;
                if (actor is null && applications[index].Snapshot.Any(profile => profile.Resources.Any(resource => resource.Resource.Kind == "ConnectedServiceOperationDiscovery")))
                    actor = (await identities.ListPlatformAdministratorsAsync(cancellationToken)).OrderBy(value => value.PrincipalId).FirstOrDefault()?.PrincipalId
                        ?? throw new DeclarativeBootstrapException("bootstrap_discovery_actor_required");
                await ApplyPhaseAsync(selection, BootstrapStartupPhase.Resources, applications[index], correlation, cancellationToken, actor);
            }
            startup.MoveTo("finalization");
        }
        catch (Exception exception)
        {
            if (versionHistory is not null)
                foreach (var application in applications.Where(value => value.Scope is not null))
                    await versionHistory.RecordAsync(application.Scope!.Value, application.ApplicationId, [],
                        exception is OperationCanceledException ? BootstrapApplicationStatus.Interrupted : BootstrapApplicationStatus.Failed,
                        CancellationToken.None);
            throw;
        }
    }

    private IReadOnlyList<string> Paths(DeclarativeBootstrapOptions options, IReadOnlyList<string> names)
    {
        if (string.IsNullOrWhiteSpace(options.Path))
            throw new DeclarativeBootstrapException("Bootstrap Path is required for named profiles.");
        foreach (var name in names) BootstrapProfileCatalog.ValidateProfileName(name);
        return names.Select(name => System.IO.Path.Combine(options.Path, name)).ToArray();
    }

    private async Task<InitialApplication> PrepareAsync(
        IReadOnlyList<string> paths, string level, IReadOnlyList<BootstrapInitialBinding> configuredBindings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(level))
            throw new DeclarativeBootstrapException("An initial application requires an explicit TargetLevel.");
        ExtensionEnrollmentPolicyService.ValidateLevel(level);
        var loaded = await catalog.LoadDirectoriesAsync(paths, cancellationToken);
        await bootstrap.ValidateVersionsAsync(loaded, cancellationToken);
        bootstrap.ValidateStartupProfiles(loaded);
        if (configuredBindings.Count > 64 || configuredBindings.Any(binding => binding is null
            || string.IsNullOrWhiteSpace(binding.Target) || binding.Target.Length > 128
            || !loaded.Any(profile => profile.Summary.Name == binding.Profile && profile.Summary.Bindings.Any(declaration =>
                declaration.Name == binding.Name && declaration.ExtensionTarget is null)))
            || configuredBindings.Select(binding => (binding.Profile, binding.Name)).Distinct().Count() != configuredBindings.Count)
            throw new DeclarativeBootstrapException("bootstrap_bindings_invalid");
        if (loaded.Any(profile => profile.Summary.Bindings.Any(binding => binding.Required && binding.DefaultTarget is null
            && binding.ExtensionTarget is null && !configuredBindings.Any(selected => selected.Profile == profile.Summary.Name && selected.Name == binding.Name))))
            throw new DeclarativeBootstrapException("bootstrap_bindings_invalid");
        var bindings = configuredBindings.Select(binding => new BootstrapBindingSelection(binding.Profile, binding.Name,
            new ResourceReference(binding.Target, binding.ScopeRef is null ? null : ResourceScopeRef.Parse(binding.ScopeRef),
                new ResourceNamespace(binding.Namespace)))).ToArray();
        var expected = level == "/instance" ? BootstrapProfileScope.Instance
            : level.Split('/').Length == 3 ? BootstrapProfileScope.Tenant : BootstrapProfileScope.Workspace;
        if (loaded[0].Summary.Scope != expected)
            throw new DeclarativeBootstrapException($"Initial application target '{level}' does not match its profile scope.");
        return new(loaded.Select(value => value.Summary.Name).ToArray(), level, loaded,
            paths.Select(catalog.ResolveStartupDirectory).ToArray(), bindings);
    }

    private async Task<BootstrapProfileSelection> SelectAsync(InitialApplication application, CancellationToken cancellationToken)
    {
        var target = await policies.ResolveLevelAsync(application.TargetLevel, "initial-application", cancellationToken);
        return new(application.Profiles, target.ScopeRef.Kind switch
        {
            ResourceScopeKind.Instance => null,
            ResourceScopeKind.Tenant => new(target.TenantId),
            ResourceScopeKind.Workspace => new(target.TenantId, target.ScopeRef.TargetId),
            _ => throw new DeclarativeBootstrapException("Unsupported initial application target.")
        }, application.Bindings);
    }

    private async Task<RequestContext?> ResolveApplicationContextAsync(BootstrapProfileSelection selection, CancellationToken cancellationToken)
    {
        if (selection.Target is null) return null;
        var administrators = await identities.ListPlatformAdministratorsAsync(cancellationToken);
        var administrator = administrators.OrderBy(value => value.PrincipalId).FirstOrDefault()
            ?? throw new DeclarativeBootstrapException("Scoped initial applications require a Platform administrator created by topology Bootstrap or already present in the instance.");
        return new(administrator.PrincipalId, selection.Target.TenantId!.Value, selection.Target.WorkspaceId ?? Guid.Empty);
    }

    private async Task ApplyPhaseAsync(BootstrapProfileSelection selection, BootstrapStartupPhase phase,
        InitialApplication application, Guid correlationId, CancellationToken cancellationToken, Guid? actorPrincipalId = null)
    {
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Applying Bootstrap phase {Phase} for profiles {Profiles}.", phase, string.Join(",", selection.Profiles));
        application.Scope = selection.Target?.WorkspaceId is Guid workspace ? ResourceScopeRef.Workspace(workspace)
            : selection.Target?.TenantId is Guid tenant ? ResourceScopeRef.Tenant(tenant) : ResourceScopeRef.Instance;
        var result = await bootstrap.ExecutePhaseAsync(selection, phase, cancellationToken,
            application.Snapshot.Select(profile => profile.Summary.Digest).ToArray(), startupTargetLevel: application.TargetLevel,
            actorPrincipalId: actorPrincipalId, startupPaths: application.Paths,
            applicationId: application.ApplicationId, correlationId: correlationId);
        if (result.Error is not null) throw new DeclarativeBootstrapException(result.Error);
    }

    private async Task WaitForContributionsAsync(
        IReadOnlyList<BootstrapExtensionRequirement> requirements, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (requirements.Count == 0) return;
        requirements = requirements.DistinctBy(requirement => (requirement.ConsumerScope, requirement.Selector)).ToArray();
        var observations = requirements.Select(requirement => startup.RegisterResource(
            requirement.ConsumerScope.Value, requirement.Profile, "contribution:" + requirement.Location + ":" + requirement.Selector.ExtensionId + ":" + requirement.Selector.InstanceId + ":" + requirement.Selector.Kind + ":" + requirement.Selector.ContributionId,
            "extensions", "ExtensionContribution", requirement.Selector.ExtensionId + "/" + requirement.Selector.ContributionId,
            dependency: new(requirement.Selector.ExtensionId, requirement.Selector.Kind, requirement.Selector.ContributionId,
                requirement.Selector.Version, requirement.Selector.InstanceId, requirement.ResourceKind, requirement.ResourceName))).ToArray();
        var requiredIds = requirements.Select(value => value.Selector.ExtensionId).ToHashSet(StringComparer.Ordinal);
        using var deadline = new CancellationTokenSource(timeout, timeProvider);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var lastDiagnostic = string.Join("; ", requirements.Select(requirement =>
            $"{requirement.Location}: {requirement.ResourceKind}/{requirement.ResourceName} requires {requirement.Selector.ExtensionId}/{requirement.Selector.Kind}/{requirement.Selector.ContributionId}"));
        try
        {
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                await automaticEnrollment.ProcessPendingAsync(wait.Token, requiredIds);
                var missing = false;
                for (var index = 0; index < requirements.Count; index++)
                {
                    var requirement = requirements[index];
                    try
                    {
                        if (requirement.Selector.Kind == ExtensionKinds.ExtensionRegistration)
                            _ = await references.ResolveExtensionAsync(new()
                            {
                                Id = requirement.Selector.ExtensionId,
                                InstanceId = requirement.Selector.InstanceId
                            }, requirement.ConsumerScope, wait.Token);
                        else
                            _ = await references.ResolveContributionAsync(requirement.Selector, requirement.ConsumerScope, wait.Token);
                        startup.ObserveOperation(observations[index], "contribution_availability", "succeeded");
                        startup.FinishResource(observations[index], "succeeded");
                    }
                    catch (BootstrapDependencyException exception)
                    {
                        startup.ObserveContributionWait(requirement.ResourceKind, requirement.ResourceName,
                            requirement.Selector.ExtensionId, requirement.Selector.ContributionId, observations[index], exception.Code,
                            makeCurrent: !missing);
                        startup.ObserveOperation(observations[index], "contribution_availability", "waiting");
                        lastDiagnostic = $"{requirement.Profile}/{requirement.Location}: {requirement.ResourceKind}/{requirement.ResourceName} requires extension '{requirement.Selector.ExtensionId}' installation '{requirement.Selector.InstanceId}', {requirement.Selector.Kind}/{requirement.Selector.ContributionId} [{exception.Code}]: {exception.Message}";
                        if (exception.Code is not ("extension_unavailable" or "contribution_unavailable"))
                            throw new DeclarativeBootstrapException(lastDiagnostic, exception);
                        if (!await enrollmentSettings.IsEnabledAsync(AepEnrollmentMode.SharedKeyFile, wait.Token))
                            throw new DeclarativeBootstrapException($"[enrollment_mode_disabled] {lastDiagnostic}", exception);
                        missing = true;
                    }
                }
                if (!missing) return;
                await Task.Delay(TimeSpan.FromMilliseconds(250), timeProvider, wait.Token);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && (exception is not OperationCanceledException || deadline.IsCancellationRequested))
        {
            var attempt = startup.Read().AttemptId;
            foreach (var id in observations.Where(id => startup.FindResource(attempt, id)?.State != "succeeded"))
            {
                startup.ObserveOperation(id, "contribution_availability", "failed");
                startup.FinishResource(id, "failed");
            }
            if (exception is OperationCanceledException)
                throw new DeclarativeBootstrapException($"[bootstrap_dependency_timeout] Required extension contributions were not ready within {timeout}. {lastDiagnostic}");
            throw;
        }
    }
}
