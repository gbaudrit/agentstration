using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private const string SchemaMigrationChanged = "bootstrap_replacement_schema_migration_changed";

    private async Task<BootstrapDeclarativePlanAction?> PrepareSchemaMigrationAsync(BootstrapDeclarativePlanAction withdrawal,
        BootstrapDeclarativePlanAction publication, BootstrapSchemaMigrationPreview preview, CancellationToken cancellationToken)
    {
        if (planDataSources is null || lifecycleImpact is not ISystemGraphChangeReader
            || preview is not
            {
                Status: BootstrapSchemaMigrationStatus.Compatible, PreviousRevision: { } previousRevision,
                ConsumerRevision: { } consumerRevision, PreviousDefinitionHash: { } definitionHash
            } || withdrawal.Unlist is not { } unlist)
            return null;

        try
        {
            var selection = preview.Selection;
            var previous = await ReadUnlistTargetAsync(selection.PreviousPublication, cancellationToken);
            var consumer = await ReadUnlistTargetAsync(selection.Consumer, cancellationToken);
            var predecessor = MigrationIdentity(unlist.Target);
            var consumerIdentity = MigrationIdentity(selection.Consumer);
            if (previous.Revision != previousRevision || previous.Schema is not { } schema || schema.Owner != predecessor
                || consumer.Revision != consumerRevision || !consumer.State.IsListed || consumer.Governance.Origin.Kind != ResourceOriginKind.User)
                return null;

            var observation = await ReadSchemaMigrationImpactAsync(predecessor, consumerIdentity, null, cancellationToken);
            var delta = BootstrapSchemaMigrationImpactDelta.Capture(observation, predecessor, consumerIdentity, selection.PreviousPublication,
                previousRevision, schema.Generation, consumerRevision, definitionHash);
            if (delta is null) return null;

            var address = selection.Consumer.Address;
            return new(Agentstration.ResourceGraph.ResourceGraph.Id(address), BootstrapDeclarativeActionKind.Update, address.Address, address.ScopeRef,
                null, consumerRevision, consumer.Governance, [publication.Id], ["schema-migration"])
            {
                SchemaMigration = new(selection, previousRevision, schema.Generation, definitionHash,
                    delta.BeforeDigest, delta.ExpectedAfterDigest, delta.BindingDigest)
            };
        }
        catch (Exception exception) when (exception is BootstrapApprovedPreflightException or ResourceScopeAccessDeniedException)
        { return null; }
    }

    private async Task VerifyReplacementBeforeEffectsAsync(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction withdrawal,
        CancellationToken cancellationToken)
    {
        await VerifyUnlistPreflightAsync(withdrawal, cancellationToken);
        if (withdrawal.Unlist is { } unlist && ReplacementSchemaMigration(execution, unlist) is { } update)
            await VerifySchemaMigrationBeforeAsync(MigrationDelta(unlist, update), update, null, cancellationToken);
    }

    private async Task VerifySchemaMigrationBeforeAsync(BootstrapSchemaMigrationImpactDelta expected, BootstrapDeclarativePlanAction update,
        SchemaMigrationEffect? effect, CancellationToken cancellationToken)
    {
        var approval = update.SchemaMigration!;
        var previous = await ReadUnlistTargetAsync(approval.Selection.PreviousPublication, cancellationToken);
        var consumer = await ReadUnlistTargetAsync(approval.Selection.Consumer, cancellationToken);
        if (previous.Revision != approval.PreviousPublication || previous.Schema is not { } oldSchema
            || oldSchema.Owner != expected.Predecessor || oldSchema.Generation != approval.PreviousSchemaGeneration
            || consumer.Revision != update.ExpectedRevision || consumer.Governance != update.ExpectedGovernance || !consumer.State.IsListed)
            throw new BootstrapApprovedPreflightException(SchemaMigrationChanged);

        var observation = await ReadSchemaMigrationImpactAsync(expected.Predecessor, expected.Consumer, effect?.SuccessorRoot, cancellationToken);
        var observed = BootstrapSchemaMigrationImpactDelta.Capture(observation, expected.Predecessor, expected.Consumer,
            approval.Selection.PreviousPublication, approval.PreviousPublication, approval.PreviousSchemaGeneration,
            expected.ConsumerRevision, approval.DefinitionHash);
        if (observed != expected || effect is not null && !expected.MatchesSuccessor(observation, effect.Successor,
                effect.DraftRevision, effect.Publication, effect.PublicationRevision))
            throw new BootstrapApprovedPreflightException(SchemaMigrationChanged);
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteSchemaMigrationAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action,
        string key, Guid actor, CancellationToken cancellationToken)
    {
        var native = planDataSources ?? throw new BootstrapApprovedPreflightException("bootstrap_replacement_schema_migration_unavailable");
        var withdrawal = SchemaMigrationWithdrawal(execution, action);
        var unlist = withdrawal.Unlist!;
        using var actorScope = PushStagedActorScope(unlist.Target.Address.ScopeRef, actor,
            await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken));
        await VerifyUnlistTargetAsync(withdrawal, cancellationToken);
        var draft = await RequireReplacementDraftAsync(execution, unlist, cancellationToken);
        var publication = await RequireReplacementPublicationAsync(execution, unlist, draft, cancellationToken);
        var effect = SchemaMigrationEffectFor(execution, unlist, action, publication, draft, key);
        await VerifySchemaMigrationBeforeAsync(effect.Delta, action, effect, cancellationToken);
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);

        DataSourceOutputSchemaMigrationReceipt applied;
        try { applied = await native.ApplyOutputSchemaMigrationAsync(effect.Native, cancellationToken); }
        catch (DataSourceValidationException exception) { throw new BootstrapApprovedPreflightException(exception.Code, exception); }
        return await ConfirmSchemaMigrationAsync(action, effect, applied, cancellationToken)
            ?? throw new ResourceConcurrencyException("The approved Data Source update and impact could not be confirmed.");
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ReconcileSchemaMigrationAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action, string key, Guid actor, CancellationToken cancellationToken)
    {
        try
        {
            var unlist = SchemaMigrationWithdrawal(execution, action).Unlist!;
            using var actorScope = PushStagedActorScope(unlist.Target.Address.ScopeRef, actor,
                await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken));
            var draft = await RequireReplacementDraftAsync(execution, unlist, cancellationToken);
            var publication = await RequireReplacementPublicationAsync(execution, unlist, draft, cancellationToken);
            return await ObserveSchemaMigrationAsync(execution, unlist, action, publication, draft, key, cancellationToken);
        }
        catch (Exception exception) when (exception is BootstrapApprovedPreflightException or DeclarativeBootstrapException
            or ResourceScopeAccessDeniedException or DataSourceValidationException)
        { return null; }
    }

    private async Task RequireCommittedSchemaMigrationAsync(BootstrapDeclarativeExecution execution, BootstrapUnlistApproval unlist,
        BootstrapDeclarativePlanAction action, BootstrapDeclarativeEffectReceipt publication, StoredResource<SchemaResource> draft,
        CancellationToken cancellationToken)
    {
        if (execution.Steps.SingleOrDefault(step => step.Id == action.Id) is not { State: BootstrapDeclarativeStepState.Committed, Receipt: { } receipt } step
            || await ObserveSchemaMigrationAsync(execution, unlist, action, publication, draft, step.Key, cancellationToken) != receipt)
            throw new BootstrapApprovedPreflightException(SchemaMigrationChanged);
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ObserveSchemaMigrationAsync(BootstrapDeclarativeExecution execution,
        BootstrapUnlistApproval unlist, BootstrapDeclarativePlanAction action, BootstrapDeclarativeEffectReceipt publication,
        StoredResource<SchemaResource> draft, string key, CancellationToken cancellationToken)
    {
        if (planDataSources is null) return null;
        var effect = SchemaMigrationEffectFor(execution, unlist, action, publication, draft, key);
        var observed = await planDataSources.FindOutputSchemaMigrationAsync(effect.Native, cancellationToken);
        return observed is null ? null : await ConfirmSchemaMigrationAsync(action, effect, observed, cancellationToken);
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ConfirmSchemaMigrationAsync(BootstrapDeclarativePlanAction action,
        SchemaMigrationEffect effect, DataSourceOutputSchemaMigrationReceipt receipt, CancellationToken cancellationToken)
    {
        if (receipt.Proof != effect.Native) return null;
        var target = action.SchemaMigration!.Selection.Consumer;
        var revision = new BootstrapCompositionDependencyRevision(target.Uid, receipt.Generation, receipt.ETag, null);
        try
        {
            var native = await ReadUnlistTargetAsync(target, cancellationToken);
            var publication = await ReadUnlistTargetAsync(effect.Publication, cancellationToken);
            if (native.Revision != revision || native.Governance != action.ExpectedGovernance || !native.State.IsListed
                || publication.Revision != effect.PublicationRevision || !publication.State.IsListed)
                return null;

            var observation = await ReadSchemaMigrationImpactAsync(effect.Delta.Predecessor, effect.Delta.Consumer, effect.SuccessorRoot, cancellationToken);
            return effect.Delta.MatchesAfter(observation, effect.Successor, effect.DraftRevision, effect.Publication, effect.PublicationRevision, revision)
                ? new(effect.Native.ActionKey, target.Address, revision) : null;
        }
        catch (Exception exception) when (exception is BootstrapApprovedPreflightException or ResourceScopeAccessDeniedException)
        { return null; }
    }

    private static SchemaMigrationEffect SchemaMigrationEffectFor(BootstrapDeclarativeExecution execution, BootstrapUnlistApproval unlist,
        BootstrapDeclarativePlanAction action, BootstrapDeclarativeEffectReceipt publication, StoredResource<SchemaResource> draft, string key)
    {
        var migration = action.SchemaMigration!;
        var delta = MigrationDelta(unlist, action);
        if (publication is not { Address: { } address, Revision: { Version: { } version, ETag: { } etag } revision }
            || delta.ConsumerRevision is not { Generation: { } consumerGeneration, ETag: { } consumerETag }
            || migration.PreviousPublication is not { Version: { } previousVersion, ETag: { } previousETag }
            || SchemaManagementService.DefinitionHash(draft.Value) != migration.DefinitionHash)
            throw new BootstrapApprovedPreflightException(SchemaMigrationChanged);

        var owner = unlist.Target.Address.ScopeRef;
        var successor = new SystemGraphIdentity(draft.Value.Uid, owner, draft.Value.Namespace, draft.Value.Kind, draft.Value.Name);
        var next = new DataSourceOutputSchemaPublication(new(owner, draft.Value.Namespace, draft.Value.Kind, draft.Value.Name),
            draft.Value.Uid, draft.Value.Generation, revision.Uid, version, etag, migration.DefinitionHash);
        var previous = new DataSourceOutputSchemaPublication(unlist.Target.Address, unlist.Target.Uid, migration.PreviousSchemaGeneration,
            migration.PreviousPublication.Uid, previousVersion, previousETag, migration.DefinitionHash);
        var native = new DataSourceOutputSchemaMigrationProof(execution.ApplicationId, key, migration.Selection.Consumer.Address,
            delta.Consumer.ResourceUid, consumerGeneration, consumerETag, previous, next);
        return new(delta, native, successor, new(draft.Value.Uid, draft.Value.Generation, draft.ETag, null), new(revision.Uid, address, version), revision);
    }

    private async Task<SystemGraphChangeObservation> ReadSchemaMigrationImpactAsync(SystemGraphIdentity predecessor, SystemGraphIdentity consumer,
        string? successorRoot, CancellationToken cancellationToken)
    {
        if (lifecycleImpact is not ISystemGraphChangeReader reader)
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_schema_migration_unavailable");
        var consumerRoot = SystemGraphIds.Definition(consumer.ResourceUid);
        try
        {
            return await reader.CompareWithNeighborhoodsAsync(new(SystemGraphIds.Definition(predecessor.ResourceUid), consumerRoot),
                _ => successorRoot is null ? [consumerRoot] : [consumerRoot, successorRoot], cancellationToken);
        }
        catch (SystemGraphException exception) { throw new BootstrapApprovedPreflightException(SchemaMigrationChanged, exception); }
    }

    private static BootstrapDeclarativePlanAction? ReplacementSchemaMigration(BootstrapDeclarativeExecution execution, BootstrapUnlistApproval approval) =>
        approval.SchemaMigration?.Selection.ApplyRebind == true
            ? execution.ApprovedPlan.Actions.SingleOrDefault(action => action.SchemaMigration?.Selection == approval.SchemaMigration.Selection)
                ?? throw new BootstrapApprovedPreflightException(SchemaMigrationChanged)
            : null;

    private static BootstrapDeclarativePlanAction SchemaMigrationWithdrawal(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction update) =>
        execution.ApprovedPlan.Actions.SingleOrDefault(action => action.Unlist?.SchemaMigration?.Selection == update.SchemaMigration?.Selection
            && action.DependsOn is [var migration] && migration == update.Id)
            ?? throw new BootstrapApprovedPreflightException(SchemaMigrationChanged);

    private static BootstrapSchemaMigrationImpactDelta MigrationDelta(BootstrapUnlistApproval unlist, BootstrapDeclarativePlanAction update)
    {
        if (update is not { SchemaMigration: { } approval, ExpectedRevision: { } revision })
            throw new BootstrapApprovedPreflightException(SchemaMigrationChanged);
        return new(MigrationIdentity(unlist.Target), MigrationIdentity(approval.Selection.Consumer), revision,
            approval.Selection.PreviousPublication.Uid, approval.DefinitionHash, approval.BindingDigest, approval.BeforeImpactDigest,
            approval.ExpectedAfterImpactDigest);
    }

    private static SystemGraphIdentity MigrationIdentity(ResourceLifecycleTarget target) =>
        new(target.Uid, target.Address.ScopeRef, target.Address.Namespace, target.Address.Kind, target.Address.Name);

    private sealed record SchemaMigrationEffect(BootstrapSchemaMigrationImpactDelta Delta, DataSourceOutputSchemaMigrationProof Native,
        SystemGraphIdentity Successor, BootstrapCompositionDependencyRevision DraftRevision, ResourceLifecycleTarget Publication,
        BootstrapCompositionDependencyRevision PublicationRevision)
    {
        internal string SuccessorRoot => SystemGraphIds.Publication(Successor.ResourceUid, Publication.Version!);
    }
}
