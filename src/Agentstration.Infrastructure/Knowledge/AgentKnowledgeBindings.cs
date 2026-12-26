using Agentstration.Agents;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Knowledge;

internal sealed record PlannedKnowledgeTool(string Alias, KnowledgeUnitToolOffer Offer)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PinKnowledgeRelease { get; init; }
}
internal sealed record PlannedAgentKnowledge(string Key, KnowledgeBindingResource Binding, IReadOnlyList<PlannedKnowledgeTool> Tools,
    IReadOnlyList<KnowledgeContextProviderPublication> ContextProviders);

internal sealed class AgentKnowledgeBindings(KnowledgeBindingService bindings, IResourceAccessPolicyService access,
    AgentPrivateStoreBindings privateStores) : IAgentKnowledgeBindingValidator
{
    public async Task<AgentKnowledgePreview> PreviewAsync(AgentResource agent, ResourceScopeRef consumer,
        IReadOnlyCollection<string> independentTools, CancellationToken cancellationToken)
    {
        var plan = await PlanAsync(agent.Definition.Knowledge, consumer, independentTools, cancellationToken);
        var tools = plan.SelectMany(item => item.Tools).Select(tool =>
            new AgentKnowledgeToolPreview(tool.Alias, tool.Offer.Description, tool.Offer.Contract.CallerSchema, tool.Offer.Contract.OutputSchema,
                tool.Offer.Contract.RequiresApproval)).ToArray();
        var privatePlan = await privateStores.PlanAsync(agent.Uid, agent.Address, agent.Definition.PrivateStores,
            plan.Select(item => item.Key).ToArray(), consumer, [.. independentTools, .. tools.Select(tool => tool.Name)],
            cancellationToken);
        return new(independentTools, [.. tools, .. privatePlan.SelectMany(item => item.Tools).Select(tool =>
            new AgentKnowledgeToolPreview(tool.Alias, tool.Contract.Tool.Definition.Description, tool.Contract.CallerSchema,
                tool.Contract.Mapping.Output.Schema, tool.Contract.Tool.Definition.RequiresApproval))], plan.SelectMany(item => item.ContextProviders
                .Select(provider => $"{item.Key}/{provider.Definition.Name}")).ToArray());
    }

    internal async Task<IReadOnlyList<PlannedAgentKnowledge>> PlanAsync(IReadOnlyList<RuntimeKnowledgeRequirement> requirements, ResourceScopeRef consumer,
        IReadOnlyCollection<string> independentTools, CancellationToken ct)
    {
        if (requirements.Sum(item => item?.ContextProviders?.Count ?? 0) > RuntimeDeferredToolProtocol.MaximumCalls)
            throw Invalid("The selected Context Providers exceed the invocation preparation limit.");
        var names = new HashSet<string>(independentTools, StringComparer.OrdinalIgnoreCase);
        var requirementKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<PlannedAgentKnowledge>();
        foreach (var requirement in requirements)
        {
            if (requirement is null || !KnowledgeToolNames.ValidName(requirement.Key) || !requirementKeys.Add(requirement.Key) || requirement.Description?.Length > 2000
                || requirement.Operations?.Count > 64 || requirement.ContextProviders?.Count > 16)
                throw Invalid("Choose distinct and bounded Knowledge requirements.");
            var selection = requirement.Operations ?? [];
            var providers = requirement.ContextProviders ?? [];
            if (requirement.Binding is not { } exact)
            {
                if (requirement.Required || selection.Count != 0 || providers.Count != 0)
                    throw Invalid("Required Knowledge and selected operations need an explicit local binding.");
                continue;
            }
            if (exact.Address.Kind != KnowledgeKinds.Binding || exact.Uid == Guid.Empty)
                throw Invalid("Select an exact Knowledge binding.");
            KnowledgeBindingResource binding;
            try { binding = (await bindings.GetAsync(exact.Address, ct)).Value; }
            catch (KnowledgeProjectionException) { throw Invalid("The exact Knowledge binding is unavailable."); }
            if (binding.Uid != exact.Uid || requirement.Version is { } revision
                && (revision.Address != binding.Definition.Version.Address || revision.Uid != binding.Definition.Version.Uid
                    || revision.Digest != binding.Definition.Version.Digest))
                throw Invalid("The exact Knowledge binding or version has changed.");
            var decision = await access.EvaluateAsync(new(binding.Uid, exact.Address.ScopeRef, binding.Namespace, binding.Kind, binding.Generation),
                consumer, ResourceAccessAction.Use, ct);
            if (!decision.Allowed) throw Invalid("The exact Knowledge binding is unavailable to this scope.");
            var toolSelections = new List<PlannedKnowledgeTool>();
            if (selection.Count != 0)
            {
                var offer = binding.ToolOfferPublications.SingleOrDefault(value => value.Digest == requirement.ToolOfferDigest
                    && value.BindingGeneration == binding.Generation && value.Version == binding.Definition.Version)
                    ?? throw Invalid("The selected Tool offer is missing or stale.");
                foreach (var operation in selection)
                {
                    if (operation is null) throw Invalid("Select operations by their exact unit and reviewed name.");
                    var declared = offer.Operations.SingleOrDefault(item => item.UnitUid == operation.UnitUid && item.Name == operation.Name)
                        ?? throw Invalid("The selected operation does not belong to the approved Knowledge offer.");
                    if (declared.Operation.Operation == "acquire"
                        && binding.Definition.Units.Single(unit => unit.UnitUid == declared.UnitUid).DataSource is { } source
                        && source.Address.ScopeRef != consumer)
                        throw Invalid("Acquisition requires the Data Source execution scope.");
                    var alias = ToolAlias(requirement.Key, declared.UnitKey, declared.Name);
                    if (!KnowledgeToolNames.ValidName(alias) || !names.Add(alias))
                        throw new AgentDefinitionValidationException("agent_tool_name_collision",
                            "A Knowledge Tool name conflicts with another callable Tool or exceeds its length limit.");
                    if (operation.PinKnowledgeRelease && declared.Contract.Snapshot is not { FollowMajor: true })
                        throw Invalid("Only a reviewed Snapshot operation can pin its Knowledge release.");
                    toolSelections.Add(new(alias, declared) { PinKnowledgeRelease = operation.PinKnowledgeRelease });
                }
            }
            var contextSelections = new List<KnowledgeContextProviderPublication>();
            var providerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var digest in providers)
            {
                var published = binding.ContextProviderPublications.SingleOrDefault(value => value.Digest == digest
                    && value.BindingGeneration == binding.Generation && value.Version == binding.Definition.Version);
                if (published is null || !providerNames.Add(published.Definition.Name))
                    throw Invalid("The selected Context Provider is missing, stale or duplicated.");
                contextSelections.Add(published);
            }
            result.Add(new(requirement.Key, binding, toolSelections, contextSelections));
        }
        return result;
    }

    internal static string ToolAlias(string requirement, string unit, string operation) =>
        $"{requirement}_{KnowledgeToolNames.Qualify(unit, operation)}";

    private static AgentDefinitionValidationException Invalid(string message) => new("agent_knowledge_invalid", message);
}
