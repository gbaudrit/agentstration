using System.Data.Common;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Tools;

namespace Agentstration.Agents;

public sealed partial class AgentManagementService
{
    public async Task<AgentModelProfileAdoptionReview> ReviewModelProfileAdoptionAsync(
        ResourceScopeRef ownerScope, ResourceNamespace @namespace, string agentName, CancellationToken cancellationToken)
    {
        if (store is not IAgentModelProfileAdoptionStore)
            return new(AgentModelProfileAdoptionStatus.Unsupported, "atomic-adoption-unavailable");
        try
        {
            return await InAgentOwnerAsync<AgentModelProfileAdoptionReview>(ownerScope, async token =>
            {
                var address = ScopedResourceAddress.Create(ownerScope, @namespace, AgentResourceKinds.Agent, agentName);
                var agent = await store.GetExactAsync<AgentResource>(address, token);
                return agent is null
                    ? new(AgentModelProfileAdoptionStatus.Denied, "agent-unavailable")
                    : await ReviewOwnedAgentAsync(agent, token);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is ResourceScopeAccessDeniedException or AuthorizationDeniedException or ResourceScopePolicyException)
        {
            return new(AgentModelProfileAdoptionStatus.Denied, "agent-write-required");
        }
    }

    public async Task<AgentModelProfileAdoptionResult> AdoptModelProfileAsync(
        Guid actionId, AgentModelProfileAdoptionEvidence evidence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (actionId == Guid.Empty || evidence.Agent.Kind != AgentResourceKinds.Agent || evidence.PackSwitch is not null)
            return new(AgentModelProfileAdoptionStatus.Unsupported, "action-evidence-invalid");
        if (store is not IAgentModelProfileAdoptionStore adoptionStore)
            return new(AgentModelProfileAdoptionStatus.Unsupported, "atomic-adoption-unavailable");

        try
        {
            return await InAgentOwnerAsync(evidence.Agent.Scope, token =>
                ConfirmOwnedAdoptionAsync(adoptionStore, actionId, evidence, token), cancellationToken);
        }
        catch (Exception exception) when (exception is ResourceScopeAccessDeniedException or AuthorizationDeniedException or ResourceScopePolicyException)
        {
            return new(AgentModelProfileAdoptionStatus.Denied, "agent-write-required");
        }
        catch (ResourceGovernanceViolationException)
        {
            return new(AgentModelProfileAdoptionStatus.Unsupported, "managed-agent");
        }
        catch (ResourceConcurrencyException)
        {
            return new(AgentModelProfileAdoptionStatus.Conflict, "adoption-review-stale");
        }
        catch (DbException)
        {
            return new(AgentModelProfileAdoptionStatus.Failed, "adoption-storage-failed");
        }
    }

    private Task<T> InAgentOwnerAsync<T>(ResourceScopeRef owner, Func<CancellationToken, Task<T>> operation, CancellationToken ct) =>
        scopeOperations.WriteAsync(AgentResourceKinds.Agent, owner, AuthorizationPermissions.ResourcesWrite, operation, ct);

    public Task<AgentModelProfileAdoptionResult?> FindModelProfileAdoptionResultAsync(Guid actionId,
        AgentModelProfileAdoptionEvidence evidence, CancellationToken cancellationToken) =>
        InAgentOwnerAsync<AgentModelProfileAdoptionResult?>(evidence.Agent.Scope, async token =>
        {
            if (store is not IAgentModelProfileAdoptionStore adoptionStore) return null;
            var existing = await adoptionStore.FindReceiptAsync(evidence.Agent.Scope, actionId, token);
            if (existing is null) return null;
            if (!existing.Evidence.Matches(evidence))
                return new(AgentModelProfileAdoptionStatus.Conflict, "action-evidence-mismatch");
            return await AuthorizedAdoptionReplayAsync(existing, token);
        }, cancellationToken);

    private async Task<AgentModelProfileAdoptionResult> ConfirmOwnedAdoptionAsync(
        IAgentModelProfileAdoptionStore adoptionStore, Guid actionId, AgentModelProfileAdoptionEvidence evidence, CancellationToken ct)
    {
        var agent = await store.GetExactAsync<AgentResource>(evidence.Agent.Address, ct);
        if (agent is null)
            return new(AgentModelProfileAdoptionStatus.Denied, "agent-unavailable");
        if (agent.Value.Uid != evidence.Agent.Uid)
            return new(AgentModelProfileAdoptionStatus.Conflict, "agent-replaced");
        if (agent.Value.Governance.IsManaged)
            return new(AgentModelProfileAdoptionStatus.Unsupported, "managed-agent");

        var existing = await adoptionStore.FindReceiptAsync(evidence.Agent.Scope, actionId, ct);
        if (existing is not null)
        {
            if (!existing.Evidence.Matches(evidence))
                return new(AgentModelProfileAdoptionStatus.Conflict, "action-evidence-mismatch");
            return await AuthorizedAdoptionReplayAsync(existing, ct);
        }
        if (AdoptionStamp(agent) != evidence.Agent)
            return new(AgentModelProfileAdoptionStatus.Conflict, "adoption-review-stale");

        var review = await ReviewOwnedAgentAsync(agent, ct);
        if (review.Evidence is null)
            return new(review.Status, review.Reason);
        if (!review.Evidence.Matches(evidence))
            return new(AgentModelProfileAdoptionStatus.Conflict, "adoption-review-stale");

        AgentResource? nextAgent = null;
        AgentRevision? nextRevision = null;
        if (review.Status == AgentModelProfileAdoptionStatus.Eligible)
        {
            var source = await store.GetExactAsync<AgentRevision>(evidence.SourceRevision.Address, ct);
            if (source is null || AdoptionStamp(source) != evidence.SourceRevision)
                return new(AgentModelProfileAdoptionStatus.Conflict, "adoption-review-stale");
            var spec = FindAdoptionPublicationSpec(agent.Value, source.Value);
            if (spec is null)
                return new(AgentModelProfileAdoptionStatus.Unsupported, "source-publication-unavailable");
            nextAgent = agent.Value with { Generation = checked(agent.Value.Generation + 1), ETag = null };
            var pin = evidence.PinnedProfile with { Generation = evidence.ProposedProfile.Generation };
            var compiled = CompileAdoptionRevision(nextAgent, source.Value.Definition, spec, pin);
            var revisionName = AgentRevision.NameFor(agent.Value.Name, nextAgent.Generation);
            var exact = new ScopedResourceAddress(evidence.Agent.Scope, evidence.Agent.Namespace, AgentResourceKinds.AgentRevision, revisionName);
            if (await GetRevisionInternalAsync(exact, ct) is not null)
                revisionName = AgentRevision.NameFor(agent.Value.Name, nextAgent.Generation, agent.Value.Uid);
            nextRevision = source.Value with
            {
                Uid = Guid.Empty,
                ETag = null,
                Governance = ResourceGovernance.User,
                Metadata = source.Value.Metadata with { Name = revisionName },
                AgentVersion = nextAgent.Generation,
                DefinitionHash = compiled.DefinitionHash,
                Definition = source.Value.Definition with
                {
                    AgentVersion = nextAgent.Generation,
                    DefinitionHash = compiled.DefinitionHash,
                    ModelProfilePin = pin
                },
                CreatedAt = timeProvider.GetUtcNow(),
                ModelProfileAdoptionSource = source.Value.Uid,
                ToolSetAdoptionSource = null
            };
        }

        var committed = await InAgentOwnerAsync(evidence.Agent.Scope, async token =>
        {
            var profile = await ReadAdoptionProfileAsync(evidence.PinnedProfile, evidence.Agent.Scope, token);
            if (profile.Profile is null)
                return new AgentModelProfileAdoptionCommit(new(evidence, new(profile.Status, profile.Reason)), false);
            if (AdoptionStamp(profile.Profile) != evidence.ProposedProfile || profile.PolicyETag != evidence.ProfileAccessPolicyETag)
                return new AgentModelProfileAdoptionCommit(new(evidence, new(AgentModelProfileAdoptionStatus.Conflict, "adoption-review-stale")), false);
            return await adoptionStore.CommitAsync(new(actionId, evidence, nextAgent, nextRevision), token);
        }, ct);

        if (committed.FirstCommit && committed.Receipt.Result.Publication is { } result
            && committed.Receipt.Result.Status == AgentModelProfileAdoptionStatus.Published)
            await eventBus.PublishAsync(new AgentUpdated(result.Agent.Uid, result.Agent.Name, result.Agent.Generation, timeProvider.GetUtcNow()), ct);
        if (!committed.FirstCommit && committed.Receipt.Result.Publication is not null)
            return await AuthorizedAdoptionReplayAsync(committed.Receipt, ct);
        return committed.Receipt.Result;
    }

    private Task<AgentModelProfileAdoptionResult> AuthorizedAdoptionReplayAsync(AgentModelProfileAdoptionReceipt receipt, CancellationToken ct) =>
        InAgentOwnerAsync(receipt.Evidence.Agent.Scope, async token =>
        {
            var agent = await store.GetExactAsync<AgentResource>(receipt.Evidence.Agent.Address, token);
            if (agent is null || agent.Value.Uid != receipt.Evidence.Agent.Uid || agent.Value.Governance.IsManaged)
                return new AgentModelProfileAdoptionResult(AgentModelProfileAdoptionStatus.Denied, "agent-unavailable");
            var authorization = await ReadAdoptionProfileAsync(receipt.Evidence.PinnedProfile, receipt.Evidence.Agent.Scope, token);
            return authorization.Profile is null ? new(authorization.Status, authorization.Reason) : receipt.Result;
        }, ct);

    private async Task<AgentModelProfileAdoptionReview> ReviewOwnedAgentAsync(StoredResource<AgentResource> agent, CancellationToken ct)
    {
        if (agent.Value.Governance.IsManaged)
            return new(AgentModelProfileAdoptionStatus.Unsupported, "managed-agent");
        var owner = agent.Value.ScopeRef!.Value;
        var source = await ReadAdoptionSourceAsync(agent.Value, owner, ct);
        if (source is null || source.Value.Definition.ModelProfilePin is not { } pin)
            return new(AgentModelProfileAdoptionStatus.Unsupported, "published-agent-required");
        if (source.Value.Governance.IsManaged)
            return new(AgentModelProfileAdoptionStatus.Unsupported, "managed-revision");
        var declared = agent.Value.Definition.ModelProfile.Resolve(agent.Value.Namespace, ModelResourceKinds.ModelProfile);
        if (pin.Kind != ModelResourceKinds.ModelProfile || pin.Version is not null || declared.Name != pin.Name
            || declared.Namespace != pin.Namespace || (agent.Value.Definition.ModelProfile.ScopeRef is { } scope && scope != pin.ScopeRef))
            return new(AgentModelProfileAdoptionStatus.Unsupported, "published-profile-pin-unavailable");

        var profile = await ReadAdoptionProfileAsync(pin, owner, ct);
        if (profile.Profile is null)
            return new(profile.Status, profile.Reason);
        var dependencies = await ReadAdoptionOtherDependenciesAsync(source.Value.Definition, owner, ct);
        if (dependencies is null)
            return new(AgentModelProfileAdoptionStatus.Conflict, "other-pinned-evidence-unavailable");
        var unchanged = profile.Profile.Value.Generation == pin.Generation;
        if (!unchanged && (agent.Value.Generation == long.MaxValue || FindAdoptionPublicationSpec(agent.Value, source.Value) is null))
            return new(AgentModelProfileAdoptionStatus.Unsupported, "source-publication-unavailable");
        var evidence = new AgentModelProfileAdoptionEvidence(AdoptionStamp(agent), AdoptionStamp(source),
            source.Value.DefinitionHash, pin, AdoptionStamp(profile.Profile), dependencies.Versions, profile.PolicyETag)
        {
            OtherDependencyUseProofs = dependencies.UseProofs.Count == 0 ? null : dependencies.UseProofs
        };
        return unchanged
            ? new(AgentModelProfileAdoptionStatus.Unchanged, "profile-already-adopted", evidence)
            : new(AgentModelProfileAdoptionStatus.Eligible, "profile-adoption-eligible", evidence);
    }

    private async Task<StoredResource<AgentRevision>?> ReadAdoptionSourceAsync(AgentResource agent, ResourceScopeRef owner, CancellationToken ct)
    {
        bool BelongsToAgent(StoredResource<AgentRevision>? source) => source is not null
            && source.Value.ScopeRef == owner && source.Value.AgentUid == agent.Uid && source.Value.AgentName == agent.Name
            && source.Value.AgentNamespace == agent.Namespace && source.Value.AgentVersion == agent.Generation;

        var canonicalName = AgentRevision.NameFor(agent.Name, agent.Generation);
        var exact = new ScopedResourceAddress(owner, agent.Namespace, AgentResourceKinds.AgentRevision, canonicalName);
        var canonical = await store.GetExactAsync<AgentRevision>(exact, ct);
        var suffixedName = AgentRevision.NameFor(agent.Name, agent.Generation, agent.Uid);
        var suffixed = await store.GetExactAsync<AgentRevision>(exact with { Name = suffixedName }, ct);
        var primary = BelongsToAgent(canonical);
        var secondary = BelongsToAgent(suffixed);
        if (primary == secondary) return null;
        return primary ? canonical : suffixed;
    }

    private async Task<AdoptionProfileRead> ReadAdoptionProfileAsync(ResolvedResourceDependency pin, ResourceScopeRef owner, CancellationToken ct)
    {
        var address = new ScopedResourceAddress(pin.ScopeRef, pin.Namespace, ModelResourceKinds.ModelProfile, pin.Name);
        var profile = await store.GetExactAsync<ModelProfileResource>(address, ct);
        if (profile is null)
            return new(AgentModelProfileAdoptionStatus.Denied, "model-profile-unavailable");
        if (profile.Value.Uid != pin.Uid || profile.Value.Generation < pin.Generation)
            return new(AgentModelProfileAdoptionStatus.Conflict, "model-profile-identity-changed");
        if (pin.ScopeRef == owner)
            return new(AgentModelProfileAdoptionStatus.Eligible, "profile-usable", profile);

        var policy = await accessPolicies.GetAsync(pin.Uid, ct);
        if (policy is null || !await CanUseAdoptionDependencyAsync(AdoptionStamp(profile), owner, ct))
            return new(AgentModelProfileAdoptionStatus.Denied, "model-profile-use-required");
        var current = await accessPolicies.GetAsync(pin.Uid, ct);
        if (current?.ETag != policy.ETag)
            return new(AgentModelProfileAdoptionStatus.Conflict, "model-profile-policy-changed");
        return new(AgentModelProfileAdoptionStatus.Eligible, "profile-usable", profile, policy.ETag);
    }

    private async Task<AdoptionDependencyRead?> ReadAdoptionOtherDependenciesAsync(
        ResolvedAgentDefinition definition, ResourceScopeRef owner, CancellationToken ct)
    {
        var dependencies = new List<AgentAdoptionResourceVersion>();
        var useProofs = new List<AgentAdoptionUseProof>();
        if (definition.RuntimeProfilePin is not { } runtime || await ReadAdoptionPinAsync<RuntimeProfileResource>(runtime, ct) is not { } runtimeStamp
            || !await AddAsync(runtimeStamp))
            return null;

        var inheritedDirectTools = definition.ToolPins.Where(pin => pin.ScopeRef != owner).ToList();
        foreach (var assignment in definition.ToolSetAssignments)
        {
            var version = await toolSets.GetVersionExactAsync(assignment.ToolSetScopeRef,
                assignment.ToolSetNamespace, assignment.ToolSetName, assignment.Version, ct);
            if (version is null || version.Value.Uid != assignment.ToolSetUid || version.Value.Generation != assignment.ToolSetGeneration
                || version.Value.DefinitionHash != assignment.DefinitionHash)
                return null;
            var set = await store.GetExactAsync<ToolSetResource>(new(assignment.ToolSetScopeRef, assignment.ToolSetNamespace,
                ToolResourceKinds.ToolSet, assignment.ToolSetName), ct);
            if (set is null || set.Value.Uid != version.Value.ToolSetUid || !await AddAsync(AdoptionStamp(set)))
                return null;
            dependencies.Add(AdoptionStamp(version));
            foreach (var member in version.Value.Members.Where(member => assignment.Members.Contains(
                         ToolResourceIdentity.CatalogId(member.ToolNamespace, member.ToolName), StringComparer.Ordinal)))
                inheritedDirectTools.Remove(new(member.ToolUid, member.ToolScopeRef, member.ToolNamespace,
                    ToolResourceKinds.Tool, member.ToolName, member.ToolGeneration));
        }
        foreach (var tool in definition.ToolPins)
        {
            var stamp = await ReadAdoptionPinAsync<ToolResource>(tool, ct);
            if (stamp is null || !await AddAsync(stamp, inheritedDirectTools.Contains(tool)))
                return null;
        }
        foreach (var binding in definition.SchemaBindings.Values)
        {
            if (binding.Source is null) continue;
            if (schemas is null || binding.Source.ScopeRef is not { } scope || binding.Source.Namespace is not { } ns)
                return null;
            var schema = await store.GetExactAsync<SchemaResource>(new(scope, ns, SchemaResourceKinds.Schema, binding.Source.Name), ct);
            if (schema is null || schema.Value.Uid != binding.SchemaUid || !await AddAsync(AdoptionStamp(schema)))
                return null;
            var version = await schemas.GetVersionAsync(scope, ns, binding.Source.Name, binding.Source.Version, ct);
            if (version is null || version.Value.SchemaUid != binding.SchemaUid || version.Value.SchemaGeneration != binding.SchemaGeneration
                || version.Value.DefinitionHash != (binding.ParentDefinitionHash ?? binding.DefinitionHash))
                return null;
            dependencies.Add(AdoptionStamp(version));
        }
        var versions = dependencies.Distinct().OrderBy(stamp => stamp.Scope.Value, StringComparer.Ordinal)
            .ThenBy(stamp => stamp.Namespace.Value, StringComparer.Ordinal).ThenBy(stamp => stamp.Kind, StringComparer.Ordinal)
            .ThenBy(stamp => stamp.Name, StringComparer.Ordinal).ToArray();
        var proofs = useProofs.Distinct().OrderBy(proof => proof.Resource.Uid).ToArray();
        if (proofs.Select(proof => proof.Resource.Uid).Distinct().Count() != proofs.Length) return null;
        return new(versions, proofs);

        async Task<bool> AddAsync(AgentAdoptionResourceVersion stamp, bool checkUse = true)
        {
            if (checkUse && stamp.Scope != owner)
            {
                var proof = await ReadAdoptionDependencyUseProofAsync(stamp, owner, ct);
                if (proof is null) return false;
                useProofs.Add(proof);
            }
            dependencies.Add(stamp);
            return true;
        }
    }

    private async Task<AgentAdoptionUseProof?> ReadAdoptionDependencyUseProofAsync(
        AgentAdoptionResourceVersion dependency, ResourceScopeRef owner, CancellationToken ct)
    {
        var identity = await store.GetIdentityByUidAsync(dependency.Uid, ct);
        if (identity is null || AdoptionStamp(identity) != dependency) return null;
        var policySource = dependency;
        if (identity.AccessPolicySource is { } link)
        {
            var source = await store.GetIdentityByUidAsync(link.Uid, ct);
            if (source is null || source.Uid == dependency.Uid || source.ScopeRef != dependency.Scope || source.AccessPolicySource is not null
                || source.ScopeRef != link.OwnerScopeRef || source.Namespace != link.Namespace || source.Kind != link.Kind
                || link.Generation is { } generation && generation != source.Generation
                || link.Version is { } version && version != source.Version)
                return null;
            policySource = AdoptionStamp(source);
        }

        var policy = await accessPolicies.GetAsync(policySource.Uid, ct);
        if (policy is null || !await CanUseAdoptionDependencyAsync(dependency, owner, ct)) return null;
        var current = await accessPolicies.GetAsync(policySource.Uid, ct);
        return current?.ETag == policy.ETag ? new(dependency, policySource, policy.ETag) : null;
    }

    private async Task<AgentAdoptionResourceVersion?> ReadAdoptionPinAsync<T>(ResolvedResourceDependency pin, CancellationToken ct) where T : Resource
    {
        var current = await store.GetExactAsync<T>(new(pin.ScopeRef, pin.Namespace, pin.Kind, pin.Name), ct);
        return current is not null && current.Value.Uid == pin.Uid && current.Value.Generation == pin.Generation
            ? AdoptionStamp(current)
            : null;
    }

    private async Task<bool> CanUseAdoptionDependencyAsync(AgentAdoptionResourceVersion dependency, ResourceScopeRef owner, CancellationToken ct) =>
        dependency.Scope == owner || (await accessPolicies.EvaluateReadOnlyAsync(new ResourceAccessIdentity(dependency.Uid,
            dependency.Scope, dependency.Namespace, dependency.Kind, dependency.Generation), owner, ResourceAccessAction.Use, ct)).Allowed;

    private AgentDeploymentSpec? FindAdoptionPublicationSpec(AgentResource agent, AgentRevision source)
    {
        // Existing revisions contain the hash but do not persist the hosting mode that contributed to it.
        foreach (var mode in Enum.GetValues<AgentHostingMode>())
        {
            var spec = new AgentDeploymentSpec
            {
                Environment = "worker",
                HostingMode = mode,
                RuntimeProfileName = source.Definition.RuntimeProfileName,
                RuntimeProfileNamespace = source.Definition.RuntimeProfileNamespace
            };
            if (CompileAdoptionRevision(agent, source.Definition, spec, source.Definition.ModelProfilePin!).DefinitionHash == source.DefinitionHash)
                return spec;
        }
        return null;
    }

    private ResolvedAgentDefinition CompileAdoptionRevision(AgentResource agent, ResolvedAgentDefinition source,
        AgentDeploymentSpec spec, ResolvedResourceDependency profile) =>
        compiler.Compile(agent, spec, source.ToolPins.Select(pin => new ResourceReference(pin.Name, pin.ScopeRef, pin.Namespace)).ToArray(),
            source.ToolSetAssignments, source.ToolPins, profile, source.RuntimeProfilePin);

    private static AgentAdoptionResourceVersion AdoptionStamp<T>(StoredResource<T> stored) where T : Resource =>
        new(stored.Value.ScopeRef!.Value, stored.Value.Namespace, stored.Value.Kind, stored.Value.Name,
            stored.Value.Uid, stored.Value.Generation, stored.ETag);

    private static AgentAdoptionResourceVersion AdoptionStamp(ResourceIdentitySnapshot identity) =>
        new(identity.ScopeRef, identity.Namespace, identity.Kind, identity.Name, identity.Uid, identity.Generation, identity.ETag);

    private sealed record AdoptionDependencyRead(IReadOnlyList<AgentAdoptionResourceVersion> Versions,
        IReadOnlyList<AgentAdoptionUseProof> UseProofs);

    private sealed record AdoptionProfileRead(AgentModelProfileAdoptionStatus Status, string Reason,
        StoredResource<ModelProfileResource>? Profile = null, string? PolicyETag = null);
}
