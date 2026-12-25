using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Agents;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Packs;

internal sealed class AgentPackInformationBindings(IResourceStore resources, KnowledgeDefinitionService knowledge,
    StoreProfileManagementService profiles, IResourceScopeOperations scopes, AgentPrivateStoreBindings privateBindings)
{
    public async Task<AgentResource> ResolveAsync(PackResourceDocument document, AgentResource agent,
        AgentResource? installed, bool preview, CancellationToken ct)
    {
        var declaration = ResourceManifestSerializer.FromJson<Declaration>(document.Manifest.GetRawText());
        if (agent.Definition.Knowledge.Count != 0 || agent.Definition.PrivateStores.Count != 0)
            throw Invalid("Use named information bindings in a Pack Agent definition.");
        if (declaration.KnowledgeRequirements.Count == 0 && declaration.PrivateStoreRequirements.Count == 0) return agent;
        var scope = scopes.DefaultScopeRef(AgentResourceKinds.Agent);
        var shared = new List<RuntimeKnowledgeRequirement>();
        foreach (var use in declaration.KnowledgeRequirements)
            shared.Add(await KnowledgeAsync(use, scope, preview, ct));
        var privateStores = new List<AgentPrivateStoreRequirement>();
        foreach (var use in declaration.PrivateStoreRequirements)
        {
            if (IsPending(use.Profile, preview)) continue;
            var address = Exact(use.Profile, StoreProfileKinds.Definition);
            var publication = (await profiles.GetVersionAsync(address.ScopeRef, address.Namespace, address.Name, use.Version, ct)).Value;
            var reference = StoreProfileManagementService.Reference(publication);
            var stable = installed?.Definition.PrivateStores.SingleOrDefault(item => item.Key == use.Key)?.BindingUid ?? Guid.NewGuid();
            privateStores.Add(new(stable, use.Key, new(null, reference, use.Policy),
                use.Operations, use.KnowledgeKey));
        }
        try
        {
            _ = await privateBindings.PlanAsync(agent.Uid, agent.Address, privateStores,
                shared.Select(requirement => requirement.Key).ToArray(), scope, [], ct);
        }
        catch (AgentDefinitionValidationException exception)
        {
            throw Invalid(exception.Message);
        }
        return agent with { Definition = agent.Definition with { Knowledge = shared, PrivateStores = privateStores } };
    }

    private async Task<RuntimeKnowledgeRequirement> KnowledgeAsync(SharedRequirement use, ResourceScopeRef consumer, bool preview, CancellationToken ct)
    {
        if (use.Binding is null && !use.Required || IsPending(use.Binding, preview))
            return new(use.Key, use.Required, null, use.Description);
        var address = Exact(use.Binding, KnowledgeKinds.Binding);
        var binding = (await resources.GetExactAsync<KnowledgeBindingResource>(address, ct))?.Value
            ?? throw Invalid("The selected Knowledge binding is unavailable.");
        var version = await knowledge.ResolveAsync(binding.Definition.Version, consumer, ct);
        if (version.Version != use.Version)
            throw Invalid("The Knowledge binding uses a different publication version.");
        var offer = binding.ToolOfferPublications.SingleOrDefault(candidate => candidate.Digest == binding.ActiveToolOffer
            && candidate.BindingGeneration == binding.Generation);
        var operations = use.Operations.Select(operation =>
        {
            var item = offer?.Operations.SingleOrDefault(candidate => candidate.UnitKey == operation.Unit && candidate.Name == operation.Operation)
                ?? throw Invalid("A selected Knowledge operation is unavailable.");
            if (operation.Contract != OperationContract(item.Operation, item.Contract))
                throw Invalid("The selected Knowledge operation has a different portable contract.");
            if (operation.PinKnowledgeRelease && item.Contract.Snapshot is not { FollowMajor: true })
                throw Invalid("Only an approved following Tool can be restricted to its original release.");
            return new RuntimeKnowledgeOperationSelection(item.UnitUid, item.Name)
            { PinKnowledgeRelease = operation.PinKnowledgeRelease };
        }).ToArray();
        var providers = use.ContextProviders.Select(name => binding.ContextProviderPublications
            .Where(item => item.Definition.Name == name.Name && item.BindingGeneration == binding.Generation
                && ProviderContract(version, item) == name.Contract)
            .MaxBy(item => item.PublishedAt)?.Digest ?? throw Invalid("A selected Context Provider is unavailable.")).ToArray();
        return new(use.Key, use.Required, new(address, binding.Uid), use.Description,
            new(binding.Definition.Version.Address, binding.Definition.Version.Uid, binding.Definition.Version.Digest), offer?.Digest, operations, providers);
    }

    private static bool IsPending(ResourceReference? value, bool preview) =>
        preview && value is { ScopeRef: null } && value.Name.StartsWith("binding-", StringComparison.Ordinal);

    private static ScopedResourceAddress Exact(ResourceReference? reference, string kind) =>
        reference?.ScopeRef is { } scope ? new(scope, reference.Namespace ?? ResourceNamespace.Default, kind, reference.Name)
            : throw Invalid("A named information binding requires a scoped local selection.");

    private static PackValidationException Invalid(string message) => new("pack_agent_information_binding_invalid", message);

    internal sealed record Declaration
    {
        public IReadOnlyList<SharedRequirement> KnowledgeRequirements { get; init; } = [];
        public IReadOnlyList<PrivateRequirement> PrivateStoreRequirements { get; init; } = [];
    }
    internal sealed record SharedRequirement(string Key, bool Required, ResourceReference? Binding, string? Version,
        string? Description, IReadOnlyList<SelectedOperation> Operations, IReadOnlyList<SelectedProvider> ContextProviders);
    internal sealed record PrivateRequirement(string Key, ResourceReference? Profile, string Version,
        StoreBindingPolicy Policy, IReadOnlyList<StoreOperationRequirement> Operations, string? KnowledgeKey);
    internal sealed record SelectedOperation(string Unit, string Operation, string Contract)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool PinKnowledgeRelease { get; init; }
    }
    internal sealed record SelectedProvider(string Name, string Contract);

    internal static string OperationContract(StoreOperationRequirement operation, KnowledgeUnitToolContract tool)
    {
        var existing = StorageDigests.Schema(JsonSerializer.SerializeToElement(new
        {
            operation,
            tool.CallerSchema,
            tool.OutputSchema,
            tool.RequiresApproval,
            tool.Execution.Deferred
        }));
        if (tool.Snapshot is not { } policy) return existing;
        // A fixed choice must resolve to another locally reviewed fixed choice. Never export local evidence IDs.
        return StorageDigests.Schema(JsonSerializer.SerializeToElement(new
        {
            existing,
            policy.Name,
            policy.Version,
            policy.Release,
            policy.FollowMajor,
            policy.Current,
            policy.Exact,
            policy.Discovery,
            policy.Members,
            policy.FieldRights,
            fixedSnapshot = policy.FixedSnapshotId is not null,
            fixedArtifact = policy.FixedArtifactId is not null
        }));
    }

    internal static string ProviderContract(KnowledgeVersionResource version, KnowledgeContextProviderPublication provider) =>
        StorageDigests.Schema(JsonSerializer.SerializeToElement(new
        {
            operation = OperationContract(provider.Definition.Operation, provider.Source),
            unit = version.Units.Single(item => item.Uid == provider.Definition.UnitUid).Definition.Key,
            provider.Definition.Arguments,
            provider.Definition.OutputPointer,
            provider.Definition.MaximumBytes
        }));
}
