using System.Security.Cryptography;
using System.Text;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapDeclarativeEffectReceipt?> ExecutePackVariantEffectAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action,
        string key, Guid actor, CancellationToken cancellationToken, bool observeOnly = false)
    {
        var selection = application.Definition.Selection;
        var effect = action.PackVariant;
        if (selection?.Target is not { WorkspaceId: { } workspace } destination || effect is null || packApplication is null
            || execution.ApprovedPlan.PackDeployments is not [{ VariantTransition: not null } approved]
            || action.Owner is not { } owner || action.Resource is not { } resource)
            throw VariantPlanError();
        using var operationScope = PushTargetScope(await ResolveTargetContextAsync(destination, actor, cancellationToken));
        var address = new ScopedResourceAddress(owner, resource.Namespace, resource.Kind, resource.Name);
        var target = ResourceScopeRef.Workspace(workspace);
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken, allowCancellation: observeOnly);
        if (!observeOnly) await packApplication.AdmitAsync(execution, action, target, cancellationToken);

        BootstrapDeclarativeEffectReceipt? receipt;
        if (effect.Kind == BootstrapPackVariantEffectKind.RetainProvider)
            receipt = await CheckRetainedEffectAsync(execution, action, address, key, cancellationToken);
        else
        {
            var profile = execution.ApprovedPlan.Profiles.Single(item => item.Pack == action.ExpectedPack);
            receipt = await packApplication.Authority.ReconcileVariantAsync(action.ExpectedPack!, profile, execution.ApplicationId,
                effect.Declaration, address, action.ExpectedGovernance, approved.Variant, MutateAsync, cancellationToken);
        }
        if (receipt is not null)
            await RecordPackEffectAsync(application, execution, claim, action, receipt, destination, null, cancellationToken,
                allowCancellation: observeOnly);
        return receipt;

        async Task<BootstrapDeclarativeEffectReceipt?> MutateAsync(CancellationToken token)
        {
            await RequireDeclarativeFenceAsync(application, claim, token, allowCancellation: observeOnly);
            switch (effect.Kind)
            {
                case BootstrapPackVariantEffectKind.CreateModel:
                    return await CreateModelAsync(token);
                case BootstrapPackVariantEffectKind.PublishAgent:
                    return await PublishAgentAsync(token);
                case BootstrapPackVariantEffectKind.QualifyWorkflow:
                    return await QualifyWorkflowAsync(token);
                case BootstrapPackVariantEffectKind.ActivateWorkflow:
                    return await ActivateWorkflowAsync(token);
                case BootstrapPackVariantEffectKind.RebindProjection:
                    return await RebindProjectionAsync(token);
                default:
                    throw VariantPlanError();
            }
        }

        async Task<BootstrapDeclarativeEffectReceipt?> CreateModelAsync(CancellationToken token)
        {
            var profiles = variantModels ?? throw VariantPlanError();
            var supplier = execution.ApprovedPlan.Profiles.Single(item => item.Pack == action.ExpectedPack).Profile;
            var role = approved.VariantComparison!.ModelChanges!.Single(model => model.Profile == supplier
                && ModelAddress(model.Requested!.ModelProfile, target) == effect.Declaration).Role;
            var available = await bootstrap.PreparePackVariantModelsAsync(selection, target, actor, token);
            if (available.GetValueOrDefault((supplier, effect.Declaration)) is not { } original || Digest(original.Definition) != effect.DefinitionDigest
                || await ObserveVariantModelAsync(original, role, null, token) != effect.Model)
                throw VariantChanged();
            var existing = await store.GetExactAsync<ModelProfileResource>(address, token);
            var model = existing ?? (observeOnly ? null : await profiles.CreateAsync(original with
            { Metadata = original.Metadata with { Name = address.Name } }, token));
            if (model is null) return null;
            if (model.Value.Governance.AppliedBy?.ApplicationId != execution.ApplicationId || model.Value.Generation != 1
                || Digest(model.Value.Definition) != effect.DefinitionDigest)
                throw VariantChanged();
            return new(key, address, Stamp(model, address.Address, target).Revision);
        }

        async Task<BootstrapDeclarativeEffectReceipt?> PublishAgentAsync(CancellationToken token)
        {
            var agents = variantAgents ?? throw VariantPlanError();
            var model = Dependencies(BootstrapPackVariantEffectKind.CreateModel).Single();
            var result = await agents.PublishPackModelProfileSuccessorAsync(VariantActionId(key), execution.ApplicationId,
                AdoptionVersion(address, action.ExpectedRevision!), AdoptionVersion(effect.SourcePublication!),
                AdoptionVersion(model.Action.PackVariant!.SourcePublication!), new(model.Receipt.Address!.Value.ScopeRef,
                    model.Receipt.Address.Value.Namespace, model.Receipt.Address.Value.Kind, model.Receipt.Address.Value.Name,
                    model.Receipt.Revision!.Uid, model.Receipt.Revision.Generation!.Value, model.Receipt.Revision.ETag!), token, observeOnly);
            if (result.Publication is not { } published || result.Status != AgentModelProfileAdoptionStatus.Published)
                return observeOnly ? null : throw new BootstrapApprovedPreflightException(result.Reason);
            return new(key, address, new(published.Agent.Uid, published.Agent.Generation, published.Agent.ETag, null))
            { VariantPublication = new(published.Revision.Address, new(published.Revision.Uid, published.Revision.Generation, published.Revision.ETag, null)) };
        }

        async Task<BootstrapDeclarativeEffectReceipt?> QualifyWorkflowAsync(CancellationToken token)
        {
            var flows = planFlows ?? throw VariantPlanError();
            var source = WorkflowSource(action, key);
            StoredFlowVersion? version;
            if (observeOnly)
            {
                version = await flows.GetVersionExactAsync(source.Owner, source.Flow, source.SuccessorVersion, token);
                if (version?.Value.PackVariantPublication != source.Publication || version.Value.ResourceUid != source.Uid) return null;
            }
            else
            {
                var agents = new List<PackWorkflowAgentSuccessor>();
                foreach (var dependency in Dependencies(BootstrapPackVariantEffectKind.PublishAgent))
                {
                    var previous = await ReadExactAgentRevisionAsync(dependency.Action.PackVariant!.SourcePublication!, token);
                    var successor = await ReadExactAgentRevisionAsync(dependency.Receipt.VariantPublication!, token);
                    agents.Add(new(FlowAgentTarget(previous), FlowAgentTarget(successor)));
                }
                var flowsToReplace = Dependencies(BootstrapPackVariantEffectKind.QualifyWorkflow).Select(dependency =>
                {
                    var previous = dependency.Action.PackVariant!.SourcePublication!.Revision;
                    var successor = dependency.Receipt.VariantPublication!;
                    return new PackWorkflowChildSuccessor(new(successor.Address.Name, successor.Address.Namespace), previous.Uid,
                        previous.Version!, previous.ETag!, successor.Revision.Version!, successor.Revision.ETag!);
                }).ToArray();
                version = await flows.QualifyPackWorkflowSuccessorAsync(source, agents, flowsToReplace, token);
            }
            var publication = new BootstrapCompositionDependencyRevision(source.Uid, null, version.ETag, source.SuccessorVersion);
            return new(key, address, publication) { VariantPublication = new(address, publication) };
        }

        async Task<BootstrapDeclarativeEffectReceipt?> ActivateWorkflowAsync(CancellationToken token)
        {
            var flows = planFlows ?? throw VariantPlanError();
            var ready = Dependencies(BootstrapPackVariantEffectKind.QualifyWorkflow).Single(item => item.Receipt.Address == address);
            var source = WorkflowSource(ready.Action, ready.Receipt.ActionKey);
            var expected = ready.Receipt.VariantPublication!.Revision;
            var qualified = await flows.GetVersionExactAsync(target, source.Flow, source.SuccessorVersion, token);
            if (qualified is null || qualified.ETag != expected.ETag || qualified.Value.PackVariantPublication != source.Publication
                || qualified.Value.ResourceUid != source.Uid) throw VariantChanged();
            var activated = observeOnly ? await flows.GetExactAsync(target, source.Flow, token)
                : await flows.ActivatePackWorkflowSuccessorAsync(source, qualified.ETag, token);
            if (activated?.Value.Uid != source.Uid || activated.Value.ActiveVersion != source.SuccessorVersion || activated.Value.Graph is not { } graph
                || FlowDefinitionHash.Compute(graph) != qualified.Value.DefinitionHash) return null;
            return new(key, address, new(activated.Value.Uid, null, activated.ETag, activated.Value.Version))
            { VariantPublication = ready.Receipt.VariantPublication };
        }

        async Task<BootstrapDeclarativeEffectReceipt?> RebindProjectionAsync(CancellationToken token)
        {
            var projections = variantProjections ?? throw VariantPlanError();
            var flows = planFlows ?? throw VariantPlanError();
            var qualified = Dependencies(BootstrapPackVariantEffectKind.QualifyWorkflow).Single();
            var activated = Dependencies(BootstrapPackVariantEffectKind.ActivateWorkflow).Single();
            var publication = qualified.Receipt.VariantPublication!;
            var flowId = new FlowId(publication.Address.Name, publication.Address.Namespace);
            var version = await flows.GetVersionExactAsync(target, flowId, publication.Revision.Version!, token);
            var current = await flows.GetExactAsync(target, flowId, token);
            var expectedProjection = action.ExpectedRevision!;
            if (version is null || version.ETag != publication.Revision.ETag || version.Value.ResourceUid != publication.Revision.Uid
                || version.Value.DefinitionHash is null || current is null || current.ETag != activated.Receipt.Revision?.ETag
                || current.Value.ActiveVersion != publication.Revision.Version)
                throw VariantChanged();
            var proof = new ProjectionPackVariantReceipt(execution.ApplicationId, key, expectedProjection.ETag!,
                publication.Revision.Uid, publication.Revision.Version!, version.ETag, version.Value.DefinitionHash);
            ProjectionStoreProducerPin? pin = null;
            if (effect.StoreProducer is { } producer)
            {
                var supplier = execution.ApprovedPlan.Profiles.Single(item => item.Pack == action.ExpectedPack);
                var native = await store.GetExactAsync<StoreResource>(producer.Current.Address, token);
                if (native is null || native.Value.Uid != producer.Current.Revision.Uid
                    || native.Value.Generation != producer.Current.Revision.Generation)
                    throw VariantChanged();
                _ = await packApplication.Authority.ReconcileVariantAsync(action.ExpectedPack!, supplier, execution.ApplicationId,
                    producer.Current.Address, producer.Current.Address, native.Value.Governance, approved.Variant,
                    _ => Task.FromResult(true), token);
                pin = new(producer.Current.Address, producer.Current.Revision.Uid, producer.Current.Revision.Generation!.Value,
                    producer.Current.Revision.ETag!, producer.BindingUid);
                await RequireDeclarativeFenceAsync(application, claim, token, allowCancellation: observeOnly);
            }
            var projected = observeOnly ? await store.GetExactAsync<ProjectionResource>(address, token)
                : await projections.RebindPackWorkflowAsync(address, expectedProjection.Uid, expectedProjection.Generation!.Value, flowId,
                    qualified.Action.PackVariant!.SourcePublication!.Revision.Version!, proof, token, pin);
            if (projected?.Value.PackVariantReceipt is not { } actual || (actual with { StoreProducer = null }) != proof
                || actual.StoreProducer?.Previous != pin || projected.Value.Uid != expectedProjection.Uid
                || projected.Value.Generation != expectedProjection.Generation + 1) return null;
            BootstrapPackVariantNativeRevision? rebound = null;
            if (actual.StoreProducer is { } stored)
            {
                var native = await store.GetExactAsync<StoreResource>(stored.Previous.Address, token);
                if (native is null || native.ETag != stored.ETag || native.Value.Uid != stored.Previous.StoreUid
                    || native.Value.Generation != stored.Previous.StoreGeneration
                    || native.Value.Producers.SingleOrDefault(item => item.Uid == stored.Previous.BindingUid)?.Configuration.Producer !=
                        new StoreProducerReference(address, projected.Value.Uid, projected.Value.Generation))
                    throw VariantChanged();
                rebound = Stamp(native, native.Value.Address, target);
            }
            return new(key, address, Stamp(projected, address.Address, target).Revision)
            { VariantPublication = publication, VariantStoreProducer = rebound };
        }

        (BootstrapDeclarativePlanAction Action, BootstrapDeclarativeEffectReceipt Receipt)[] Dependencies(BootstrapPackVariantEffectKind kind) =>
            action.DependsOn.Select(id => execution.ApprovedPlan.Actions.Single(item => item.Id == id)).Where(dependency => dependency.PackVariant?.Kind == kind)
                .Select(dependency => (dependency, execution.Steps.Single(step => step.Id == dependency.Id).Receipt ?? throw VariantChanged())).ToArray();

        PackWorkflowSource WorkflowSource(BootstrapDeclarativePlanAction workflow, string publicationKey)
        {
            var definition = workflow.ExpectedRevision!;
            var previous = workflow.PackVariant!.SourcePublication!;
            return new(target, new(previous.Address.Name, previous.Address.Namespace), definition.Uid, definition.ETag!,
                new(execution.ApplicationId, publicationKey, previous.Revision.Version!, previous.Revision.ETag!), workflow.PackVariant.SuccessorVersion!);
        }
    }

    private async Task<AgentRevision> ReadExactAgentRevisionAsync(BootstrapPackVariantNativeRevision proof, CancellationToken cancellationToken)
    {
        var value = await store.GetExactAsync<AgentRevision>(proof.Address, cancellationToken);
        return value is not null && Stamp(value, proof.Address.Address, proof.Address.ScopeRef) == proof ? value.Value : throw VariantChanged();
    }

    private static AgentAdoptionResourceVersion AdoptionVersion(BootstrapPackVariantNativeRevision value) => AdoptionVersion(value.Address, value.Revision);

    private static AgentAdoptionResourceVersion AdoptionVersion(ScopedResourceAddress address, BootstrapCompositionDependencyRevision value) =>
        new(address.ScopeRef, address.Namespace, address.Kind, address.Name, value.Uid, value.Generation!.Value, value.ETag!);

    private static FlowTargetReference FlowAgentTarget(AgentRevision revision) => new(FlowTargetKind.Agent, revision.AgentName,
        revision.AgentVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), revision.AgentNamespace,
        revision.ScopeRef, revision.AgentUid, revision.Uid, revision.DefinitionHash);

    private static Guid VariantActionId(string key) => new(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));

    private static BootstrapApprovedPreflightException VariantChanged() => new(VariantEvidenceChanged);

    private async Task VerifyPackVariantReceiptsAsync(BootstrapDeclarativeExecution execution, CancellationToken cancellationToken)
    {
        var actions = execution.ApprovedPlan.Actions.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var step in execution.Steps)
        {
            var action = actions[step.Id];
            if (action.PackVariant is not { } variant || step.Receipt is not { Address: { } address, Revision: { } effect }
                || step.Key != step.Receipt.ActionKey)
                throw VariantChanged();
            if (variant.Kind != BootstrapPackVariantEffectKind.QualifyWorkflow
                && (await ReadPlanResourceAsync(address, cancellationToken))?.Revision != effect)
                throw VariantChanged();
            if (step.Receipt.VariantStoreProducer is { } producer
                && (await ReadPlanResourceAsync(producer.Address, cancellationToken))?.Revision != producer.Revision)
                throw VariantChanged();
            if (step.Receipt.VariantPublication is not { } publication) continue;
            if (publication.Address.Kind == AgentResourceKinds.AgentRevision)
                _ = await ReadExactAgentRevisionAsync(publication, cancellationToken);
            else if (planFlows is null || await planFlows.GetVersionExactAsync(publication.Address.ScopeRef,
                        new(publication.Address.Name, publication.Address.Namespace), publication.Revision.Version!, cancellationToken)
                    is not { } version || version.ETag != publication.Revision.ETag || version.Value.ResourceUid != publication.Revision.Uid
                || version.Value.PackVariantPublication?.ApplicationId != execution.ApplicationId)
                throw VariantChanged();
        }
    }
}
