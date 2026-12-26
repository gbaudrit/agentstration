using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class KnowledgeBindingBootstrapResourceHandler(KnowledgeDefinitionService definitions, KnowledgeBindingService bindings,
    KnowledgeToolOfferService offers, StoreProfileManagementService profiles, IResourceStore resources,
    DataSourceQueryToolService queryTools, IOperationalTopologyProvisioner topology, IRequestContextScopeFactory scopes,
    KnowledgeUnitOperationTools operationTools, DataSourceProfileService sourceProfiles) : IBootstrapResourceHandler
{
    public string Kind => KnowledgeKinds.Binding;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var (owner, declaration) = Read(resource, operation);
        var context = await ResolveQueryReviewContextAsync(declaration, operation, ct);
        using var execution = context is null ? null : BootstrapOperationalScope.Push(scopes, operation.ProfileScope, context);
        var (definition, plannedQueries) = await ResolveAsync(owner, declaration, planning, ct);
        var existing = await resources.GetExactAsync<KnowledgeBindingResource>(owner, ct);
        if (definition is not null)
        {
            var candidate = CreateCandidate(owner, definition);
            var (_, status) = await bindings.ValidateAsync(candidate, ct);
            if (!status.CanInstantiate) throw Invalid("required_unit_missing");
            if (existing is null && declaration.ToolOffers is { } choices)
                _ = ChooseOffers(await offers.PreviewAsync(candidate, plannedQueries, ct), choices);
        }
        if (existing is not null)
        {
            if (definition is null || !Same(existing.Value.Definition, definition)) return new(BootstrapResourceDisposition.Conflict);
            if (declaration.ToolOffers is not null)
            {
                var proposal = await offers.PreviewAsync(existing.Value, plannedQueries, ct);
                var desired = ChooseOffers(proposal, declaration.ToolOffers);
                if (!MatchesOffer(existing.Value, proposal, desired))
                    return new(existing.Value.ActiveToolOffer is null ? BootstrapResourceDisposition.Create : BootstrapResourceDisposition.Conflict);
            }
            planning.Register(Kind, owner.Name, owner.Namespace.Value, resource);
            return new(BootstrapResourceDisposition.Skip);
        }
        planning.Register(Kind, owner.Name, owner.Namespace.Value, resource);
        return definition is null
            ? new(BootstrapResourceDisposition.Create, [new(Kind, owner.Name, BootstrapResourceDisposition.Create,
                declaration.ToolOffers is { Count: > 0 } ? "bootstrap_knowledge_binding_tool_contract_pending"
                    : "bootstrap_resource_dependency_pending")])
            : new(BootstrapResourceDisposition.Create);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var (owner, declaration) = Read(resource, operation);
        var context = await ResolveQueryReviewContextAsync(declaration, operation, ct);
        using var execution = context is null ? null : BootstrapOperationalScope.Push(scopes, operation.ProfileScope, context);
        var (resolved, _) = await ResolveAsync(owner, declaration, null, ct);
        var definition = resolved ?? throw Invalid("dependency_missing");
        var candidate = CreateCandidate(owner, definition);
        var (_, status) = await bindings.ValidateAsync(candidate, ct);
        if (!status.CanInstantiate) throw Invalid("required_unit_missing");
        var existing = await resources.GetExactAsync<KnowledgeBindingResource>(owner, ct);
        if (existing is not null && !Same(existing.Value.Definition, definition))
            return BootstrapResourceApplyResult.Conflict;
        if (existing is null && declaration.ToolOffers is { } pendingOffer)
            _ = ChooseOffers(await offers.PreviewAsync(candidate, ct), pendingOffer);
        var stored = existing ?? await bindings.CreateAsync(new(owner.Name, definition, owner.ScopeRef, owner.Namespace), ct);
        if (declaration.ToolOffers is { } choices)
        {
            var (proposal, desired) = await ReviewOfferAsync(owner, choices, ct);
            if (!MatchesOffer(stored.Value, proposal, desired))
            {
                if (stored.Value.ActiveToolOffer is not null) return BootstrapResourceApplyResult.Conflict;
                await offers.PublishAsync(owner, new(proposal.Digest, desired), stored.ETag, ct);
                return BootstrapResourceApplyResult.Created;
            }
        }
        return existing is null ? BootstrapResourceApplyResult.Created : BootstrapResourceApplyResult.Skipped;
    }

    private async Task<RequestContext?> ResolveQueryReviewContextAsync(Declaration declaration, BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        // A Bootstrap application normally runs in system scope. Query Tool review uses the actor's operational context.
        return operation.ActorPrincipalId is { } actor && declaration.Units.Any(unit => unit.DataSource is not null
            && (unit.PublishedQueryTool is not null || unit.PublishedDiscoveryTool is not null || declaration.ToolOffers is { Count: > 0 }))
            ? await BootstrapOperationalScope.ResolveAsync(operation, actor, topology, ct) : null;
    }

    private async Task<(KnowledgeToolOfferProposal Proposal, IReadOnlyList<KnowledgeToolOfferChoice> Choices)> ReviewOfferAsync(
        ScopedResourceAddress owner, IReadOnlyList<ToolOffer> selections, CancellationToken ct)
    {
        var proposal = await offers.PreviewAsync(owner, ct);
        return (proposal, ChooseOffers(proposal, selections));
    }

    private static KnowledgeToolOfferChoice[] ChooseOffers(KnowledgeToolOfferProposal proposal, IReadOnlyList<ToolOffer> selections) =>
        selections.Select(selection =>
        {
            var chosen = proposal.Operations.SingleOrDefault(operation => operation.UnitKey == selection.Unit && operation.Operation == selection.Operation)
                ?? throw Invalid("offered_operation_unavailable");
            return new KnowledgeToolOfferChoice(chosen.UnitUid, chosen.Operation, selection.Name ?? chosen.Name);
        }).ToArray();

    private static bool MatchesOffer(KnowledgeBindingResource binding, KnowledgeToolOfferProposal proposal,
        IReadOnlyList<KnowledgeToolOfferChoice> choices)
    {
        var active = binding.ToolOfferPublications.SingleOrDefault(item => item.Digest == binding.ActiveToolOffer);
        return active is not null && active.BindingGeneration == proposal.BindingGeneration && active.Version == proposal.Version
            && active.Operations.Count == choices.Count && choices.All(choice => active.Operations.Any(operation => operation.UnitUid == choice.UnitUid
                && operation.Operation == choice.Operation && operation.Name == choice.Name && proposal.Operations.Any(candidate =>
                    candidate.UnitUid == choice.UnitUid && candidate.Operation == choice.Operation
                    && candidate.Contract.MappingDigest == operation.Contract.MappingDigest && candidate.Contract.Source == operation.Contract.Source)));
    }

    private async Task<(KnowledgeBindingDefinition? Definition, IReadOnlyDictionary<Guid, KnowledgeUnitToolContract> PlannedQueries)>
        ResolveAsync(ScopedResourceAddress owner, Declaration declaration, BootstrapPlanningContext? planned, CancellationToken ct)
    {
        var source = Address(owner, declaration.Knowledge, KnowledgeKinds.Knowledge);
        KnowledgeVersionResource? version = null;
        try { version = (await definitions.GetVersionAsync(source, declaration.Version, ct)).Value; }
        catch (KnowledgeProjectionException error) when (planned is not null
            && error.Code is "knowledge_definition_not_found" or "knowledge_version_unavailable")
        { }
        IReadOnlyList<KnowledgeUnitDefinition> units;
        if (version is not null)
            units = version.Units.Select(unit => unit.Definition).ToArray();
        else if (planned is not null && source.ScopeRef == owner.ScopeRef
            && planned.TryGetDocument(source.Kind, source.Name, source.Namespace.Value, out var document)
            && ResourceManifestSerializer.FromJson<KnowledgeDefinitionBootstrapResourceHandler.Declaration>(document.Definition.GetRawText())
                is { Publish: var publication } expected && publication == declaration.Version)
            units = expected.Content.Units;
        else throw Invalid("publication_missing");

        if (units.Any(unit => unit.Required && !declaration.Units.Any(selection => selection.Unit == unit.Key)))
            throw Invalid("required_unit_missing");
        var selected = new List<KnowledgeUnitBinding>(declaration.Units.Count);
        var pending = version is null;
        var plannedQueries = new Dictionary<Guid, KnowledgeUnitToolContract>();
        foreach (var selection in declaration.Units)
        {
            var unit = units.SingleOrDefault(value => value.Key == selection.Unit) ?? throw Invalid("unit_unknown");
            var discovery = new StoreOperationRequirement(KnowledgeToolNames.ListSnapshots);
            if (!selection.Operations.All(item => unit.Requirements.Operations.Contains(item)
                || item == discovery && selection.PublishedDiscoveryTool is not null))
                throw Invalid("operation_unavailable");
            if (selection.StorePolicy is { } policy && (policy.Visibility != StoreVisibility.Shared
                || policy.Isolation > declaration.Policy.Isolation
                || policy.ContextScope is { } context && context != declaration.Policy.ContextScope
                || unit.Requirements.RequiredIsolation is { } isolation && isolation != policy.Isolation
                || policy.MinimumRemoval < unit.Requirements.MinimumRemoval))
                throw Invalid("store_policy_incompatible");
            var unitUid = version?.Units.Single(value => value.Definition.Key == selection.Unit).Uid ?? Guid.Empty;
            if (selection.DataSource is { } dataSource)
            {
                if (!KnowledgeBindingService.SupportsDirectSelection(unit.Requirements, selection.Operations, selection.StorePolicy))
                    throw Invalid("source_incompatible");
                if (declaration.ToolOffers?.Any(offer => offer.Unit == selection.Unit
                    && (!KnowledgeUnitOperationTools.SupportsDirectTool(offer.Operation) || !selection.Operations.Contains(offer.Operation)
                        || offer.Operation.Operation == "query" && selection.PublishedQueryTool is null && !selection.UseDefaultQueryTool)) == true)
                    throw Invalid("offered_operation_unavailable");
                var target = Address(owner, dataSource, DataSourceResourceKinds.DataSource);
                var local = (await resources.GetExactAsync<DataSourceResource>(target, ct))?.Value;
                pending |= MissingDependency(local, target, owner, planned);
                var queryTool = selection.PublishedQueryTool;
                if (selection.UseDefaultQueryTool)
                {
                    if (local is not null)
                    {
                        var query = await resources.GetExactAsync<DataSourceQueryResource>(target with
                        {
                            Kind = DataSourceResourceKinds.DataSourceQuery,
                            Name = DataSourceQueryService.DefaultName(local.Uid)
                        }, ct);
                        if (query is not null && await queryTools.ExposureAsync(query.Value, ct) is { Enabled: true, Tool: { } tool })
                            queryTool = tool;
                    }
                    if (queryTool is null)
                    {
                        var exposure = target with { Kind = DataSourceQueryExposureBootstrapHandler.ResourceKind };
                        if (planned is null || !StoreBootstrapResourceHandler.Planned(planned, exposure, owner.ScopeRef))
                            throw Invalid("default_query_tool_unavailable");
                        pending = true;
                    }
                }
                var sourceReference = local is null ? null : new KnowledgeDataSourceReference(target, local.Uid, local.Generation);
                if (declaration.ToolOffers?.Any(offer => offer.Unit == selection.Unit && offer.Operation.Operation == "acquire") == true)
                {
                    if (target.ScopeRef != owner.ScopeRef) throw Invalid("offered_operation_unavailable");
                    if (sourceReference is null)
                        await ValidatePlannedAcquisitionAsync(target, planned!, ct);
                    else if (await operationTools.DescribeDirectAsync(owner.ScopeRef, sourceReference, null, new("acquire"), ct) is null)
                        throw Invalid("offered_operation_unavailable");
                }
                if (selection.PublishedQueryTool is { } explicitTool)
                {
                    if (sourceReference is null) throw Invalid("offered_operation_unavailable");
                    var operation = new StoreOperationRequirement("query");
                    if (await operationTools.DescribeDirectAsync(owner.ScopeRef, sourceReference, explicitTool, operation, ct) is null)
                    {
                        var exposure = target with { Kind = DataSourceQueryExposureBootstrapHandler.ResourceKind };
                        if (planned is null || !StoreBootstrapResourceHandler.Planned(planned, exposure, owner.ScopeRef)
                            || await operationTools.DescribeForReactivationAsync(owner.ScopeRef, sourceReference, explicitTool, operation, ct)
                                is not { } reactivated)
                            throw Invalid("offered_operation_unavailable");
                        if (version is not null) plannedQueries.Add(unitUid, reactivated);
                    }
                }
                if (selection.PublishedDiscoveryTool is not null && (version is null || sourceReference is null ||
                    !KnowledgeToolNames.OffersDiscovery(version, unit.Key, sourceReference.Uid)))
                    throw Invalid("offered_operation_unavailable");
                if (sourceReference is not null)
                {
                    var choice = new KnowledgeUnitBinding(unitUid, selection.Operations, DataSource: sourceReference,
                        PublishedQueryTool: queryTool)
                    { PublishedDiscoveryTool = selection.PublishedDiscoveryTool };
                    if (choice.PublishedDiscoveryTool is not null)
                    {
                        var candidate = CreateCandidate(owner, new(KnowledgeDefinitionService.Reference(version!), declaration.Policy, [choice]));
                        if (await operationTools.DescribeAsync(candidate, choice, discovery, ct) is null)
                            throw Invalid("offered_operation_unavailable");
                    }
                    selected.Add(choice);
                }
            }
            else if (selection.ExistingStore is { } existingStore)
            {
                var target = Address(owner, existingStore, StoreResourceKinds.Store);
                var local = (await resources.GetExactAsync<StoreResource>(target, ct))?.Value;
                pending |= MissingDependency(local, target, owner, planned);
                if (planned is not null && target.ScopeRef == owner.ScopeRef
                    && planned.TryGetDocument(target.Kind, target.Name, target.Namespace.Value, out var storeDocument)
                    && local?.Status.ProvisioningState != ProvisioningState.Succeeded)
                {
                    await ValidatePlannedBorrowAsync(storeDocument, target.ScopeRef, selection,
                        declaration.ToolOffers?.Where(offer => offer.Unit == selection.Unit).Select(offer => offer.Operation).ToArray() ?? [],
                        planned, ct);
                    pending = true;
                }
                else if (local is not null)
                {
                    if (planned is not null && local.Status.ProvisioningState == ProvisioningState.Succeeded)
                    {
                        if (!local.Definition.Enabled || !KnowledgeBindingService.CanBorrow(selection.StorePolicy!, local.Provisioning?.Policy))
                            throw Invalid("store_policy_incompatible");
                        if (local.Definition.ProfileVersion is not { } exact) throw Invalid("profile_version_missing");
                        var adopted = await profiles.ResolveAsync(exact, new(owner.ScopeRef, owner.Address), ct);
                        ValidateBorrowOperations(selection,
                            declaration.ToolOffers?.Where(offer => offer.Unit == selection.Unit).Select(offer => offer.Operation).ToArray() ?? [],
                            adopted.Snapshot.Implementation.Operations, adopted.Snapshot.Implementation.Extension is null);
                    }
                    selected.Add(new(unitUid, selection.Operations, ExistingStore: new(target, local.Uid), StorePolicy: selection.StorePolicy));
                }
            }
            else
            {
                var target = Address(owner, selection.StoreProfile!.Definition, StoreProfileKinds.Definition);
                StoreProfileVersionResource? local = null;
                try { local = (await profiles.GetVersionAsync(target.ScopeRef, target.Namespace, target.Name, selection.StoreProfile.Version, ct)).Value; }
                catch (StoreException error) when (planned is not null
                    && error.Code is "store_profile_not_found" or "store_profile_version_unavailable")
                { }
                if (local is null && planned is not null && target.ScopeRef == owner.ScopeRef
                    && planned.TryGetDocument(target.Kind, target.Name, target.Namespace.Value, out var profileDocument)
                    && ResourceManifestSerializer.FromJson<StoreProfileBootstrapResourceHandler.Declaration>(profileDocument.Definition.GetRawText())
                        is { Publish: var profileVersion } profile && profileVersion == selection.StoreProfile.Version)
                {
                    if (!selection.Operations.All(profile.Operations.Contains)
                        || !profile.Operations.Any(operation => operation is { Profile: "asc.store/1", Operation: "store.ensure" }))
                        throw Invalid("profile_capability_unavailable");
                    var minimum = selection.StorePolicy!.MinimumRemoval;
                    var checkLocalOffer = declaration.ToolOffers?.Any(offer =>
                        offer.Unit == selection.Unit && StoreReadTool.LocalDefinition(offer.Operation, profile.Operations) is null) == true;
                    if (checkLocalOffer || minimum != StoreDeletionGuarantee.None)
                    {
                        var storage = Address(target, profile.Storage, StorageResourceKinds.Storage);
                        var configured = (await resources.GetExactAsync<StorageResource>(storage, ct))?.Value;
                        var plannedLocal = configured is null && storage.ScopeRef == owner.ScopeRef
                            && planned.TryGetDocument(storage.Kind, storage.Name, storage.Namespace.Value, out var storageDocument)
                            && StoreProfileBootstrapResourceHandler.IsPlannedLocalStorage(storageDocument.Definition);
                        var implementation = configured is null ? null
                            : (await StoreProfileBootstrapResourceHandler.PreviewAsync(profiles, target, storage, configured, profile, ct)).Implementation;
                        if (checkLocalOffer && (plannedLocal || implementation is { Extension: null }))
                            throw Invalid("offered_operation_unavailable");
                        var guarantee = implementation?.DeletionGuarantee
                            ?? (plannedLocal ? StoreProfileImplementationResolver.LocalDeletionGuarantee(profile.Operations)
                                : StoreDeletionGuarantee.None);
                        if (guarantee < minimum) throw Invalid("profile_capability_unavailable");
                    }
                    pending = true;
                    continue;
                }
                if (local is null) throw Invalid("profile_version_missing");
                if (!selection.Operations.All(local.Snapshot.Implementation.Operations.Contains)
                    || !local.Snapshot.Implementation.Operations.Any(operation => operation is { Profile: "asc.store/1", Operation: "store.ensure" })
                    || local.Snapshot.Implementation.DeletionGuarantee < selection.StorePolicy!.MinimumRemoval)
                    throw Invalid("profile_capability_unavailable");
                if (local.Snapshot.Implementation.Extension is null
                    && declaration.ToolOffers?.Any(offer => offer.Unit == selection.Unit
                        && StoreReadTool.LocalDefinition(offer.Operation, local.Snapshot.Implementation.Operations) is null) == true)
                    throw Invalid("offered_operation_unavailable");
                selected.Add(new(unitUid, selection.Operations, StoreProfile: StoreProfileManagementService.Reference(local), StorePolicy: selection.StorePolicy));
            }
        }
        return (pending ? null : new(KnowledgeDefinitionService.Reference(version!), declaration.Policy, selected), plannedQueries);
    }

    private async Task ValidatePlannedAcquisitionAsync(ScopedResourceAddress target, BootstrapPlanningContext planning, CancellationToken ct)
    {
        if (!planning.TryGetDocument(target.Kind, target.Name, target.Namespace.Value, out var document))
            throw Invalid("dependency_missing");
        var source = ResourceManifestSerializer.FromJson<DataSourceProperties>(document.Definition.GetRawText());
        if (!source.Enabled) throw Invalid("offered_operation_unavailable");
        if (source.Profile is not { } reference) return;

        DataSourceProfileProperties definition;
        if ((reference.ScopeRef ?? target.ScopeRef) == target.ScopeRef
            && planning.TryGetDocument(DataSourceResourceKinds.DataSourceProfile, reference.Name,
                (reference.Namespace ?? target.Namespace).Value, out var profile))
            definition = ResourceManifestSerializer.FromJson<DataSourceProfileProperties>(profile.Definition.GetRawText());
        else
            definition = (await sourceProfiles.ResolveActiveAsync(target.ScopeRef, target.Namespace, reference, ct)).Definition;
        if (!definition.Enabled || definition.DiscoveryFlow is not null
            || DataSourceProfileService.ValidateConfiguration(definition.ConfigurationSchema, source.Configuration).Count != 0)
            throw Invalid("offered_operation_unavailable");
    }

    private async Task ValidatePlannedBorrowAsync(BootstrapResourceDocument store, ResourceScopeRef scope, UnitDeclaration selection,
        IReadOnlyList<StoreOperationRequirement> offered, BootstrapPlanningContext planned, CancellationToken ct)
    {
        if (!KnowledgeBindingService.CanBorrow(selection.StorePolicy!, null))
            throw Invalid("store_policy_incompatible");
        IReadOnlyList<StoreOperationRequirement> operations;
        bool local;
        if (StoreBootstrapResourceHandler.PlannedProfile(store, scope) is not { } profile)
        {
            if (await StoreBootstrapResourceHandler.PlannedInlineOperationsAsync(store, scope, planned, resources, profiles, ct) is not { } inline)
                return;
            (operations, local) = inline;
        }
        else
        {
            try
            {
                var reference = (await profiles.GetVersionAsync(profile.Address.ScopeRef, profile.Address.Namespace, profile.Address.Name, profile.Version, ct)).Value;
                operations = reference.Snapshot.Implementation.Operations;
                local = reference.Snapshot.Implementation.Extension is null;
            }
            catch (StoreException error) when (error.Code is "store_profile_not_found" or "store_profile_version_unavailable")
            {
                if (profile.Address.ScopeRef != scope || !planned.TryGetDocument(profile.Address.Kind, profile.Address.Name,
                        profile.Address.Namespace.Value, out var document)
                    || ResourceManifestSerializer.FromJson<StoreProfileBootstrapResourceHandler.Declaration>(document.Definition.GetRawText())
                        is not { Publish: var publication } declaration || publication != profile.Version)
                    throw Invalid("profile_version_missing");
                operations = declaration.Operations;
                var address = Address(profile.Address, declaration.Storage, StorageResourceKinds.Storage);
                var configured = (await resources.GetExactAsync<StorageResource>(address, ct))?.Value;
                local = configured is not null
                    ? (await StoreProfileBootstrapResourceHandler.PreviewAsync(profiles, profile.Address, address, configured, declaration, ct)).Implementation.Extension is null
                    : address.ScopeRef == scope && planned.TryGetDocument(address.Kind, address.Name, address.Namespace.Value, out var storage)
                        && StoreProfileBootstrapResourceHandler.IsPlannedLocalStorage(storage.Definition);
            }
        }
        ValidateBorrowOperations(selection, offered, operations, local);
    }

    private static void ValidateBorrowOperations(UnitDeclaration selection, IReadOnlyList<StoreOperationRequirement> offered,
        IReadOnlyList<StoreOperationRequirement> operations, bool local)
    {
        if (!selection.Operations.All(operations.Contains)) throw Invalid("profile_capability_unavailable");
        if (local && offered.Any(operation => StoreReadTool.LocalDefinition(operation, operations) is null))
            throw Invalid("offered_operation_unavailable");
    }

    private static bool MissingDependency(Resource? actual, ScopedResourceAddress target, ScopedResourceAddress owner,
        BootstrapPlanningContext? planned)
    {
        if (actual is not null) return false;
        if (planned is not null && StoreBootstrapResourceHandler.Planned(planned, target, owner.ScopeRef)) return true;
        throw Invalid("dependency_missing");
    }

    private static (ScopedResourceAddress, Declaration) Read(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation)
    {
        var value = ResourceManifestSerializer.FromJson<Declaration>(resource.Definition.GetRawText());
        if (value is not { Knowledge: not null, Policy.Visibility: StoreVisibility.Shared, Units.Count: <= 64 }
            || value.Units.Select(unit => unit.Unit).Distinct(StringComparer.Ordinal).Count() != value.Units.Count
            || value.Units.Any(unit => string.IsNullOrWhiteSpace(unit.Unit) || unit.Operations is null
                || (unit.DataSource is null ? 0 : 1) + (unit.ExistingStore is null ? 0 : 1) + (unit.StoreProfile is null ? 0 : 1) != 1
                || (unit.DataSource is null) != (unit.StorePolicy is not null)
                || (unit.PublishedDiscoveryTool is not null) != unit.Operations.Contains(new StoreOperationRequirement(KnowledgeToolNames.ListSnapshots))
                || unit.PublishedDiscoveryTool is not null && (unit.DataSource is null || unit.PublishedDiscoveryTool == unit.PublishedQueryTool)
                || unit.UseDefaultQueryTool && (unit.DataSource is null || unit.PublishedQueryTool is not null
                    || !unit.Operations.Contains(new StoreOperationRequirement("query")))))
            throw Invalid("definition_invalid");
        SchemaManagementService.ValidatePublicationVersion(value.Version);
        foreach (var unit in value.Units)
            if (unit.StoreProfile is { } profile) SchemaManagementService.ValidatePublicationVersion(profile.Version);
        if (value.ToolOffers is { } offers && (offers.Count > 64
            || offers.Any(item => item?.Operation?.Operation is null)
            || offers.Select(item => (item.Unit, item.Operation)).Distinct().Count() != offers.Count
            || offers.Any(item => !value.Units.Any(unit => unit.Unit == item.Unit && unit.Operations.Contains(item.Operation)))))
            throw Invalid("offered_operation_unavailable");
        if (value.ToolOffers is { } selection && !KnowledgeToolNames.ValidSelection(selection.Select(item =>
            (item.Unit, item.Name ?? KnowledgeToolNames.Normalize(item.Operation.Operation)))))
            throw Invalid("offered_name_invalid");
        var owner = new ScopedResourceAddress(DataSourceProfileBootstrapResourceHandler.TargetScope(operation),
            resource.Metadata.Namespace, KnowledgeKinds.Binding, resource.Metadata.Name);
        return (owner, value);
    }

    private static KnowledgeBindingResource CreateCandidate(ScopedResourceAddress owner, KnowledgeBindingDefinition definition) =>
        new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = owner.Kind,
            ScopeRef = owner.ScopeRef,
            Metadata = new() { Name = owner.Name, Namespace = owner.Namespace },
            Definition = definition
        };

    private static ScopedResourceAddress Address(ScopedResourceAddress owner, ResourceReference target, string kind) =>
        new(target.ScopeRef ?? owner.ScopeRef, target.Namespace ?? owner.Namespace, kind, target.Name);

    private static bool Same(KnowledgeBindingDefinition first, KnowledgeBindingDefinition second) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(first), JsonSerializer.SerializeToElement(second));

    private static InvalidOperationException Invalid(string code) => new($"bootstrap_knowledge_binding_{code}");

    internal sealed record Declaration(ResourceReference Knowledge, string Version, StoreBindingPolicy Policy, IReadOnlyList<UnitDeclaration> Units,
        IReadOnlyList<ToolOffer>? ToolOffers = null);
    internal sealed record ToolOffer(string Unit, StoreOperationRequirement Operation, string? Name = null);
    internal sealed record Profile(ResourceReference Definition, string Version);
    internal sealed record UnitDeclaration(string Unit, IReadOnlyList<StoreOperationRequirement> Operations, ResourceReference? DataSource = null,
        ResourceReference? ExistingStore = null, Profile? StoreProfile = null, StoreBindingPolicy? StorePolicy = null,
        ResourceReference? PublishedQueryTool = null, bool UseDefaultQueryTool = false, ResourceReference? PublishedDiscoveryTool = null);
}
