using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal sealed record BootstrapAepDependencyOffer(string Policy, BootstrapCatalogUnitPin Unit);

internal sealed record BootstrapAepDependencyPlan(string TargetLevel, BootstrapVersionedComposition Composition,
    IReadOnlyList<BootstrapAepDependencyOffer> Offers, int MaximumEffects);

public sealed partial class BootstrapProfileManagementService
{
    private static readonly JsonSerializerOptions PolicyPlanJson = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    internal async Task RunAutomaticAepPlanAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var configuration = await ReadAepDependencyPlanAsync(path, linked.Token);
            var (owner, application) = await AdmitAutomaticAepPlanAsync(configuration, timeout, linked.Token);
            await CompleteStartupAepApplicationAsync(application, name => ReadAutomaticApplicationAsync(owner, name, linked.Token), linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DeclarativeBootstrapException("bootstrap_policy_dependency_timeout");
        }
    }

    private async Task CompleteStartupAepApplicationAsync(BootstrapApplicationResource application,
        Func<string, Task<BootstrapApplicationResource?>> refresh, CancellationToken token)
    {
        while (application.Definition.Status == BootstrapApplicationStatus.Running)
        {
            await applicationLock.Execution.WaitAsync(token);
            try { _ = await ProcessDeclarativeActionAsync(application, token); }
            catch (ResourceConcurrencyException) { }
            finally { applicationLock.Execution.Release(); }
            application = await refresh(application.Metadata.Name)
                ?? throw new DeclarativeBootstrapException("bootstrap_policy_application_missing");
            if (application.Definition.Status == BootstrapApplicationStatus.Running)
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, token);
        }
        if (application.Definition.Status != BootstrapApplicationStatus.Succeeded)
            throw new DeclarativeBootstrapException(application.Definition.Error ?? "bootstrap_policy_application_interrupted");
    }

    private static async Task<BootstrapAepDependencyPlan> ReadAepDependencyPlanAsync(string path, CancellationToken cancellationToken)
    {
        const int maximumBytes = 1024 * 1024;
        await using var stream = File.OpenRead(Path.GetFullPath(path));
        if (stream.Length is < 1 or > maximumBytes) throw new DeclarativeBootstrapException("bootstrap_policy_selection_invalid");
        var bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        if (stream.ReadByte() != -1) throw new DeclarativeBootstrapException("bootstrap_policy_selection_invalid");
        return JsonSerializer.Deserialize<BootstrapAepDependencyPlan>(bytes, PolicyPlanJson)
            ?? throw new DeclarativeBootstrapException("bootstrap_policy_selection_invalid");
    }

    internal async Task<(ResourceScopeRef Owner, BootstrapApplicationResource Application)> AdmitAutomaticAepPlanAsync(
        BootstrapAepDependencyPlan configuration, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (aepPolicies is null || automaticEnrollment is null || provisionalEnrollments is null || aepCatalogues is null)
            throw new DeclarativeBootstrapException("bootstrap_policy_service_unavailable");
        var started = timeProvider.GetUtcNow();
        ValidateAutomaticAepSelection(configuration);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.DependenciesOnly, configuration.MaximumEffects);
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);

        AutomaticEnrollmentTarget destination;
        Guid actor;
        using (scopes.PushSystem())
        {
            destination = await aepPolicies.ResolveLevelAsync(configuration.TargetLevel, "bootstrap-aep-dependency-plan", cancellationToken);
            actor = (await identities.ListPlatformAdministratorsAsync(cancellationToken)).OrderBy(value => value.PrincipalId).FirstOrDefault()?.PrincipalId
                ?? throw new DeclarativeBootstrapException("bootstrap_policy_actor_unavailable");
        }
        var owner = destination.ScopeRef;
        var requestId = ConfigurationIdentity(configuration);
        var applicationId = DeclarativeApplicationId(owner, requestId);
        if (await ReadAutomaticApplicationAsync(owner, applicationId.ToString("N"), cancellationToken) is { } prior)
            return (owner, prior);

        var target = owner.Kind switch
        {
            ResourceScopeKind.Workspace => new BootstrapApplicationTarget(destination.TenantId, owner.TargetId),
            ResourceScopeKind.Tenant => new BootstrapApplicationTarget(destination.TenantId),
            _ => null
        };
        var context = await ResolveTargetContextAsync(target, actor, cancellationToken)
            ?? new RequestContext(actor, destination.TenantId ?? Guid.Empty, Guid.Empty);
        var selection = new BootstrapProfileSelection([], target)
        {
            Composition = configuration.Composition with { DependencyCandidates = configuration.Composition.DependencyCandidates ?? [] },
            DeclarativePlanOptions = options
        };
        var offers = configuration.Offers.ToDictionary(offer => Address(offer.Unit));
        var candidates = new Dictionary<ScopedResourceAddress, BootstrapCatalogUnitPin>();
        var authority = new Dictionary<ScopedResourceAddress, ExtensionDeclarativePolicyRequest>();
        var enrollments = new Dictionary<Guid, ExtensionDeclarativePolicyRequest>();
        var revisions = new Dictionary<string, ExtensionDeclarativePolicyRevision>(StringComparer.Ordinal);
        var prerequisites = new Dictionary<ScopedResourceAddress, BootstrapCompositionDependencyRevision>();
        var exactInstallations = new Dictionary<string, (BootstrapAepCataloguePin? Installed, BootstrapProvisionalAepCataloguePin? Staged)>(StringComparer.Ordinal);
        using (PushStagedActorScope(owner, actor, context))
        {
            var closure = await bootstrap.DiscoverPolicyDependenciesAsync(selection, FindUnitAsync, cancellationToken);
            if (!closure.IsComplete)
            {
                var cycles = closure.Cycles.Select(cycle => string.Join(" -> ", cycle));
                var missing = closure.Issues.Select(issue => $"{issue.Resource}/{issue.Requirement}: {issue.Code}");
                throw new DeclarativeBootstrapException("bootstrap_policy_dependencies_unavailable: " + string.Join("; ", cycles.Concat(missing)));
            }
            selection = selection with
            {
                Composition = selection.Composition! with
                {
                    DependencyCandidates = selection.Composition!.DependencyCandidates!.Concat(closure.Discovered.Select(item => item.Catalog)
                    .OfType<BootstrapCatalogUnitPin>()).Distinct().ToArray()
                }
            };
        }
        var preview = await PreviewAsync(selection, actor, cancellationToken);
        var plan = preview.DeclarativePlan ?? throw new DeclarativeBootstrapException("bootstrap_plan_declarative_approval_required");
        if (!plan.CanApprove) throw new DeclarativeBootstrapException("bootstrap_plan_blocked");

        var requested = plan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Enroll)
            .Select(action => enrollments.GetValueOrDefault(action.ProvisionalCatalogues![0].Installation.StageId))
            .Concat(plan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Create
                && action.Manifest?.Catalog is ({ Aep: not null } or { ProvisionalAep: not null }))
                .Select(action => authority.GetValueOrDefault(action.Manifest!.Target)))
            .Select(request => request ?? throw new DeclarativeBootstrapException("enrollment_policy_denied")).ToArray();
        var decisions = new List<ExtensionDeclarativePolicyDecision>();
        using (scopes.PushSystem())
        {
            foreach (var group in requested.GroupBy(item => item.PolicyName, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                var effectCount = group.Count();
                foreach (var request in group)
                {
                    var decision = await aepPolicies.AuthorizeDeclarativeAsync(request, cancellationToken);
                    if (decision.Policy != revisions[request.PolicyName]) throw new DeclarativeBootstrapException("enrollment_policy_changed");
                    if (effectCount > decision.MaximumEffects) throw new DeclarativeBootstrapException("bootstrap_policy_effect_budget_exceeded");
                    decisions.Add(decision);
                }
            }
        }
        var bounded = decisions.Select(decision => TimeSpan.FromSeconds(decision.TimeoutSeconds)).Append(timeout).Min();
        var expiresAt = exactInstallations.Values.Select(origin => origin.Staged?.Installation.ExpiresAt).OfType<DateTimeOffset>()
            .Append(started.Add(bounded)).Min();
        var approval = new BootstrapAutomaticAepApproval(plan.Fingerprint, expiresAt, decisions.AsReadOnly(),
            prerequisites.OrderBy(item => item.Key.ScopeRef.Value, StringComparer.Ordinal)
                .ThenBy(item => item.Key.Namespace.Value, StringComparer.Ordinal).ThenBy(item => item.Key.Kind, StringComparer.Ordinal)
                .ThenBy(item => item.Key.Name, StringComparer.Ordinal).Select(item => new BootstrapAepConnectionPrerequisite(item.Key, item.Value)).ToArray());
        var approved = plan with { AutomaticAep = approval, Fingerprint = AutomaticFingerprint(approval) };
        await RequireAutomaticAepAuthorityAsync(approved, cancellationToken);
        return (owner, await PersistDeclarativeApprovalAsync(owner, applicationId, requestId, null, selection, preview, approved,
            approved.Fingerprint, actor, BootstrapApplicationSource.Startup, cancellationToken));

        async Task<BootstrapCatalogUnitPin?> FindUnitAsync(ScopedResourceAddress address, string? version, CancellationToken token)
        {
            if (!offers.TryGetValue(address.Address, out var offer) || version is not null && version != offer.Unit.Reference.Manifest.Version) return null;
            if (candidates.TryGetValue(address, out var chosen)) return chosen;
            StoredResource<ExtensionEnrollmentPolicyResource> stored;
            using (scopes.PushSystem())
                stored = await aepPolicies.GetAsync(offer.Policy, token)
                    ?? throw new DeclarativeBootstrapException("enrollment_policy_denied");
            var policy = stored.Value;
            if (policy.Definition is not { InstanceId: { } instance, DeclarativeProvisioning: { } configured }
                || offer.Unit.Reference.Catalog.Provider != $"aep.{policy.Definition.ExtensionId}")
                throw new DeclarativeBootstrapException("enrollment_policy_denied");
            var grant = new ExtensionDeclarativePolicyRequest(offer.Policy, policy.Definition.ExtensionId, instance, configured.ExtensionVersion,
                configured.Endpoint, owner, configured.Catalogue, ExtensionDeclarativeOperation.RequiredDependency, 1, address.Address);
            ExtensionDeclarativePolicyDecision decision;
            using (scopes.PushSystem())
                decision = await aepPolicies.AuthorizeDeclarativeAsync(grant, token);
            if (decision.Policy != new ExtensionDeclarativePolicyRevision(policy.Name, policy.Uid, policy.Generation, stored.ETag)
                || revisions.TryGetValue(offer.Policy, out var previous) && previous != decision.Policy)
                throw new DeclarativeBootstrapException("enrollment_policy_changed");
            revisions[offer.Policy] = decision.Policy;
            if (!exactInstallations.TryGetValue(offer.Policy, out var origin))
            {
                origin = await OpenAutomaticCatalogueAsync(context, decision, configured.ConnectionPrerequisites, prerequisites, token);
                exactInstallations.Add(offer.Policy, origin);
                if (origin.Staged is { } staged)
                    enrollments.Add(staged.Installation.StageId, grant with { Operation = ExtensionDeclarativeOperation.Enroll, Dependency = null });
            }
            chosen = offer.Unit with { Aep = origin.Installed, ProvisionalAep = origin.Staged };
            candidates.Add(address, chosen);
            authority.Add(address, grant);
            return chosen;
        }
    }

    private async Task<(BootstrapAepCataloguePin? Installed, BootstrapProvisionalAepCataloguePin? Staged)> OpenAutomaticCatalogueAsync(
        RequestContext context, ExtensionDeclarativePolicyDecision approved, IReadOnlyList<ResourceAddress> connectionPrerequisites,
        Dictionary<ScopedResourceAddress, BootstrapCompositionDependencyRevision> prerequisites, CancellationToken cancellationToken)
    {
        var request = approved.Request;
        using (scopes.PushSystem())
            foreach (var resource in connectionPrerequisites)
            {
                var prerequisite = new ScopedResourceAddress(request.TargetScope, resource.Namespace, resource.Kind, resource.Name);
                var current = await ReadPlanResourceAsync(prerequisite, cancellationToken);
                if (current is null || current.Revision.Uid == Guid.Empty || string.IsNullOrWhiteSpace(current.Revision.ETag)
                    || prerequisites.TryGetValue(prerequisite, out var previous) && previous != current.Revision)
                    throw new DeclarativeBootstrapException($"bootstrap_policy_connection_prerequisite_unavailable: {prerequisite}");
                prerequisites[prerequisite] = current.Revision;
            }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(approved.TimeoutSeconds), timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        var address = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default,
            ExtensionKinds.AepEnrollmentRequest, request.InstanceId.ToString("N"));
        StoredResource<AepEnrollmentRequestResource>? exact;
        try
        {
            do
            {
                token.ThrowIfCancellationRequested();
                using (scopes.PushSystem())
                    exact = await store.GetExactAsync<AepEnrollmentRequestResource>(address, token);
                if (exact is null) await Task.Delay(TimeSpan.FromMilliseconds(250), timeProvider, token);
            } while (exact is null);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DeclarativeBootstrapException("bootstrap_policy_required_installation_unavailable");
        }
        var definition = exact.Value.Definition;
        if (definition.InstanceId != request.InstanceId || definition.ExtensionId != request.ExtensionId
            || definition.ExtensionVersion != request.ExtensionVersion || definition.Endpoint != request.Endpoint)
            throw new DeclarativeBootstrapException("enrollment_policy_denied");
        var catalogue = request.Catalogue;
        using (scopes.PushSystem())
            await aepPolicies!.RevalidateDeclarativeAsync(approved, token);
        if (definition.State == AepEnrollmentState.Available)
        {
            if (definition.TargetScopeRef != request.TargetScope) throw new DeclarativeBootstrapException("enrollment_policy_denied");
            var observed = await aepCatalogues!.BrowseAsync(new() { Id = request.ExtensionId, InstanceId = request.InstanceId }, request.TargetScope, token);
            if (observed is null || observed.Installation.ExtensionVersion != request.ExtensionVersion || observed.Installation.InstanceId != request.InstanceId
                || observed.Installation.EnrollmentUid != exact.Value.Uid || observed.Installation.EnrollmentETag != exact.ETag
                || !IncludesRelease(observed.Catalogues, catalogue))
                throw new DeclarativeBootstrapException("bootstrap_policy_catalogue_changed");
            var installed = observed.Installation;
            return (new(new(installed.ExtensionId, installed.ExtensionVersion, installed.InstanceId,
                new(installed.RegistrationUid, installed.RegistrationGeneration, installed.RegistrationETag),
                new(installed.EnrollmentUid, installed.EnrollmentGeneration, installed.EnrollmentETag)),
                catalogue.Namespace, catalogue.Version, catalogue.Digest), null);
        }

        ExtensionDeclarativePolicyDecision enrollment;
        using (scopes.PushSystem())
            enrollment = await aepPolicies!.AuthorizeDeclarativeAsync(request with
            { Operation = ExtensionDeclarativeOperation.Enroll, Dependency = null }, token);
        if (enrollment.Policy != approved.Policy) throw new DeclarativeBootstrapException("enrollment_policy_changed");
        var stage = await automaticEnrollment!.StageDeclarativeAsync(context, enrollment, exact.ETag, token);
        var provisional = await aepCatalogues!.BrowseProvisionalAsync(context, stage.StageId, token);
        if (!IncludesRelease(provisional.Catalogues, catalogue)) throw new DeclarativeBootstrapException("bootstrap_policy_catalogue_changed");
        return (null, new(provisional.Installation, catalogue.Namespace, catalogue.Version, catalogue.Digest));
    }

    private static void ValidateAutomaticAepSelection(BootstrapAepDependencyPlan source)
    {
        if (string.IsNullOrWhiteSpace(source.TargetLevel) || source.Composition is not { Profiles: { Count: 0 }, UnitRoots: { Count: > 0 } } composition
            || composition.UnitRoots.Concat(composition.DependencyCandidates ?? []).Any(pin => pin is null || pin.Aep is not null || pin.ProvisionalAep is not null)
            || source.Offers is null || source.Offers.Count > BootstrapDeclarativePlanBuilder.MaximumPermittedEffects
            || source.Offers.Any(offer => offer?.Unit?.Reference?.Manifest is null || string.IsNullOrWhiteSpace(offer.Policy)
                || offer.Unit is { Aep: not null } or { ProvisionalAep: not null } or { Source: not null } or { LocalInstallationUid: not null })
            || source.Offers.Select(offer => Address(offer.Unit)).Distinct().Count() != source.Offers.Count)
            throw new DeclarativeBootstrapException("bootstrap_policy_selection_invalid");
    }

    private async Task<BootstrapApplicationResource?> ReadAutomaticApplicationAsync(ResourceScopeRef owner, string name, CancellationToken cancellationToken)
    {
        using var system = scopes.PushSystem();
        var current = (await store.GetExactAsync<BootstrapApplicationResource>(
            new(owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, name), cancellationToken))?.Value;
        if (current is not null && (current.Definition.Source != BootstrapApplicationSource.Startup
            || current.Definition.DeclarativeExecution?.ApprovedPlan.AutomaticAep is null))
            throw new DeclarativeBootstrapException("bootstrap_request_identity_conflict");
        return current;
    }

    internal static string AutomaticFingerprint(BootstrapAutomaticAepApproval approval) =>
        ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(approval, PolicyPlanJson));

    private async Task RequireAutomaticAepAuthorityAsync(BootstrapDeclarativePlan plan, CancellationToken cancellationToken)
    {
        if (plan.AutomaticAep is not { } approval) return;
        if (aepPolicies is null || plan.Fingerprint != AutomaticFingerprint(approval) || approval.ExpiresAt <= timeProvider.GetUtcNow())
            throw new BootstrapApprovedPreflightException("bootstrap_policy_approval_expired");
        try
        {
            using var system = scopes.PushSystem();
            foreach (var decision in approval.Decisions)
                await aepPolicies.RevalidateDeclarativeAsync(decision, cancellationToken);
            foreach (var prerequisite in approval.ConnectionPrerequisites)
                if ((await ReadPlanResourceAsync(prerequisite.Address, cancellationToken))?.Revision != prerequisite.Revision)
                    throw new BootstrapApprovedPreflightException("bootstrap_policy_connection_prerequisite_changed");
        }
        catch (AepEnrollmentException exception)
        {
            throw new BootstrapApprovedPreflightException(exception.Code, exception);
        }
    }

    private static Guid ConfigurationIdentity(BootstrapAepDependencyPlan selection)
    {
        var digest = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(selection, PolicyPlanJson));
        return new(Convert.FromHexString(digest.AsSpan(7, 32)));
    }

    private static bool IncludesRelease(AepDeclarativeCatalogueInventory inventory, ExtensionDeclarativeCatalogueOrigin expected) =>
        inventory.Catalogues.Any(release => release.Namespace == expected.Namespace && release.Version == expected.Version
            && AepDeclarativeCatalogueProtocol.ReleaseDigest(release) == expected.Digest);

    private static ResourceAddress Address(BootstrapCatalogUnitPin pin) => new(pin.Reference.Manifest.Namespace,
        pin.Reference.Manifest.Kind, pin.Reference.Manifest.Name);
}
