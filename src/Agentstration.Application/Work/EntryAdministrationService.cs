using Agentstration.Resources;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Application.Work;

public interface IWorkplaceContext
{
    WorkspaceId WorkspaceId { get; }
    Guid PrincipalId { get; }
}

public interface IEntryTargetResolver
{
    Task<EntryResolvedTarget> ResolveAsync(EntryDraft draft, CancellationToken cancellationToken);
    Task<IReadOnlyList<EntryDependency>> GetDependenciesAsync(WorkspaceId workspaceId, EntryId entryId, CancellationToken cancellationToken);
}

public sealed record EntryValidationResult(IReadOnlyList<EntryValidationIssue> Issues)
{
    public bool IsValid => Issues.Count == 0;
}

public sealed record EntryValidationIssue(string Code, string Message);

public sealed class EntryAdministrationService(
    IWorkplaceRepository repository,
    IEntryTargetResolver targetResolver,
    WorkplaceService workplace,
    TimeProvider timeProvider,
    IWorkplaceContext context,
    IResourceGovernanceContext? governance = null)
{
    public Task<IReadOnlyList<EntryDraft>> ListAsync(CancellationToken cancellationToken) => ListAsync(context.WorkspaceId, cancellationToken);
    public Task<IReadOnlyList<EntryDraft>> ListAsync(WorkspaceId workspaceId, CancellationToken cancellationToken) => repository.ListEntryDraftsAsync(workspaceId, cancellationToken);

    public Task<EntryDraft> GetAsync(EntryId id, CancellationToken cancellationToken) => GetAsync(context.WorkspaceId, id, cancellationToken);

    public async Task<EntryDraft> GetAsync(WorkspaceId workspaceId, EntryId id, CancellationToken cancellationToken) =>
        await repository.GetEntryDraftAsync(workspaceId, id, cancellationToken)
        ?? throw new KeyNotFoundException($"Entry draft '{id}' was not found.");

    public Task<EntryDraft> SaveAsync(EntryDraft draft, CancellationToken cancellationToken) => SaveAsync(draft, null, enforceRevision: false, cancellationToken);

    public Task<EntryDraft> SaveIfRevisionAsync(EntryDraft draft, long? expectedRevision, CancellationToken cancellationToken) =>
        SaveAsync(draft, expectedRevision, enforceRevision: true, cancellationToken);

    private async Task<EntryDraft> SaveAsync(EntryDraft draft, long? expectedRevision, bool enforceRevision, CancellationToken cancellationToken)
    {
        if (draft.WorkspaceId != context.WorkspaceId)
            throw new WorkValidationException("entry_workspace_mismatch", "An Entry draft must be saved in the current Workspace.");
        WorkplaceValidation.Validate(draft);
        var current = await repository.GetEntryDraftAsync(draft.WorkspaceId, draft.Id, cancellationToken);
        if (enforceRevision && current?.Revision != expectedRevision)
            throw new WorkValidationException("entry_revision_conflict", "The Entry changed since the proposal was verified.");
        var address = new ScopedResourceAddress(ResourceScopeRef.Workspace(draft.WorkspaceId.Value), draft.Id.Namespace,
            EntryResourceKinds.Entry, draft.Name);
        var authority = governance?.CurrentFor(address);
        var appliedBy = current is null
            ? governance?.GetBootstrapApplication(address)
            : current.AppliedBy;
        var saved = draft with
        {
            Revision = current is null ? 1 : checked(current.Revision + 1),
            UpdatedAt = timeProvider.GetUtcNow(),
            PublishedBinding = current?.PublishedBinding,
            AppliedBy = appliedBy,
            Origin = authority?.ManagedBy?.Kind == ResourceManagementAuthorityKind.PackInstallation
                ? authority.Origin : current?.Origin
        };
        if (enforceRevision || (current is null && appliedBy is not null))
            await repository.UpsertEntryDraftAsync(saved, expectedRevision, cancellationToken);
        else await repository.UpsertEntryDraftAsync(saved, cancellationToken);
        if (current is null && appliedBy is not null)
            governance?.ObserveBootstrapCreation(ResourceScopeRef.Workspace(saved.WorkspaceId.Value), saved.Id.Namespace,
                EntryResourceKinds.Entry, saved.Name, null);
        return saved;
    }

    public async Task<EntryValidationResult> ValidateAsync(WorkspaceId workspaceId, EntryId id, CancellationToken cancellationToken)
    {
        try
        {
            var draft = await GetAsync(workspaceId, id, cancellationToken);
            WorkplaceValidation.Validate(draft);
            _ = await targetResolver.ResolveAsync(draft, cancellationToken);
            return new EntryValidationResult([]);
        }
        catch (WorkValidationException exception)
        {
            return new EntryValidationResult([new EntryValidationIssue(exception.Code, exception.Message)]);
        }
        catch (KeyNotFoundException exception)
        {
            return new EntryValidationResult([new EntryValidationIssue("entry_target_not_found", exception.Message)]);
        }
    }

    public Task<EntryValidationResult> ValidateAsync(EntryId id, CancellationToken cancellationToken) => ValidateAsync(context.WorkspaceId, id, cancellationToken);

    public Task<EntryResource> PublishAsync(WorkspaceId workspaceId, EntryId id, CancellationToken cancellationToken) =>
        PublishAsync(workspaceId, id, reuseEquivalent: false, cancellationToken);

    public async Task<EntryResource> PublishAsync(WorkspaceId workspaceId, EntryId id, bool reuseEquivalent, CancellationToken cancellationToken)
    {
        var draft = await GetAsync(workspaceId, id, cancellationToken);
        WorkplaceValidation.Validate(draft);
        var resolved = await targetResolver.ResolveAsync(draft, cancellationToken);
        var previous = await repository.GetEntryAsync(workspaceId, id, cancellationToken);
        if (reuseEquivalent && previous is not null && previous.ResolvedTarget == resolved &&
            previous.DisplayName == draft.DisplayName && previous.Description == draft.Description &&
            System.Text.Json.JsonSerializer.Serialize(previous.Exposure) == System.Text.Json.JsonSerializer.Serialize(draft.Exposure) &&
            System.Text.Json.JsonSerializer.Serialize(previous.Presentation) == System.Text.Json.JsonSerializer.Serialize(draft.Presentation) &&
            System.Text.Json.JsonSerializer.Serialize(previous.Behavior) == System.Text.Json.JsonSerializer.Serialize(draft.Behavior))
        {
            await repository.UpsertEntryDraftAsync(draft with { PublishedBinding = draft.Binding }, cancellationToken);
            return previous;
        }
        var published = new EntryResource
        {
            WorkspaceId = draft.WorkspaceId,
            Id = draft.Id,
            Name = draft.Name,
            Type = draft.Type,
            ApiVersion = draft.ApiVersion,
            DisplayName = draft.DisplayName,
            Description = draft.Description,
            Presentation = draft.Presentation,
            Exposure = draft.Exposure,
            ResolvedTarget = resolved,
            AppliedBy = draft.AppliedBy,
            Origin = draft.Origin,
            Behavior = draft.Behavior,
            Version = previous is null ? 1 : checked(previous.Version + 1),
            PublishedAt = timeProvider.GetUtcNow()
        };
        WorkplaceValidation.Validate(published);
        await repository.UpsertEntryAsync(published, cancellationToken);
        await repository.UpsertEntryDraftAsync(draft with { PublishedBinding = draft.Binding }, cancellationToken);
        return published;
    }

    public Task<EntryResource> PublishAsync(EntryId id, CancellationToken cancellationToken) => PublishAsync(context.WorkspaceId, id, cancellationToken);

    public Task<IReadOnlyList<EntryDependency>> GetDependenciesAsync(WorkspaceId workspaceId, EntryId id, CancellationToken cancellationToken) =>
        targetResolver.GetDependenciesAsync(workspaceId, id, cancellationToken);

    public Task<IReadOnlyList<EntryDependency>> GetDependenciesAsync(EntryId id, CancellationToken cancellationToken) => GetDependenciesAsync(context.WorkspaceId, id, cancellationToken);

    public Task DeleteAsync(WorkspaceId workspaceId, EntryId id, CancellationToken cancellationToken) =>
        DeleteAsync(workspaceId, id, removeDashboardReferences: false, closeInteractions: false, cancellationToken);

    public Task DeleteAsync(EntryId id, bool removeDashboardReferences, bool closeInteractions, CancellationToken cancellationToken) =>
        DeleteAsync(context.WorkspaceId, id, removeDashboardReferences, closeInteractions, cancellationToken);

    public async Task DeleteAsync(
        WorkspaceId workspaceId,
        EntryId id,
        bool removeDashboardReferences,
        bool closeInteractions,
        CancellationToken cancellationToken)
    {
        _ = await repository.GetEntryDraftAsync(workspaceId, id, cancellationToken)
            ?? throw new KeyNotFoundException($"Entry draft '{id}' was not found.");
        var exposedBy = new List<string>();
        var draftedBy = new List<string>();
        exposedBy.AddRange((await repository.ListDashboardsAsync(workspaceId, cancellationToken))
                .Where(dashboard => dashboard.Entries.Any(reference => reference.EntryResourceId == id))
                .Select(dashboard => dashboard.Name));
        draftedBy.AddRange((await repository.ListDashboardDraftsAsync(workspaceId, cancellationToken))
                .Where(dashboard => dashboard.Entries.Any(reference => reference.EntryResourceId == id))
                .Select(dashboard => dashboard.Name));
        if ((exposedBy.Count > 0 || draftedBy.Count > 0) && !removeDashboardReferences)
            throw new WorkValidationException("entry_in_use", $"Entry '{id}' is referenced by a Workplace Dashboard.");
        var interactions = await repository.ListEntryInteractionsForAdministrationAsync(workspaceId, id, cancellationToken);
        if (interactions.Any(value => value.OwnerPrincipalId != context.PrincipalId))
            throw new WorkValidationException(
                "entry_has_foreign_owned_interactions",
                $"Entry '{id}' has conversations owned by another principal and cannot be deleted without an explicit ownership override.");
        var busy = interactions.Where(value => value.Status is InteractionStatus.Processing or InteractionStatus.WaitingForUser).ToArray();
        if (busy.Length > 0 && !closeInteractions)
            throw new WorkValidationException("entry_interactions_active", $"Entry '{id}' has {busy.Length} active interaction(s) and cannot be deleted.");
        if (interactions.Any(value => value.Status != InteractionStatus.Closed) && !closeInteractions)
            throw new WorkValidationException("entry_in_use", $"Entry '{id}' has durable interactions and cannot be deleted without closing them.");
        if (removeDashboardReferences)
        {
            var now = timeProvider.GetUtcNow();
            foreach (var dashboard in await repository.ListDashboardsAsync(workspaceId, cancellationToken))
            {
                if (!dashboard.Entries.Any(reference => reference.EntryResourceId == id)) continue;
                await repository.UpsertDashboardAsync(dashboard with { Entries = dashboard.Entries.Where(reference => reference.EntryResourceId != id).ToArray(), Version = checked(dashboard.Version + 1), PublishedAt = now }, cancellationToken);
            }
            foreach (var dashboard in await repository.ListDashboardDraftsAsync(workspaceId, cancellationToken))
            {
                if (!dashboard.Entries.Any(reference => reference.EntryResourceId == id)) continue;
                await repository.UpsertDashboardDraftAsync(dashboard with { Entries = dashboard.Entries.Where(reference => reference.EntryResourceId != id).ToArray(), Revision = checked(dashboard.Revision + 1), UpdatedAt = now }, cancellationToken);
            }
        }
        if (closeInteractions)
        {
            foreach (var interaction in interactions.Where(value => value.Status != InteractionStatus.Closed))
            {
                if (interaction.Status == InteractionStatus.Processing && interaction.TaskId is not null)
                {
                    try
                    {
                        await workplace.CancelTaskAsync(workspaceId, interaction.TaskId.Value, cancellationToken);
                    }
                    catch (WorkTransitionException exception) when (exception.Code == "cancel_not_allowed")
                    {
                        // The task became terminal concurrently; closing its retained interaction is still safe.
                    }
                    catch (KeyNotFoundException)
                    {
                        // A legacy or partially cleaned interaction can outlive its task.
                    }
                }

                var now = timeProvider.GetUtcNow();
                foreach (var action in (await repository.ListPendingActionsAsync(workspaceId, interaction.Id, cancellationToken))
                             .Where(value => value.Status == PendingActionStatus.Pending))
                {
                    await repository.SavePendingActionAsync(action with
                    {
                        Status = PendingActionStatus.Cancelled,
                        ResolvedAt = now,
                        Version = checked(action.Version + 1)
                    }, action.Version, cancellationToken);
                }

                var current = await repository.GetInteractionForProjectionAsync(workspaceId, interaction.Id, cancellationToken);
                if (current is null || current.Status == InteractionStatus.Closed) continue;
                await repository.SaveInteractionAsync(current with
                {
                    Status = InteractionStatus.Closed,
                    PendingActionId = null,
                    ClosedReason = "entry_uninstalled",
                    LastActivityAt = now,
                    Version = checked(current.Version + 1)
                }, current.Version, cancellationToken);
            }
        }
        await repository.DeleteEntryAsync(workspaceId, id, cancellationToken);
        await repository.DeleteEntryDraftAsync(workspaceId, id, cancellationToken);
    }
}
