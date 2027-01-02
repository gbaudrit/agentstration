using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Knowledge;

public interface IRuntimeKnowledgeAdmission
{
    Task<RuntimeExecutionAgentMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, string runId, ResourceScopeRef consumer,
        RuntimeExecutionAgentMaterial agent, ExecutionOriginEvidence? evidence, CancellationToken cancellationToken);

    Task ValidateRetainedAsync(RuntimeWorkerAssignment assignment, string runId, ResourceScopeRef consumer,
        string participantId, ResolvedRuntimeAgent agent, CancellationToken cancellationToken);

    Task<IReadOnlyList<RuntimeToolReference>> DeferredBoundToolsAsync(ResolvedRuntimeAgent agent, CancellationToken ct);
}

internal sealed class RuntimeKnowledgeAdmission(
    AgentManagementService agents, KnowledgeInstanceService knowledge, KnowledgeBindingService localBindings, KnowledgeContextProviderService contexts,
    IKnowledgeUnitOperationTools sources, StoreBindingService stores, IInstallationIdentity installation,
    IRuntimeExecutionStateStore executionStates, IRuntimeDeferredPayloadProtector protection, TimeProvider clock,
    AgentKnowledgeBindings bindings, AgentPrivateStoreBindings privateStores, StoreBoundToolInvoker storeTools, StoreRetirementService retirement,
    StoreProducerRegistry producers, IResourceStore resources, ICurrentRequestContext current,
    IResourceAccessPolicyService access, KnowledgeDefinitionService definitions,
    DataSourceQueryToolService queryTools, DataSourceManagementService dataSources) : IRuntimeKnowledgeAdmission
{
    private const string StateType = "knowledge-admission";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string DeferredReferencePrefix = "knowledge:";

    public async Task<IReadOnlyList<RuntimeToolReference>> DeferredBoundToolsAsync(ResolvedRuntimeAgent agent, CancellationToken ct)
    {
        if (!agent.Definition.HasPrivateStores
            && !agent.Definition.KnowledgeRequirements.Any(requirement => requirement.Operations is { Count: > 0 })) return [];
        var consumer = current.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.Current.TenantId),
            _ => ResourceScopeRef.Workspace(current.Current.WorkspaceId)
        };
        var aliases = agent.Definition.EffectiveToolNames;
        var plan = await bindings.PlanAsync(agent.Definition.KnowledgeRequirements, consumer, aliases, ct);
        var result = new List<RuntimeToolReference>();
        foreach (var use in plan)
            foreach (var tool in use.Tools)
            {
                var unit = use.Binding.Definition.Units.Single(item => item.UnitUid == tool.Offer.UnitUid);
                if (!tool.Offer.Contract.RequiresApproval && await AcquisitionTargetAsync(unit.DataSource, tool, consumer, null, ct) is null) continue;
                var source = tool.Offer.Contract.Source;
                result.Add(new(DeferredReferencePrefix + tool.Alias, source.Address.Namespace, source.Address.ScopeRef,
                    source.Uid, source.Generation));
            }
        if (agent.Definition.HasPrivateStores)
        {
            var revision = (await agents.GetRevisionAsync(agent.AgentNamespace, agent.AgentName, agent.RevisionId, agent.AgentScopeRef, ct)).Value;
            if (revision.AgentUid != agent.AgentId || revision.Uid != agent.RevisionUid || revision.DefinitionHash != agent.Definition.DefinitionHash)
                throw Invalid("agent_revision_changed", "The protected information binding cannot resolve the pinned Agent revision.");
            var local = await privateStores.PlanAsync(agent.AgentId, new(agent.AgentNamespace, AgentResourceKinds.Agent, agent.AgentName),
                revision.Definition.PrivateStores, plan.Select(use => use.Key).ToArray(), consumer,
                [.. aliases, .. plan.SelectMany(use => use.Tools).Select(tool => tool.Alias)], ct);
            foreach (var tool in local.SelectMany(use => use.Tools).Where(tool => tool.Contract.Tool.Definition.RequiresApproval))
            {
                var source = tool.Contract.Tool;
                result.Add(new(DeferredReferencePrefix + tool.Alias, source.Namespace, source.ScopeRef!.Value, source.Uid, source.Generation));
            }
        }
        return result;
    }

    private async Task<RuntimeKnowledgeDataSource?> AcquisitionTargetAsync(KnowledgeDataSourceReference? reference,
        PlannedKnowledgeTool selected, ResourceScopeRef consumer,
        Dictionary<(Guid Knowledge, int Major), string>? following, CancellationToken ct)
    {
        var offer = selected.Offer;
        var pin = selected.PinKnowledgeRelease
            ? offer.Contract.Snapshot?.Release ?? throw Invalid("knowledge_tool_changed", "The pinned Knowledge offer is unavailable.")
            : null;
        if (reference is null) return null;
        if (offer.Operation.Operation == "acquire")
        {
            if (reference.Address.ScopeRef != consumer)
                throw Invalid("knowledge_target_denied", "Acquisition requires the Data Source execution scope.");
            return new(reference.Address, reference.Uid, reference.Generation) { ReviewedDigest = offer.Contract.MappingDigest };
        }
        if (offer.Operation.Operation is "query" or KnowledgeToolNames.ListSnapshots && (await resources.GetExactAsync<ToolResource>(
                offer.Contract.Source.Address, ct))?.Value is { } tool
            && await queryTools.SnapshotAdmissionAsync(tool, pin, ct) is { } snapshot)
        {
            if (snapshot.Offer.Discovery != (offer.Operation.Operation == KnowledgeToolNames.ListSnapshots))
                throw Invalid("knowledge_tool_changed", "Review the selected Knowledge operation.");
            // A publication between two resolutions must not seal a mixed admission.
            // Exact choices are independent of Tools following the same major.
            if (following is not null && snapshot.Offer.FollowMajor && pin is null)
            {
                var key = (snapshot.Policy.KnowledgeUid, snapshot.Policy.Major);
                if (!following.TryAdd(key, snapshot.Admission.ReleaseDigest) && following[key] != snapshot.Admission.ReleaseDigest)
                    throw Invalid("knowledge_tool_changed", "The Knowledge release changed during admission. Retry the admission.");
            }
            return new(reference.Address, reference.Uid, reference.Generation)
            {
                SnapshotRelease = snapshot.Admission.Release,
                ReviewedDigest = snapshot.Admission.ReleaseDigest
            };
        }
        if (offer.Contract.Snapshot is not null || offer.Operation.Operation == KnowledgeToolNames.ListSnapshots)
            throw Invalid("knowledge_tool_changed", "The reviewed discovery Tool is unavailable.");
        if (reference.Address.ScopeRef != consumer) return null;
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
        var invocationId = $"{runId}:{agent.ParticipantId}:{revision.Uid:N}";
        var receiptKey = ReceiptKey(assignment, invocationId);
        var existing = await executionStates.GetExactAsync(assignment.ExecutionScopeRef, runId, StateType, receiptKey, ct);
        if (existing is not null)
        {
            var admitted = Read(existing, assignment);
            await ReauthorizeAsync(admitted, consumer, ct);
            return Apply(agent, admitted, assignment.Id.Value);
        }

        var source = revision.Definition;
        var aliases = agent.Tools.Select(tool => tool.Name).ToArray();
        var shared = await bindings.PlanAsync(source.Knowledge, consumer, aliases, ct);
        var local = await privateStores.PlanAsync(agent.AgentId, new(agent.AgentNamespace, AgentResourceKinds.Agent, agent.AgentName),
            source.PrivateStores, shared.Select(item => item.Key).ToArray(), consumer,
            [.. aliases, .. shared.SelectMany(item => item.Tools).Select(tool => tool.Alias)], ct);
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
        var executionLease = new StoreUseLease(assignment.Id.Value, null) { ExecutionScope = assignment.ExecutionScopeRef };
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
                        Owner(new(KnowledgeKinds.Binding, binding.Uid), unit.UnitUid, evidence), null, ct);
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
                Owner(new(AgentResourceKinds.Agent, agent.AgentId), use.Requirement.BindingUid, evidence), null, ct);
        if (assignment.ExecutionMaterialVersion is not (RuntimeDeferredToolProtocol.MaterialVersion or RuntimeExecutionMaterialVersions.DeferredSequentialFlow)
            && (shared.SelectMany(use => use.Tools).Any(tool => tool.Offer.Contract.RequiresApproval)
                || local.SelectMany(use => use.Tools).Any(tool => tool.Contract.Tool.Definition.RequiresApproval)))
            throw Invalid("bound_tool_approval_unavailable", "This assignment cannot execute an approval-required bound Tool.");
        var admittedTools = new List<AdmittedTool>();
        var preparations = new List<PreparedSource>();
        var bindingRefs = new List<AdmittedKnowledgeBinding>();
        var following = new Dictionary<(Guid Knowledge, int Major), string>();
        foreach (var use in shared)
        {
            var binding = use.Binding;
            bindingRefs.Add(new(new(binding.ScopeRef!.Value, binding.Namespace, binding.Kind, binding.Name), binding.Uid,
                binding.Definition.Version));
            var resolved = await knowledge.ResolveAsync(use.Binding, consumer, evidence.Identity, evidence.Occurrence, evidence.Contexts, false, ct);
            if (resolved.Status.ProvisioningState != ProvisioningState.Succeeded)
                throw Invalid("knowledge_instance_pending", "The selected Knowledge instance has unfinished Store provisioning.");
            foreach (var unit in resolved.Units.Where(item => item.Store is not null))
                await RetainForExecutionAsync(Target(unit), true);
            foreach (var selected in use.Tools)
            {
                var unit = resolved.Units.Single(item => item.UnitUid == selected.Offer.UnitUid);
                var admitted = Admit(selected.Alias, selected.Offer.Operation,
                    selected.Offer.Contract with { Description = selected.Offer.Description },
                    Target(unit), consumer, runId, invocationId, agent.ParticipantId, binding.Uid,
                    await AcquisitionTargetAsync(unit.DataSource, selected, consumer, following, ct), unit.DataSource?.Generation);
                admittedTools.Add(admitted.KnowledgeDataSource?.SnapshotRelease is null ? admitted
                    : admitted with { SnapshotBinding = new(binding.Uid, unit.UnitUid) });
            }
            foreach (var provider in admittedProviders[use.Key])
            {
                var definition = provider.Definition;
                var unit = resolved.Units.Single(item => item.UnitUid == definition.UnitUid);
                var alias = $"{use.Key}_{definition.Name}";
                var admitted = Admit(alias, definition.Operation, provider.Source, Target(unit), consumer, runId,
                    invocationId, agent.ParticipantId, use.Binding.Uid, targetGeneration: unit.DataSource?.Generation);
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
        var receipt = new AdmissionReceipt(expectedPlan, admittedTools, preparations) { Bindings = bindingRefs };
        var sealedReceipt = protection.Protect(assignment.ExecutionScopeRef, assignment.Id, receiptKey, JsonSerializer.SerializeToElement(receipt, Json));
        if (!await executionStates.TryCreateAsync(new(assignment.ExecutionScopeRef, runId, StateType, receiptKey,
                JsonSerializer.SerializeToElement(sealedReceipt), clock.GetUtcNow()), ct))
        {
            var retained = await executionStates.GetExactAsync(assignment.ExecutionScopeRef, runId, StateType, receiptKey, ct)
                ?? throw Invalid("execution_binding_unavailable", "The protected admission receipt is unavailable.");
            receipt = Read(retained, assignment);
            if (receipt.Plan != expectedPlan)
                throw Invalid("execution_binding_changed", "The reviewed bindings have changed during admission.");
        }
        await ReauthorizeAsync(receipt, consumer, ct);
        return Apply(agent, receipt, assignment.Id.Value);

        async Task RetainForExecutionAsync(RuntimeBoundResourceReference target, bool managed)
        {
            if (!managed) return;
            await retirement.AcquireUseAsync(new(target.Address, target.Uid), consumer, executionLease, ct);
        }
    }

    public async Task ValidateRetainedAsync(RuntimeWorkerAssignment assignment, string runId, ResourceScopeRef consumer,
        string participantId, ResolvedRuntimeAgent agent, CancellationToken ct)
    {
        if (agent.Definition.KnowledgeRequirements.Count == 0 && !agent.Definition.HasPrivateStores) return;
        var receiptKey = ReceiptKey(assignment, $"{runId}:{participantId}:{agent.RevisionUid:N}");
        var state = await executionStates.GetExactAsync(assignment.ExecutionScopeRef, runId, StateType, receiptKey, ct)
            ?? throw Invalid("execution_binding_unavailable", "The protected admission receipt is unavailable.");
        await ReauthorizeAsync(Read(state, assignment), consumer, ct);
    }

    private async Task ReauthorizeAsync(AdmissionReceipt retained, ResourceScopeRef consumer, CancellationToken ct)
    {
        try
        {
            var bindingsByUid = new Dictionary<Guid, KnowledgeBindingResource>();
            foreach (var binding in retained.Bindings)
            {
                var value = (await resources.GetExactAsync<KnowledgeBindingResource>(binding.Address, ct))?.Value;
                if (value is null || value.Uid != binding.Uid || binding.Version is null)
                    throw Invalid("knowledge_binding_unavailable", "The admitted Knowledge binding or publication is unavailable.");
                await RequireUseAsync(value, consumer, ct);
                _ = await definitions.ResolveAsync(binding.Version, consumer, ct);
                bindingsByUid[value.Uid] = value;
            }
            foreach (var tool in retained.Tools)
            {
                if (tool.KnowledgeDataSource is { SnapshotRelease: not null } snapshot)
                    RequireSnapshotGrant(tool, snapshot, bindingsByUid);
                await ReauthorizeToolAsync(tool, consumer, ct);
            }
            foreach (var source in retained.Contexts)
            {
                var store = await ReauthorizeToolAsync(source.Tool, consumer, ct);
                if (store is not null)
                    await ContextProducerAuthorization.RequireAsync(producers, store.Producers, source.ProducerDigest, consumer, ct);
            }
        }
        catch (KnowledgeProjectionException exception)
        {
            throw Invalid(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is StoreException or ToolResolutionException or DataSourceValidationException)
        {
            throw Invalid("required_context_unavailable", "A required context contribution or bound Tool is unavailable.");
        }
    }

    // A compatible update can change the binding generation. Check the original unit and
    // operation separately so that withdrawing discovery leaves an independent read intact.
    private static void RequireSnapshotGrant(AdmittedTool tool, RuntimeKnowledgeDataSource source,
        IReadOnlyDictionary<Guid, KnowledgeBindingResource> bindings)
    {
        if (tool.SnapshotBinding is { } grant && bindings.TryGetValue(grant.BindingUid, out var binding)
            && binding.Definition.Units.SingleOrDefault(u => u.UnitUid == grant.UnitUid) is { } unit
            && unit.DataSource == new KnowledgeDataSourceReference(source.Address, source.Uid, source.Generation)
            && source.Operation is "query" or KnowledgeToolNames.ListSnapshots
            && unit.Operations.Contains(new StoreOperationRequirement(source.Operation)))
        {
            var selected = source.Operation == KnowledgeToolNames.ListSnapshots ? unit.PublishedDiscoveryTool : unit.PublishedQueryTool;
            if (selected == new ResourceReference(tool.CanonicalId, tool.Material.ScopeRef, tool.Material.Namespace))
                return;
        }
        throw Invalid("knowledge_tool_changed", "The binding no longer authorizes this Snapshot operation.");
    }

    internal async Task<StoreResource?> ReauthorizeToolAsync(AdmittedTool admitted, ResourceScopeRef consumer, CancellationToken ct)
    {
        var material = admitted.Material;
        if (material.ScopeRef is not { } toolScope || material.ProviderScopeRef is not { } providerScope
            || material.ProviderId is not { } providerId || material.ProviderNamespace is not { } providerNamespace)
            throw Invalid("knowledge_tool_changed", "The admitted Tool evidence is incomplete.");
        var tool = (await resources.GetExactAsync<ToolResource>(
            new(toolScope, material.Namespace, ToolResourceKinds.Tool, admitted.CanonicalId), ct))?.Value;
        var provider = (await resources.GetExactAsync<ToolProviderResource>(
            new(providerScope, providerNamespace, ToolResourceKinds.ToolProvider, providerId), ct))?.Value;
        if (tool is null || tool.Uid != material.Uid || tool.Generation != material.Generation || !tool.Definition.Enabled
            || tool.Definition.RequiresApproval != material.RequiresApproval
            || tool.Definition.Provider != new ResourceReference(providerId, providerScope, providerNamespace)
            || provider is null || provider.Uid != material.ProviderUid || provider.Generation != material.ProviderGeneration || !provider.Definition.Enabled)
            throw Invalid("knowledge_tool_changed", "The admitted Tool or its provider is unavailable.");
        await RequireUseAsync(tool, consumer, ct);
        await RequireUseAsync(provider, consumer, ct);
        if (admitted.Exposure is { } exposure)
        {
            if (exposure.Scope != consumer)
                throw Invalid("knowledge_target_denied", "The admitted Tool has a different consumer.");
            return await storeTools.ValidateRetainedAsync(exposure, material, admitted.CanonicalId, ct);
        }
        if (admitted.Target is not { Address.Kind: DataSourceResourceKinds.DataSource } target
            || (await resources.GetExactAsync<DataSourceResource>(target.Address, ct))?.Value is not { Definition.Enabled: true } source
            || target.Uid != source.Uid || admitted.TargetGeneration != source.Generation)
            throw Invalid("knowledge_target_unavailable", "The admitted Data Source is unavailable.");
        await RequireUseAsync(source, consumer, ct);
        if (admitted.KnowledgeDataSource is { Operation: "acquire" } acquisition
            && (!KnowledgeAcquireTool.Matches(tool) || acquisition.ReviewedDigest is null
                || await dataSources.KnowledgeAcquisitionDigestAsync(source, ct) != acquisition.ReviewedDigest))
            throw Invalid("knowledge_tool_changed", "The reviewed acquisition composition is no longer available.");
        if (admitted.UsesDataSourceQueryCursor)
        {
            await queryTools.ValidateRetainedUseAsync(tool, source, ct);
            if (admitted.KnowledgeDataSource is { SnapshotRelease: { } pin } retained)
            {
                var snapshot = await queryTools.SnapshotAdmissionAsync(tool, pin, ct);
                if (snapshot?.Admission.Release != pin || snapshot.Value.Admission.ReleaseDigest != retained.ReviewedDigest)
                    throw Invalid("knowledge_tool_changed", "The admitted Knowledge release is unavailable.");
            }
        }
        return null;
    }

    private async Task RequireUseAsync(Resource resource, ResourceScopeRef consumer, CancellationToken ct)
    {
        var decision = await access.EvaluateAsync(new(resource.Uid, resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Generation),
            consumer, ResourceAccessAction.Use, ct);
        if (!decision.Allowed)
            throw Invalid("knowledge_target_denied", "An admitted resource is no longer authorized.");
    }

    private AdmissionReceipt Read(RuntimeExecutionState state, RuntimeWorkerAssignment assignment)
    {
        AdmissionReceipt? receipt;
        try
        {
            receipt = protection.Unprotect(state.ScopeRef, assignment.Id, state.StateId, state.Payload.GetString()!).Deserialize<AdmissionReceipt>(Json);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or InvalidOperationException)
        { throw Invalid("execution_binding_unavailable", "The protected admission receipt is invalid."); }
        return receipt ?? throw Invalid("execution_binding_unavailable", "The protected admission receipt is invalid.");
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
        Continuation = admitted.UsesDataSourceQueryCursor || admitted.KnowledgeDataSource?.Operation is "query" or KnowledgeToolNames.ListSnapshots
            ? RuntimeToolContinuations.KnowledgeQuery : admitted.Material.Continuation,
        CanonicalToolId = admitted.CanonicalId
    };

    internal static AdmittedTool Admit(string alias, StoreOperationRequirement operation, KnowledgeUnitToolContract contract,
        RuntimeBoundResourceReference target, ResourceScopeRef scope, string runId, string invocationId, string participant, Guid binding,
        RuntimeKnowledgeDataSource? knowledgeDataSource = null, long? targetGeneration = null)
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
            target.Address.Kind == DataSourceResourceKinds.DataSource && operation is { Operation: "query" or KnowledgeToolNames.ListSnapshots, Profile: null })
        { Target = target, TargetGeneration = targetGeneration };
    }

    private static RuntimeBoundResourceReference Target(KnowledgeInstanceUnit unit) =>
        unit.Store is { } store ? new(store.Address, store.Uid)
        : unit.DataSource is { } source ? new(source.Address, source.Uid)
        : throw Invalid("knowledge_target_unavailable", "The selected Knowledge unit has no ready target.");

    private static StoreBindingResolutionContext Owner(InstanceOwner owner, Guid binding, ExecutionOriginEvidence evidence) =>
        new(owner, binding, evidence.Contexts, evidence.Identity, evidence.Occurrence);

    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));

    private static string ReceiptKey(RuntimeWorkerAssignment assignment, string invocationId) =>
        Digest(new { assignment.ExecutionMaterialDigest, invocationId });

    private static RuntimeExecutionMaterialException Invalid(string code, string message) => new(code, message);

    internal sealed record SnapshotBindingGrant(Guid BindingUid, Guid UnitUid);

    internal sealed record AdmittedTool(RuntimeExecutionToolMaterial Material, string CanonicalId, RuntimeBoundToolExposure? Exposure,
        RuntimeKnowledgeDataSource? KnowledgeDataSource = null, bool UsesDataSourceQueryCursor = false)
    {
        public SnapshotBindingGrant? SnapshotBinding { get; init; }
        public RuntimeBoundResourceReference? Target { get; init; }
        public long? TargetGeneration { get; init; }
    }
    private sealed record PreparedSource(string Name, string Digest, AdmittedTool Tool, JsonElement Arguments, string OutputPointer, int MaximumBytes, string? ProducerDigest);
    private sealed record AdmittedKnowledgeBinding(ScopedResourceAddress Address, Guid Uid, KnowledgeVersionReference? Version);
    private sealed record AdmissionReceipt(string Plan, IReadOnlyList<AdmittedTool> Tools, IReadOnlyList<PreparedSource> Contexts)
    {
        public IReadOnlyList<AdmittedKnowledgeBinding> Bindings { get; init; } = [];
    }
}
