using System.Security.Cryptography;
using System.Text;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Flows;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private const string VariantEvidenceChanged = "bootstrap_pack_variant_switch_evidence_changed";
    private const string VariantSuccessorUnavailable = "bootstrap_pack_variant_switch_successor_unavailable";

    private async Task<(IReadOnlyList<BootstrapApprovedPackDeployment>? Deployments, IReadOnlyList<BootstrapDeclarativePlanAction> Actions,
        IReadOnlyList<BootstrapDeclarativePlanIssue> Issues)> PlanPackVariantSwitchAsync(BootstrapPackVariantSwitchRequest request,
        BootstrapProfileSelection selection, ResourceScopeRef owner, Guid actor, BootstrapCompositionEvidence proof,
        IReadOnlyList<BootstrapApprovedPackDeployment>? deployments, IReadOnlyList<BootstrapDeclarativePlanIssue> originalIssues,
        CancellationToken cancellationToken)
    {
        if (packApplication is null || owner.Kind != ResourceScopeKind.Workspace || proof.Dependencies?.IsComplete != true
            || deployments is not [var approval] || approval.Archive != request.Archive || approval.DeploymentUid != request.DeploymentUid
            || originalIssues.Any(issue => issue.Code is "pack_deployment_attempt_in_progress" or "bootstrap_pack_variant_evidence_unavailable")
            || approval.VariantComparison is not
            {
                ActiveVariant: not null, RequestedVariant: not null, ModelChanges.Count: > 0,
                AffectedConsumers: { } consumers
            } comparison || comparison.ActiveApplicationUid != request.ActiveApplicationUid
            || comparison.ModelChanges.Select(item => item.Profile).Distinct(StringComparer.Ordinal).ToArray() is not [var changingProfile]
            || proof.Profiles.Any(item => item.Pack?.Selection.Archive != request.Archive)
            || proof.Profiles.SingleOrDefault(item => item.Profile == changingProfile) is not { Pack: { } pack } profile)
            return (deployments, [], [new(VariantEvidenceChanged)]);
        try
        {
            var active = await packApplication.ReadActiveVariantStateAsync(approval, owner, cancellationToken);
            if (!active.Profiles.Select(item => item.Deployment.Profile).Order(StringComparer.Ordinal).SequenceEqual(approval.Profiles)
                || active.Profiles.SingleOrDefault(item => item.Deployment.Profile == profile.Profile) is not { } inventory)
                throw VariantPlanError();
            var available = inventory.ManagedInventory.ToDictionary(item => NativeVariantAddress(item.Native), item => item.Native);
            var roots = proof.Roots.ToDictionary(root => root.Target);
            var candidates = await bootstrap.PreparePackVariantModelsAsync(selection, owner, actor, cancellationToken);
            var actions = new List<BootstrapDeclarativePlanAction>();
            var claims = new List<PackDeploymentVariantEffect>();
            var providers = new Dictionary<ScopedResourceAddress, string>();
            var oldProviders = new HashSet<ScopedResourceAddress>();
            var modelActions = new Dictionary<Guid, string>();
            foreach (var model in comparison.ModelChanges)
            {
                if (model.Profile != profile.Profile || model.ActiveModel?.ProfileRevision is not { } before
                    || model.Requested is not { } binding || model.RequestedModel is not { SupportsRole: true } desired
                    || desired.ProviderRevision is not { } provider || desired.ExtensionRevision is null)
                    throw VariantPlanError();
                var declared = ModelAddress(binding.ModelProfile, owner);
                var source = await ReadOwnedAsync(before.Address, before.Revision);
                if (!roots.TryGetValue(declared, out var manifest) || candidates.GetValueOrDefault((profile.Profile, declared)) is not { } candidate)
                    throw VariantPlanError();
                var target = VariantModelTarget(declared, request.ActiveApplicationUid, comparison.RequestedVariant);
                if (await ReadPlanResourceAsync(target, cancellationToken) is not null)
                    throw VariantPlanError();
                var id = VariantStepId(BootstrapPackVariantEffectKind.CreateModel, target);
                var prerequisites = new[] { await RetainProviderAsync(provider) };
                if (model.ActiveModel.ProviderRevision is { } priorProvider && priorProvider.Address != provider.Address)
                    oldProviders.Add(priorProvider.Address);
                actions.Add(new(id, BootstrapDeclarativeActionKind.Create, target.Address, owner, manifest, null, null, prerequisites,
                    ["variant-model-successor"])
                {
                    ExpectedPack = pack,
                    PackVariant = new(BootstrapPackVariantEffectKind.CreateModel, declared, before, Model: desired,
                        DefinitionDigest: Digest(candidate.Definition))
                });
                claims.Add(new(inventory.Deployment.Uid, PackDeploymentEffectKind.Managed, target, source.Native, declared));
                modelActions.Add(source.Native.Uid, id);
            }

            var agentIds = consumers.Where(item => item.Address.Kind == AgentResourceKinds.Agent).ToDictionary(item => item.Address,
                item => VariantStepId(BootstrapPackVariantEffectKind.PublishAgent, item.Address));
            var workflows = consumers.Where(item => item.Address.Kind == FlowResourceKinds.Flow).ToDictionary(item => item.Address);
            var qualifications = workflows.Keys.ToDictionary(item => item, item => VariantStepId(BootstrapPackVariantEffectKind.QualifyWorkflow, item));
            var activations = workflows.Keys.ToDictionary(item => item, item => VariantStepId(BootstrapPackVariantEffectKind.ActivateWorkflow, item));
            foreach (var consumer in consumers)
            {
                var address = consumer.Address;
                var source = await ReadOwnedAsync(address, consumer.Current);
                if (!roots.TryGetValue(address, out var manifest)) throw VariantPlanError();
                switch (address.Kind)
                {
                    case AgentResourceKinds.Agent:
                        var published = consumer.Publication;
                        var revision = published is null ? null : await store.GetExactAsync<AgentRevision>(published.Address, cancellationToken);
                        if (published is null || revision?.Value.Definition.ModelProfilePin is not { } pin
                            || Stamp(revision, revision.Value.Address, owner) != published || !modelActions.TryGetValue(pin.Uid, out var modelId)
                            || consumer.ProposedPublicationVersion is null)
                            throw VariantPlanError();
                        Add(agentIds[address], BootstrapPackVariantEffectKind.PublishAgent, [modelId], consumer);
                        break;
                    case FlowResourceKinds.Flow:
                        if (planFlows is null || consumer.Publication is not { } old || consumer.ProposedPublicationVersion is null
                            || await planFlows.GetVersionExactAsync(owner, new(address.Name, address.Namespace), old.Revision.Version!, cancellationToken)
                                is not { Value.Graph: not null } version || version.ETag != old.Revision.ETag)
                            throw VariantPlanError();
                        var required = consumer.Dependencies.Select(dependency => agentIds.GetValueOrDefault(dependency)
                            ?? qualifications.GetValueOrDefault(dependency) ?? throw VariantPlanError()).ToArray();
                        if (required.Length == 0) throw VariantPlanError();
                        Add(qualifications[address], BootstrapPackVariantEffectKind.QualifyWorkflow, required, consumer);
                        Add(activations[address], BootstrapPackVariantEffectKind.ActivateWorkflow, qualifications.Values.ToArray(), consumer);
                        break;
                    case ProjectionKinds.Projection:
                        if (!consumer.RequiresReferenceUpdate || consumer.Dependencies.Where(workflows.ContainsKey).ToArray() is not [var flow]
                            || await store.GetExactAsync<ProjectionResource>(address, cancellationToken) is not
                            { Value.Definition.ProjectionFlow: { UseActiveVersion: false } target } projection
                            || target.Name != flow.Name || (target.Namespace ?? address.Namespace) != flow.Namespace
                            || target.Version != workflows[flow].Publication?.Revision.Version)
                            throw VariantPlanError();
                        var producer = projection.Value.Definition.StructuredOutput is { } design
                            ? await ReadProducerAsync(address, projection.Value, design) : null;
                        Add(VariantStepId(BootstrapPackVariantEffectKind.RebindProjection, address), BootstrapPackVariantEffectKind.RebindProjection,
                            [activations[flow], qualifications[flow]], consumer, producer);
                        break;
                    default: throw VariantPlanError();
                }
                claims.Add(new(inventory.Deployment.Uid, PackDeploymentEffectKind.Managed, address, source.Native));

                void Add(string id, BootstrapPackVariantEffectKind kind, IReadOnlyList<string> prerequisites, BootstrapPackVariantConsumerRevision current,
                    BootstrapPackProjectionProducerSwitch? producer = null) =>
                    actions.Add(new(id, BootstrapDeclarativeActionKind.Update, address.Address, owner, manifest, current.Current,
                        source.Governance, prerequisites, ["variant-successor"])
                    {
                        ExpectedPack = pack,
                        PackVariant = new(kind, address, current.Publication, current.ProposedPublicationVersion) { StoreProducer = producer }
                    });
            }

            var removedProviders = inventory.BorrowedReferences.Where(item => oldProviders.Contains(NativeVariantAddress(item.Native))
                && !providers.ContainsKey(NativeVariantAddress(item.Native))).Select(item => item.Native).ToArray();
            var transition = new PackDeploymentVariantTransition(request.ActiveApplicationUid, claims) { SupersededModelDependencies = removedProviders };
            return ([approval with { VariantTransition = transition }], actions, []);

            async Task<BootstrapPackProjectionProducerSwitch> ReadProducerAsync(ScopedResourceAddress address, ProjectionResource projection,
                StructuredIngestionDesign design)
            {
                var target = design.Destination.Address;
                var edges = proof.Dependencies!.Edges;
                var bindings = edges.Where(edge => edge.TargetAddress == address && edge.Consumer.Kind == StoreProducerBootstrapResourceHandler.ResourceKind)
                    .Select(edge => edge.Consumer).Distinct().ToArray();
                if (bindings is not [var declaration] || !roots.ContainsKey(declaration)
                    || !edges.Any(edge => edge.Consumer == declaration && edge.TargetAddress == target)
                    || !roots.TryGetValue(target, out var storeManifest) || !available.TryGetValue(target, out var previous)
                    || await store.GetExactAsync<StoreResource>(target, cancellationToken) is not { } native
                    || native.Value.Uid != previous.Uid || native.Value.Generation != previous.Generation
                    || !BootstrapPackApplication.MatchesOwner(approval, inventory.Deployment.Uid, owner, native.Value.Governance))
                    throw VariantPlanError();
                var fingerprint = BootstrapPackApplication.Fingerprint(storeManifest.ContentDigest, storeManifest.BindingDigest);
                if (inventory.ManagedInventory.Single(item => item.Native == previous).MaterializationFingerprint != fingerprint)
                    throw VariantPlanError();
                var bindingUid = StoreProducerBootstrapResourceHandler.BindingId(declaration, previous.Uid);
                var expected = native.Value.Producers.SingleOrDefault(item => item.Uid == bindingUid)?.Configuration;
                if (expected is null || native.ETag != previous.ETag && !await packApplication.MatchesVariantStorePublicationAsync(active, approval,
                        owner, selection.Target?.TenantId, declaration, previous, native, bindingUid, cancellationToken))
                    throw VariantPlanError();
                try
                {
                    if (await bootstrap.ReadPackVariantStoreProducerAsync(selection, pack, declaration, cancellationToken) != expected)
                        throw VariantPlanError();
                    _ = StoreProducerPolicy.RebindProjection(native.Value, bindingUid, new(address, projection.Uid, projection.Generation),
                        new(address, projection.Uid, checked(projection.Generation + 1)), design);
                }
                catch (Exception exception) when (exception is ResourceConcurrencyException or InvalidOperationException or StoreException)
                { throw VariantPlanError(); }
                claims.Add(new(inventory.Deployment.Uid, PackDeploymentEffectKind.Managed, target, previous) { ProducerProjection = address });
                return new(declaration, new(target, NativeVariantRevision(previous)), Stamp(native, native.Value.Address, owner), bindingUid, fingerprint);
            }

            async Task<(ResourceIdentitySnapshot Native, ResourceGovernance Governance)> ReadOwnedAsync(ScopedResourceAddress address,
                BootstrapCompositionDependencyRevision expected)
            {
                if (!available.TryGetValue(address, out var native) || NativeVariantRevision(native) != expected
                    || await ReadPlanResourceAsync(address, cancellationToken) is not { } known || known.Revision != expected
                    || !BootstrapPackApplication.MatchesOwner(approval, inventory.Deployment.Uid, owner, known.Governance))
                    throw VariantPlanError();
                return (native, known.Governance);
            }

            async Task<string> RetainProviderAsync(BootstrapPackVariantNativeRevision expected)
            {
                if (providers.TryGetValue(expected.Address, out var existing)) return existing;
                if (expected.Address.ScopeRef != ResourceScopeRef.Instance
                    || await ReadPlanResourceAsync(expected.Address, cancellationToken) is not { } current || current.Revision != expected.Revision)
                    throw VariantPlanError();
                var id = VariantStepId(BootstrapPackVariantEffectKind.RetainProvider, expected.Address);
                actions.Add(new(id, BootstrapDeclarativeActionKind.Retain, expected.Address.Address, expected.Address.ScopeRef, null, expected.Revision,
                    current.Governance, [], ["variant-provider-dependency"])
                {
                    PackConsumers = [BootstrapPackApplication.Consumer(profile)],
                    PackVariant = new(BootstrapPackVariantEffectKind.RetainProvider, expected.Address)
                });
                var native = new ResourceIdentitySnapshot(expected.Revision.Uid, expected.Address.ScopeRef, expected.Address.Namespace,
                    expected.Address.Kind, expected.Address.Name, expected.Revision.Generation!.Value, null, expected.Revision.ETag!);
                claims.Add(new(inventory.Deployment.Uid, PackDeploymentEffectKind.Borrowed, expected.Address, null, Borrowed: native));
                providers.Add(expected.Address, id);
                return id;
            }
        }
        catch (BootstrapApprovedPreflightException exception)
        {
            return (deployments, [], [new(exception.Code)]);
        }
    }

    private static BootstrapApprovedPreflightException VariantPlanError() => new(VariantSuccessorUnavailable);

    private static BootstrapCompositionDependencyRevision NativeVariantRevision(ResourceIdentitySnapshot value) =>
        new(value.Uid, value.Generation > 0 ? value.Generation : null, value.ETag, value.Version);

    private static string VariantStepId(BootstrapPackVariantEffectKind kind, ScopedResourceAddress address) => $"pack-variant/{kind}/{address}";

    private static ScopedResourceAddress VariantModelTarget(ScopedResourceAddress declaration, Guid active, string variant)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{declaration}|{active:N}|{variant}")));
        return declaration with { Name = declaration.Name[..Math.Min(40, declaration.Name.Length)] + "-variant-" + digest[..16] };
    }
}
