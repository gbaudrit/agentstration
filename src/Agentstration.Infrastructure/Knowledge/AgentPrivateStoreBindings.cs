using Agentstration.Agents;
using Agentstration.Asc.Abstractions;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Knowledge;

internal sealed record PlannedPrivateStoreTool(string Alias, StoreToolContract Contract);
internal sealed record PlannedPrivateStore(AgentPrivateStoreRequirement Requirement, IReadOnlyList<PlannedPrivateStoreTool> Tools);

internal sealed class AgentPrivateStoreBindings(StoreProfileManagementService profiles, StoreService stores,
    IResourceAccessPolicyService access, StoreBoundToolInvoker tools)
{
    internal async Task<IReadOnlyList<PlannedPrivateStore>> PlanAsync(Guid agentUid, ResourceAddress agent,
        IReadOnlyList<AgentPrivateStoreRequirement> requirements, IReadOnlyList<string> knowledgeKeys, ResourceScopeRef consumer,
        IReadOnlyCollection<string> independentAliases, CancellationToken ct)
    {
        var known = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = new HashSet<string>(independentAliases, StringComparer.OrdinalIgnoreCase);
        var result = new List<PlannedPrivateStore>();
        foreach (var requirement in requirements)
        {
            if (requirement is null || requirement.BindingUid == Guid.Empty || !known.Add(requirement.BindingUid)
                || !ValidName(requirement.Key) || !keys.Add(requirement.Key)
                || requirement.KnowledgeKey is { } knowledge && !knowledgeKeys.Contains(knowledge, StringComparer.Ordinal)
                || requirement.Target is null || !ValidPolicy(requirement.Target.Policy)
                || (requirement.Target.Profile is null) == (requirement.Target.Existing is null)
                || requirement.Operations is not { Count: <= 32 }
                || requirement.Operations.Any(operation => operation is null || AscStoreLifecycle.IsOperation(operation.Operation)
                    || operation.Profile == AscStoreLifecycle.Profile) || requirement.Operations.Distinct().Count() != requirement.Operations.Count)
                throw Invalid();
            var resolution = new StorageResolutionContext(consumer, agent);
            try
            {
                var exact = requirement.Target.Profile ?? await ResolveBorrowedAsync(requirement, agentUid, consumer, ct);
                var profile = (await profiles.ResolveAsync(exact, resolution, ct)).Snapshot;
                var policy = requirement.Target.Policy;
                if (requirement.ExpectedModelDigest is { } model && profile.ExpectedModel?.DefinitionHash != model
                    || !SupportsProfile(profile, policy, requirement.Operations, provision: requirement.Target.Existing is null))
                    throw Invalid();
                var operations = new List<PlannedPrivateStoreTool>();
                foreach (var operation in requirement.Operations)
                {
                    var alias = ToolAlias(requirement.Key, requirement.KnowledgeKey, operation.Operation);
                    if (!ValidName(alias) || !aliases.Add(alias))
                        throw new AgentDefinitionValidationException("agent_tool_name_collision",
                            "A private Store Tool name conflicts with another callable Tool or exceeds its length limit.");
                    operations.Add(new(alias, await tools.DescribeAsync(exact, operation, resolution, ct)));
                }
                result.Add(new(requirement, operations));
            }
            catch (Exception exception) when (exception is StoreException or StorageException or ToolResolutionException)
            { throw Invalid(); }
        }
        return result;
    }

    private async Task<StoreProfileVersionReference> ResolveBorrowedAsync(AgentPrivateStoreRequirement requirement, Guid agentUid,
        ResourceScopeRef consumer, CancellationToken ct)
    {
        var borrowed = requirement.Target.Existing!;
        if (borrowed.Address.Kind != StoreResourceKinds.Store || borrowed.Uid == Guid.Empty || agentUid == Guid.Empty
            || requirement.Target.Policy.MinimumRemoval != StoreDeletionGuarantee.None || requirement.Target.Policy.RetireOnExpiry)
            throw Invalid();
        var store = (await stores.GetAsync(borrowed.Address.ScopeRef, borrowed.Address.Namespace, borrowed.Address.Name, ct)).Value;
        var adopted = store.Provisioning?.Policy;
        var expected = requirement.Target.Policy;
        if (store.Uid != borrowed.Uid || store.Status.ProvisioningState != ProvisioningState.Succeeded || !store.Definition.Enabled
            || store.Definition.ProfileVersion is not { } exact || adopted is not { Visibility: StoreVisibility.Private }
            || adopted.Isolation != expected.Isolation || adopted.Lifetime != expected.Lifetime || adopted.ContextScope != expected.ContextScope
            || store.Provisioning?.ResolutionKey?.FunctionalOwner != new InstanceOwner(AgentResourceKinds.Agent, agentUid))
            throw Invalid();
        var decision = await access.EvaluateAsync(new(store.Uid, borrowed.Address.ScopeRef, store.Namespace, store.Kind, store.Generation),
            consumer, ResourceAccessAction.Use, ct);
        return decision.Allowed ? exact : throw Invalid();
    }

    internal static bool SupportsProfile(StoreProfileSnapshot profile, StoreBindingPolicy policy,
        IReadOnlyList<StoreOperationRequirement> operations, bool provision) =>
        profile.Implementation.DeletionGuarantee >= policy.MinimumRemoval
        && (!provision || profile.Implementation.Operations.Any(operation =>
            operation is { Profile: AscStoreLifecycle.Profile, Operation: AscStoreLifecycle.Ensure }))
        && operations.All(profile.Implementation.Operations.Contains);

    internal static bool ValidPolicy(StoreBindingPolicy policy) => policy is { Visibility: StoreVisibility.Private }
        && Enum.IsDefined(policy.Lifetime) && Enum.IsDefined(policy.Isolation) && Enum.IsDefined(policy.MinimumRemoval)
        && (policy.Lifetime == StoreLifetime.Contextual) == (policy.ContextScope is not null)
        && (policy.ContextScope is null || Enum.IsDefined(policy.ContextScope.Value))
        && (!policy.RetireOnExpiry || policy.RetainUntil is not null && policy.MinimumRemoval != StoreDeletionGuarantee.None);

    internal static string ToolAlias(string requirement, string? knowledge, string operation)
    {
        var qualified = knowledge is null ? requirement : $"{knowledge}_{requirement}";
        return $"{qualified}_{Canonical(operation)}";
    }

    private static string Canonical(string value) => string.Concat(value.Select(character =>
        char.IsAsciiLetterOrDigit(character) ? char.ToLowerInvariant(character) : '_'));

    private static bool ValidName(string value) => value is { Length: > 0 and <= 64 } && char.IsAsciiLetter(value[0])
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static AgentDefinitionValidationException Invalid() =>
        new("agent_private_store_invalid", "Choose compatible private Store targets, policies and allowed operations for this Agent.");
}
