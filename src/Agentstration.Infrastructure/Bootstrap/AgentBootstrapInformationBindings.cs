using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Asc.Abstractions;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class AgentBootstrapInformationBindings(KnowledgeBindingService bindings, StoreProfileManagementService profiles,
    IResourceAccessPolicyService access, IAgentKnowledgeBindingValidator validation, IResourceStore resources)
{
    internal static bool HasRequirements(BootstrapResourceDocument resource) =>
        resource.Definition.TryGetProperty("knowledgeRequirements", out _) ||
        resource.Definition.TryGetProperty("privateStoreRequirements", out _);

    internal Task ValidateResolvedAsync(AgentResource agent, CancellationToken ct) =>
        validation.PreviewAsync(agent, agent.ScopeRef!.Value, [], ct);

    internal async Task<AgentResource?> ResolveAsync(BootstrapResourceDocument resource, AgentResource agent,
        AgentResource? existing, BootstrapPlanningContext? planned, CancellationToken ct)
    {
        if (!HasRequirements(resource)) return agent;
        var declared = ResourceManifestSerializer.FromJson<Declaration>(resource.Definition.GetRawText());
        if (agent.Definition.Knowledge.Count != 0 || agent.Definition.PrivateStores.Count != 0
            || declared.KnowledgeRequirements is not { Count: <= 16 }
            || declared.PrivateStoreRequirements is not { Count: <= 16 }
            || !ValidKeys(declared.KnowledgeRequirements.Select(item => item?.Key!))
            || !ValidKeys(declared.PrivateStoreRequirements.Select(item => item?.Key!))
            || declared.KnowledgeRequirements.Sum(item => item.ContextProviders?.Count ?? 0) > RuntimeDeferredToolProtocol.MaximumCalls)
            throw Invalid("definition_invalid");

        var owner = new ScopedResourceAddress(agent.ScopeRef!.Value, agent.Namespace, agent.Kind, agent.Name);
        var shared = new List<RuntimeKnowledgeRequirement>();
        var memory = new List<AgentPrivateStoreRequirement>();
        var pending = false;
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var use in declared.KnowledgeRequirements)
        {
            var resolved = await ResolveKnowledgeAsync(owner, use, planned, ct);
            foreach (var selection in use.Operations ?? [])
                CheckAlias(AgentKnowledgeBindings.ToolAlias(use.Key, selection.Unit, selection.Name));
            if (resolved is null) pending = true;
            else shared.Add(resolved);
        }
        foreach (var use in declared.PrivateStoreRequirements)
        {
            if (use.KnowledgeKey is { } key && !declared.KnowledgeRequirements.Any(item => item.Key == key && item.Binding is not null)
                || !AgentPrivateStoreBindings.ValidPolicy(use.Policy)
                || use.Profile is null || use.Operations is not { Count: <= 32 }
                || use.Operations.Any(operation => operation is null || AscStoreLifecycle.IsOperation(operation.Operation)
                    || operation.Profile == AscStoreLifecycle.Profile) || use.Operations.Distinct().Count() != use.Operations.Count)
                throw Invalid("private_store_invalid");
            foreach (var selected in use.Operations)
                CheckAlias(AgentPrivateStoreBindings.ToolAlias(use.Key, use.KnowledgeKey, selected.Operation));
            SchemaManagementService.ValidatePublicationVersion(use.Version);
            var address = Address(owner, use.Profile, StoreProfileKinds.Definition);
            StoreProfileVersionResource? version = null;
            try { version = (await profiles.GetVersionAsync(address.ScopeRef, address.Namespace, address.Name, use.Version, ct)).Value; }
            catch (StoreException error) when (error.Code is "store_profile_not_found" or "store_profile_version_unavailable"
                && TryPlanned(planned, owner, address, out _))
            { }
            if (version is null)
            {
                if (!TryPlanned(planned, owner, address, out var document)) throw Invalid("profile_version_missing");
                var profile = ResourceManifestSerializer.FromJson<StoreProfileBootstrapResourceHandler.Declaration>(document.Definition.GetRawText());
                if (profile.Publish != use.Version) throw Invalid("profile_version_missing");
                var storage = Address(address, profile.Storage, StorageResourceKinds.Storage);
                var configured = (await resources.GetExactAsync<StorageResource>(storage, ct))?.Value;
                var local = TryPlanned(planned, owner, storage, out var storageDocument)
                    && StoreProfileBootstrapResourceHandler.IsPlannedLocalStorage(storageDocument.Definition);
                var implementation = configured is null ? null
                    : (await StoreProfileBootstrapResourceHandler.PreviewAsync(profiles, address, storage, configured, profile, ct)).Implementation;
                ValidateProfile(use, implementation?.Operations ?? profile.Operations,
                    implementation?.DeletionGuarantee ?? (local
                        ? StoreProfileImplementationResolver.LocalDeletionGuarantee(profile.Operations) : StoreDeletionGuarantee.None),
                    local || implementation is { Extension: null });
                pending = true;
                continue;
            }

            var reference = StoreProfileManagementService.Reference(version);
            var snapshot = (await profiles.ResolveAsync(reference, new(owner.ScopeRef, owner.Address), ct)).Snapshot;
            ValidateProfile(use, snapshot.Implementation.Operations, snapshot.Implementation.DeletionGuarantee,
                snapshot.Implementation.Extension is null);
            var stable = existing?.Definition.PrivateStores.SingleOrDefault(item => item.Key == use.Key)?.BindingUid ?? Guid.NewGuid();
            memory.Add(new(stable, use.Key, new(null, reference, use.Policy), use.Operations, use.KnowledgeKey));
        }
        return pending ? null : agent with { Definition = agent.Definition with { Knowledge = shared, PrivateStores = memory } };

        void CheckAlias(string name)
        {
            if (name.Length > 64 || !aliases.Add(name)) throw Invalid("tool_name_collision");
        }
    }

    private async Task<RuntimeKnowledgeRequirement?> ResolveKnowledgeAsync(ScopedResourceAddress owner, SharedRequirement use,
        BootstrapPlanningContext? planned, CancellationToken ct)
    {
        var operations = use.Operations ?? [];
        var providers = use.ContextProviders ?? [];
        if (use.Description?.Length > 2000 || operations.Count > 64 || providers.Count > 16
            || operations.Any(item => item is null || string.IsNullOrWhiteSpace(item.Unit) || string.IsNullOrWhiteSpace(item.Name))
            || operations.Select(item => (item.Unit, item.Name)).Distinct().Count() != operations.Count || !ValidKeys(providers))
            throw Invalid("knowledge_selection_invalid");
        if (use.Binding is null)
        {
            if (use.Required || use.Version is not null || operations.Count != 0 || providers.Count != 0) throw Invalid("knowledge_binding_required");
            return new(use.Key, false, null, use.Description);
        }
        if (use.Version is null) throw Invalid("knowledge_version_missing");
        SchemaManagementService.ValidatePublicationVersion(use.Version);
        var address = Address(owner, use.Binding, KnowledgeKinds.Binding);
        if (TryPlanned(planned, owner, address, out var document))
        {
            var declared = ResourceManifestSerializer.FromJson<KnowledgeBindingBootstrapResourceHandler.Declaration>(document.Definition.GetRawText());
            if (declared.Version != use.Version || operations.Any(selected => declared.ToolOffers?.Any(offered =>
                offered.Unit == selected.Unit && (offered.Name ?? Normalize(offered.Operation.Operation)) == selected.Name) != true))
                throw Invalid("knowledge_operation_unavailable");
        }

        KnowledgeBindingResource? binding = null;
        try { binding = (await bindings.GetAsync(address, ct)).Value; }
        catch (KnowledgeProjectionException error) when (error.Code == "knowledge_binding_unavailable" && document is not null) { }
        if (binding is null)
        {
            if (providers.Count != 0) throw Invalid("context_provider_unavailable");
            return null;
        }
        var decision = await access.EvaluateAsync(new(binding.Uid, address.ScopeRef, binding.Namespace, binding.Kind, binding.Generation),
            owner.ScopeRef, ResourceAccessAction.Use, ct);
        if (!decision.Allowed) throw Invalid("knowledge_binding_unavailable");
        var (version, readiness) = await bindings.ValidateAsync(binding, ct);
        if (!readiness.CanInstantiate || version.Version != use.Version) throw Invalid("knowledge_version_missing");

        var offer = binding.ToolOfferPublications.SingleOrDefault(item => item.Digest == binding.ActiveToolOffer
            && item.BindingGeneration == binding.Generation && item.Version == binding.Definition.Version);
        // An earlier step may still need to publish the reviewed offer for a retained binding.
        if (offer is null && operations.Count != 0 && document is not null && binding.ActiveToolOffer is null) return null;
        var selections = operations.Select(operation =>
        {
            var selected = offer?.Operations.SingleOrDefault(item => item.UnitKey == operation.Unit && item.Name == operation.Name)
                ?? throw Invalid("knowledge_operation_unavailable");
            if (operation.PinKnowledgeRelease && selected.Contract.Snapshot is not { FollowMajor: true })
                throw Invalid("knowledge_operation_unavailable");
            return new RuntimeKnowledgeOperationSelection(selected.UnitUid, selected.Name)
                { PinKnowledgeRelease = operation.PinKnowledgeRelease };
        }).ToArray();
        var context = providers.Select(name => binding.ContextProviderPublications.Where(item =>
            item.Definition.Name == name && item.BindingGeneration == binding.Generation && item.Version == binding.Definition.Version)
            .MaxBy(item => item.PublishedAt)?.Digest ?? throw Invalid("context_provider_unavailable")).ToArray();
        var exact = binding.Definition.Version;
        return new(use.Key, use.Required, new(address, binding.Uid), use.Description, new(exact.Address, exact.Uid, exact.Digest),
            offer?.Digest, selections, context);
    }

    private static void ValidateProfile(PrivateRequirement use, IReadOnlyList<StoreOperationRequirement> operations,
        StoreDeletionGuarantee removal, bool local)
    {
        if (removal < use.Policy.MinimumRemoval || !use.Operations.All(operations.Contains)
            || !operations.Any(item => item is { Profile: AscStoreLifecycle.Profile, Operation: AscStoreLifecycle.Ensure })
            || local && use.Operations.Any(operation => StoreReadTool.LocalDefinition(operation, operations) is null))
            throw Invalid("private_store_profile_incompatible");
    }

    private static ScopedResourceAddress Address(ScopedResourceAddress owner, ResourceReference reference, string kind) =>
        new(reference.ScopeRef ?? owner.ScopeRef, reference.Namespace ?? owner.Namespace, kind, reference.Name);

    private static bool TryPlanned(BootstrapPlanningContext? planning, ScopedResourceAddress owner, ScopedResourceAddress target,
        out BootstrapResourceDocument document)
    {
        document = null!;
        return planning is not null && target.ScopeRef == owner.ScopeRef
            && planning.TryGetDocument(target.Kind, target.Name, target.Namespace.Value, out document);
    }

    private static bool ValidKeys(IEnumerable<string> keys)
    {
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return keys.All(key => key is { Length: > 0 and <= 64 } && char.IsAsciiLetter(key[0])
            && key.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-') && unique.Add(key));
    }

    private static string Normalize(string value) => string.Concat(value.Select(character =>
        char.IsAsciiLetterOrDigit(character) ? char.ToLowerInvariant(character) : '_'));

    private static InvalidOperationException Invalid(string code) => new($"bootstrap_agent_information_{code}");

    private sealed record Declaration
    {
        public IReadOnlyList<SharedRequirement> KnowledgeRequirements { get; init; } = [];
        public IReadOnlyList<PrivateRequirement> PrivateStoreRequirements { get; init; } = [];
    }
    private sealed record SharedRequirement(string Key, bool Required, ResourceReference? Binding, string? Version,
        string? Description, IReadOnlyList<SelectedOperation>? Operations, IReadOnlyList<string>? ContextProviders);
    private sealed record SelectedOperation(string Unit, string Name, bool PinKnowledgeRelease = false);
    private sealed record PrivateRequirement(string Key, ResourceReference Profile, string Version, StoreBindingPolicy Policy,
        IReadOnlyList<StoreOperationRequirement> Operations, string? KnowledgeKey = null);
}
