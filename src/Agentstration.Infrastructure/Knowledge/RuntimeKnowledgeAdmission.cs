using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Knowledge;

public interface IRuntimeKnowledgeAdmission
{
    Task<RuntimeExecutionAgentMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, string runId, ResourceScopeRef consumer,
        RuntimeExecutionAgentMaterial agent, ExecutionOriginEvidence? evidence, CancellationToken cancellationToken);

    Task<IReadOnlyList<RuntimeToolReference>> DeferredDataSourceToolsAsync(ResolvedRuntimeAgent agent, CancellationToken ct);
}

internal sealed class RuntimeKnowledgeAdmission(
    AgentManagementService agents, KnowledgeInstanceService knowledge, KnowledgeBindingService localBindings, KnowledgeContextProviderService contexts,
    IKnowledgeUnitOperationTools sources, StoreBindingService stores, IInstallationIdentity installation,
    IRuntimeExecutionStateStore executionStates, IRuntimeDeferredPayloadProtector protection, TimeProvider clock,
    AgentKnowledgeBindings bindings, AgentPrivateStoreBindings privateStores, StoreBoundToolInvoker storeTools, StoreRetirementService retirement,
    StoreProducerRegistry producers, IResourceStore resources, ICurrentRequestContext current) : IRuntimeKnowledgeAdmission
{
    private const string StateType = "knowledge-admission";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string DeferredReferencePrefix = "knowledge:";

    public async Task<IReadOnlyList<RuntimeToolReference>> DeferredDataSourceToolsAsync(ResolvedRuntimeAgent agent, CancellationToken ct)
    {
        if (!agent.Definition.KnowledgeRequirements.Any(requirement => requirement.Operations is { Count: > 0 })) return [];
        var consumer = current.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.Current.TenantId),
            _ => ResourceScopeRef.Workspace(current.Current.WorkspaceId)
        };
        var plan = await bindings.PlanAsync(agent.Definition.KnowledgeRequirements, consumer, agent.Definition.EffectiveToolNames, ct);
        var result = new List<RuntimeToolReference>();
        foreach (var use in plan)
            foreach (var tool in use.Tools)
            {
                var unit = use.Binding.Definition.Units.Single(item => item.UnitUid == tool.Offer.UnitUid);
                if (await AcquisitionTargetAsync(unit.DataSource, consumer, ct) is null) continue;
                var source = tool.Offer.Contract.Source;
                result.Add(new(DeferredReferencePrefix + tool.Alias, source.Address.Namespace, source.Address.ScopeRef,
                    source.Uid, source.Generation));
            }
        return result;
    }

    private async Task<RuntimeKnowledgeDataSource?> AcquisitionTargetAsync(KnowledgeDataSourceReference? reference,
        ResourceScopeRef consumer, CancellationToken ct)
    {
        if (reference is null || reference.Address.ScopeRef != consumer) return null;
        var source = (await resources.GetExactAsync<DataSourceResource>(reference.Address, ct))?.Value;
        return source?.Uid == reference.Uid && source.Generation == reference.Generation && source.Definition.Dataset is { Retained: true }
            ? new(reference.Address, reference.Uid, reference.Generation) : null;
    }

    public async Task<RuntimeExecutionAgentMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, string runId, ResourceScopeRef consumer,
        RuntimeExecutionAgentMaterial agent, ExecutionOriginEvidence? evidence, CancellationToken ct)
    {
        if (!agent.HasInformationBindings) return agent;
        if (evidence is not { IsValid: true }) throw Invalid("execution_origin_required", "Knowledge and private Stores require a verified execution origin.");
        var revision = (await agents.GetRevisionAsync(agent.AgentNamespace, agent.AgentName, agent.RevisionId, agent.AgentScopeRef, ct)).Value;
        if (revision.AgentUid != agent.AgentId || revision.Uid != agent.RevisionUid || revision.DefinitionHash != agent.DefinitionHash)
            throw Invalid("agent_revision_changed", "The protected information binding cannot resolve the pinned Agent revision.");
        var source = revision.Definition;
        var aliases = agent.Tools.Select(tool => tool.Name).ToArray();
        var shared = await bindings.PlanAsync(source.Knowledge, consumer, aliases, ct);
        var local = await privateStores.PlanAsync(agent.AgentId, new(agent.AgentNamespace, AgentResourceKinds.Agent, agent.AgentName),
            source.PrivateStores, shared.Select(item => item.Key).ToArray(), consumer,
            [.. aliases, .. shared.SelectMany(item => item.Tools).Select(tool => tool.Alias)], ct);
        var invocationId = $"{runId}:{agent.ParticipantId}:{revision.Uid:N}";
        var receiptKey = Digest(new { assignment.ExecutionMaterialDigest, invocationId });
        var expectedPlan = Digest(new
        {
            consumer,
            revision.Uid,
            evidence,
            Shared = shared.Select(item => new { item.Key, item.Binding.Uid, item.Binding.Generation, item.Tools, item.ContextProviders }),
            Private = local.Select(item => new
            {
                item.Requirement,
                Tools = item.Tools.Select(tool => new
                {
                    tool.Alias,
                    tool.Contract.MappingDigest,
                    Tool = tool.Contract.Tool.Uid,
                    Generation = tool.Contract.Tool.Generation,
                    tool.Contract.Tool.Definition.Execution,
                    Provider = tool.Contract.Provider.Uid,
                    ProviderGeneration = tool.Contract.Provider.Generation
                })
            })
        });
        var existing = await executionStates.GetExactAsync(assignment.ExecutionScopeRef, runId, StateType, receiptKey, ct);

        var executionLease = new StoreUseLease(assignment.Id.Value, null) { ExecutionScope = assignment.ExecutionScopeRef };
        var continuation = existing is null ? null : executionLease;
        var instance = await installation.ReadAsync(ct);
        var admittedProviders = new Dictionary<string, IReadOnlyList<KnowledgeContextProviderPublication>>(StringComparer.Ordinal);
        foreach (var use in shared)
        {
            var binding = use.Binding;
            var (version, status) = await localBindings.ValidateAsync(binding, ct);
            if (!status.CanInstantiate)
                throw Invalid("knowledge_required_unit_unbound", "A required Knowledge unit is unavailable.");
            _ = StoreBindingIdentity.Resolve(instance, binding.ScopeRef!.Value, binding.Definition.Policy,
                new(new(KnowledgeKinds.Knowledge, version.KnowledgeUid), binding.Uid, evidence.Contexts, evidence.Identity, evidence.Occurrence), binding.Namespace);
            foreach (var unit in binding.Definition.Units)
            {
                if (unit.StorePolicy is { } policy)
                    _ = await stores.PreviewAsync(new(unit.ExistingStore, unit.StoreProfile, policy), binding.ScopeRef.Value, binding.Namespace,
                        Owner(new(KnowledgeKinds.Binding, binding.Uid), unit.UnitUid, evidence), continuation, ct);
            }
            var verified = new List<KnowledgeContextProviderPublication>();
            foreach (var provider in use.ContextProviders)
                verified.Add(await contexts.ResolveAsync(binding, provider.Digest, ct));
            admittedProviders[use.Key] = verified;
            foreach (var selected in use.Tools)
            {
                var unit = binding.Definition.Units.Single(item => item.UnitUid == selected.Offer.UnitUid);
                var current = await sources.DescribeAsync(binding, unit, selected.Offer.Operation, ct);
                if (current is null || Digest(current) != Digest(selected.Offer.Contract))
                    throw Invalid("knowledge_tool_changed", "A reviewed Knowledge Tool contract has changed.");
            }
        }
        foreach (var use in local)
            _ = await stores.PreviewAsync(use.Requirement.Target, consumer, agent.AgentNamespace,
                Owner(new(AgentResourceKinds.Agent, agent.AgentId), use.Requirement.BindingUid, evidence), continuation, ct);
        if (shared.SelectMany(use => use.Tools).Any(tool => tool.Offer.Contract.RequiresApproval)
            || local.SelectMany(use => use.Tools).Any(tool => tool.Contract.Tool.Definition.RequiresApproval))
            throw Invalid("bound_tool_approval_unavailable", "This assignment cannot execute an approval-required bound Tool.");
        if (existing is not null)
            return await ReauthorizeAsync(Read(existing, assignment, expectedPlan));

        var admittedTools = new List<AdmittedTool>();
        var preparations = new List<PreparedSource>();
        foreach (var use in shared)
        {
            var resolved = await knowledge.ResolveAsync(use.Binding, consumer, evidence.Identity, evidence.Occurrence, evidence.Contexts, false, ct);
            if (resolved.Status.ProvisioningState != ProvisioningState.Succeeded)
                throw Invalid("knowledge_instance_pending", "The selected Knowledge instance has unfinished Store provisioning.");
            foreach (var unit in resolved.Units.Where(item => item.Store is not null))
                await RetainForExecutionAsync(Target(unit), true);
            foreach (var selected in use.Tools)
            {
                var unit = resolved.Units.Single(item => item.UnitUid == selected.Offer.UnitUid);
                admittedTools.Add(Admit(selected.Alias, selected.Offer.Operation,
                    selected.Offer.Contract with { Description = selected.Offer.Description },
                    Target(unit), consumer, runId, invocationId, agent.ParticipantId, use.Binding.Uid,
                    await AcquisitionTargetAsync(unit.DataSource, consumer, ct)));
            }
            foreach (var provider in admittedProviders[use.Key])
            {
                var definition = provider.Definition;
                var unit = resolved.Units.Single(item => item.UnitUid == definition.UnitUid);
                var alias = $"{use.Key}_{definition.Name}";
                var admitted = Admit(alias, definition.Operation, provider.Source, Target(unit), consumer, runId,
                    invocationId, agent.ParticipantId, use.Binding.Uid);
                var digest = admitted.Exposure is { } exposure
                    ? ContextProducerAuthorization.Digest((await storeTools.RequireReadyTargetAsync(exposure, ct)).Producers)
                    : null;
                preparations.Add(new(alias, provider.Digest, admitted, definition.Arguments, definition.OutputPointer,
                    definition.MaximumBytes, digest));
            }
        }
        foreach (var use in local)
        {
            var store = await stores.ResolveAsync(use.Requirement.Target, consumer, agent.AgentNamespace,
                Owner(new(AgentResourceKinds.Agent, agent.AgentId), use.Requirement.BindingUid, evidence), agent.DisplayName, ct);
            if (store.Status.ProvisioningState != ProvisioningState.Succeeded)
                throw Invalid("private_store_pending", "The Agent's private Store has unfinished provisioning.");
            var target = new RuntimeBoundResourceReference(new(store.ScopeRef!.Value, store.Namespace, store.Kind, store.Name), store.Uid);
            await RetainForExecutionAsync(target, store.Provisioning?.RequiresEnsure == true);
            foreach (var tool in use.Tools)
            {
                var described = tool.Contract;
                var contract = KnowledgeUnitOperationTools.Contract(described.Tool, described.Provider, described.MappingDigest,
                    described.CallerSchema, described.Mapping.Output.Schema, described.Profile);
                admittedTools.Add(Admit(tool.Alias, described.Operation, contract, target, consumer, runId, invocationId, agent.ParticipantId, use.Requirement.BindingUid));
            }
        }
        var receipt = new AdmissionReceipt(expectedPlan, admittedTools, preparations);
        var sealedReceipt = protection.Protect(assignment.ExecutionScopeRef, assignment.Id, receiptKey, JsonSerializer.SerializeToElement(receipt, Json));
        if (!await executionStates.TryCreateAsync(new(assignment.ExecutionScopeRef, runId, StateType, receiptKey,
                JsonSerializer.SerializeToElement(sealedReceipt), clock.GetUtcNow()), ct))
        {
            var retained = await executionStates.GetExactAsync(assignment.ExecutionScopeRef, runId, StateType, receiptKey, ct)
                ?? throw Invalid("execution_binding_unavailable", "The protected admission receipt is unavailable.");
            receipt = Read(retained, assignment, expectedPlan);
        }
        return await ReauthorizeAsync(receipt);

        async Task<RuntimeExecutionAgentMaterial> ReauthorizeAsync(AdmissionReceipt retained)
        {
            try
            {
                foreach (var source in retained.Contexts)
                {
                    if (source.Tool.Exposure is not { } exposure) continue;
                    var store = await storeTools.RequireReadyTargetAsync(exposure, ct);
                    await ContextProducerAuthorization.RequireAsync(producers, store.Producers, source.ProducerDigest, consumer, ct);
                }
            }
            catch (Exception exception) when (exception is StoreException or ToolResolutionException)
            {
                throw Invalid("required_context_unavailable", "A required context contribution is unavailable.");
            }
            return Apply(agent, retained, assignment.Id.Value);
        }

        async Task RetainForExecutionAsync(RuntimeBoundResourceReference target, bool managed)
        {
            if (!managed) return;
            await retirement.AcquireUseAsync(new(target.Address, target.Uid), consumer, executionLease, ct);
        }
    }

    private AdmissionReceipt Read(RuntimeExecutionState state, RuntimeWorkerAssignment assignment, string expectedPlan)
    {
        AdmissionReceipt? receipt;
        try
        {
            receipt = protection.Unprotect(state.ScopeRef, assignment.Id, state.StateId, state.Payload.GetString()!).Deserialize<AdmissionReceipt>(Json);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or InvalidOperationException)
        { throw Invalid("execution_binding_unavailable", "The protected admission receipt is invalid."); }
        return receipt?.Plan == expectedPlan ? receipt
            : throw Invalid("execution_binding_changed", "The reviewed bindings have changed after admission.");
    }

    private static RuntimeExecutionAgentMaterial Apply(RuntimeExecutionAgentMaterial agent, AdmissionReceipt receipt, Guid assignmentId) => agent with
    {
        Tools = [.. agent.Tools, .. receipt.Tools.Select(tool => Material(tool, assignmentId))],
        ContextPreparations = receipt.Contexts.Select(provider => new RuntimeContextPreparationMaterial(provider.Name, provider.Digest,
            Material(provider.Tool, assignmentId), provider.Arguments, provider.OutputPointer, provider.MaximumBytes)
        { ProducerDigest = provider.ProducerDigest }).ToArray()
    };

    internal static RuntimeExecutionToolMaterial Material(AdmittedTool admitted, Guid assignmentId) => admitted.Material with
    {
        BoundExposure = admitted.Exposure is { } exposure ? exposure with { AssignmentId = assignmentId } : null,
        KnowledgeDataSource = admitted.KnowledgeDataSource,
        UsesDataSourceQueryCursor = admitted.UsesDataSourceQueryCursor || admitted.KnowledgeDataSource?.Operation == "query",
        CanonicalToolId = admitted.CanonicalId
    };

    internal static AdmittedTool Admit(string alias, StoreOperationRequirement operation, KnowledgeUnitToolContract contract,
        RuntimeBoundResourceReference target, ResourceScopeRef scope, string runId, string invocationId, string participant, Guid binding,
        RuntimeKnowledgeDataSource? knowledgeDataSource = null)
    {
        var source = contract.Source;
        var proof = contract.StoreProfile is { } profile
            ? new RuntimeBoundToolExposure(StoreResourceKinds.Store, scope, runId, invocationId, participant, binding, alias, operation.Operation,
                operation.Profile, operation.ProfileVersion, contract.MappingDigest, new(profile.Address, profile.Uid, profile.Digest),
                new Dictionary<string, RuntimeBoundResourceReference>(StringComparer.Ordinal) { ["target"] = target })
            : null;
        var identity = proof?.Id ?? "exposure-" + Digest(new { scope, runId, invocationId, participant, binding, alias, target, contract.MappingDigest });
        var tool = new RuntimeExecutionToolMaterial(identity, source.Address.Namespace, alias, contract.Description, contract.CallerSchema,
            contract.OutputSchema, contract.RequiresApproval, source.Provider.Name, source.Provider.Namespace, source.ExternalId)
        {
            ScopeRef = source.Address.ScopeRef,
            Uid = source.Uid,
            Generation = source.Generation,
            ProviderScopeRef = source.Provider.ScopeRef,
            ProviderUid = source.ProviderUid,
            ProviderGeneration = source.ProviderGeneration,
            Execution = new(contract.Execution.Deferred || knowledgeDataSource is not null,
                contract.Execution.AttemptTimeout, contract.Execution.TotalTimeout)
        };
        return new(tool, source.Address.Name, proof, knowledgeDataSource is null ? null : knowledgeDataSource with { Operation = operation.Operation },
            target.Address.Kind == DataSourceResourceKinds.DataSource && operation is { Operation: "query", Profile: null });
    }

    private static RuntimeBoundResourceReference Target(KnowledgeInstanceUnit unit) =>
        unit.Store is { } store ? new(store.Address, store.Uid)
        : unit.DataSource is { } source ? new(source.Address, source.Uid)
        : throw Invalid("knowledge_target_unavailable", "The selected Knowledge unit has no ready target.");

    private static StoreBindingResolutionContext Owner(InstanceOwner owner, Guid binding, ExecutionOriginEvidence evidence) =>
        new(owner, binding, evidence.Contexts, evidence.Identity, evidence.Occurrence);

    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));

    private static RuntimeExecutionMaterialException Invalid(string code, string message) => new(code, message);

    internal sealed record AdmittedTool(RuntimeExecutionToolMaterial Material, string CanonicalId, RuntimeBoundToolExposure? Exposure,
        RuntimeKnowledgeDataSource? KnowledgeDataSource = null, bool UsesDataSourceQueryCursor = false);
    private sealed record PreparedSource(string Name, string Digest, AdmittedTool Tool, JsonElement Arguments, string OutputPointer, int MaximumBytes, string? ProducerDigest);
    private sealed record AdmissionReceipt(string Plan, IReadOnlyList<AdmittedTool> Tools, IReadOnlyList<PreparedSource> Contexts);
}
