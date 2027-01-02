using System.Data;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Models;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

internal sealed class AgentModelProfileAdoptionReceiptRow
{
    public required string OwnerScopeRef { get; set; }
    public Guid ActionId { get; set; }
    public required string Payload { get; set; }
}

public sealed partial class PostgreSqlResourceStore
{
    public async Task<AgentModelProfileAdoptionReceipt?> FindReceiptAsync(ResourceScopeRef ownerScope, Guid actionId,
        CancellationToken cancellationToken)
    {
        EnsureCanWrite(ownerScope);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadAdoptionReceiptAsync(context, ownerScope, actionId, cancellationToken);
    }

    public async Task<AgentModelProfileAdoptionCommit> CommitAsync(AgentModelProfileAdoptionWrite write,
        CancellationToken cancellationToken)
    {
        if (write.ActionId == Guid.Empty) throw new ArgumentException("An Agent adoption action must have a stable identity.", nameof(write));
        var evidence = write.Evidence;
        EnsureCanWrite(evidence.Agent.Scope);
        await using var strategyContext = await contextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(token => CommitAdoptionAsync(write, token), cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return AdoptionConflict(evidence, "agent_publication_conflict");
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            var existing = await FindReceiptAsync(evidence.Agent.Scope, write.ActionId, cancellationToken);
            return existing is null ? AdoptionConflict(evidence, "agent_publication_conflict")
                : ReplayAdoption(existing, evidence);
        }
        catch (DbUpdateException)
        {
            return new(new(evidence, new(AgentModelProfileAdoptionStatus.Failed, "adoption_storage_failed")), false);
        }
    }

    private async Task<AgentModelProfileAdoptionCommit> CommitAdoptionAsync(AgentModelProfileAdoptionWrite write,
        CancellationToken cancellationToken)
    {
        var evidence = write.Evidence;
        var owner = evidence.Agent.Scope;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (await ReadAdoptionReceiptAsync(context, owner, write.ActionId, cancellationToken) is { } existing)
            return ReplayAdoption(existing, evidence);

        var useProofs = evidence.OtherDependencyUseProofs ?? [];
        var readSet = new[] { evidence.Agent, evidence.SourceRevision, evidence.ProposedProfile }
            .Concat(evidence.OtherDependencies).Concat(useProofs.Select(proof => proof.PolicySource))
            .Concat(evidence.PackSwitch is { } change ? [change.PreviousProfile] : []).ToArray();
        var uids = readSet.Select(value => value.Uid).Distinct().ToArray();
        // Writers of any selected resource wait until the read set and publication commit together.
        var documents = await context.Documents.FromSqlInterpolated($"""
            SELECT * FROM management."ControlPlaneResources" WHERE "Uid" = ANY({uids})
            ORDER BY "Uid" FOR UPDATE
            """).Include(value => value.Scope).ToDictionaryAsync(value => value.Uid, cancellationToken);
        if (await ReadAdoptionReceiptAsync(context, owner, write.ActionId, cancellationToken) is { } concurrent)
            return ReplayAdoption(concurrent, evidence);
        if (readSet.Any(value => !documents.TryGetValue(value.Uid, out var document) || !MatchesAdoptionVersion(document, value)))
            return AdoptionConflict(evidence, "resource_evidence_changed");
        if (evidence.Agent.Kind != AgentResourceKinds.Agent || evidence.SourceRevision.Kind != AgentResourceKinds.AgentRevision
            || evidence.ProposedProfile.Kind != ModelResourceKinds.ModelProfile)
            return AdoptionConflict(evidence, "resource_evidence_changed");

        var agentRow = documents[evidence.Agent.Uid];
        var sourceRow = documents[evidence.SourceRevision.Uid];
        var profileRow = documents[evidence.ProposedProfile.Uid];
        var agent = DeserializeValue<AgentResource>(agentRow);
        var source = DeserializeValue<AgentRevision>(sourceRow);
        if (sourceRow.ScopeId != agentRow.ScopeId || source.Namespace != agent.Namespace || source.AgentUid != agentRow.Uid
            || source.AgentVersion != agent.Generation || source.DefinitionHash != evidence.SourceDefinitionHash
            || source.Definition.ModelProfilePin != evidence.PinnedProfile || !evidence.MatchesProfileSelection())
            return AdoptionConflict(evidence, "resource_evidence_changed");
        if (evidence.PackSwitch is { } pack)
        {
            var previous = DeserializeValue<ModelProfileResource>(documents[pack.PreviousProfile.Uid]);
            var successor = DeserializeValue<ModelProfileResource>(profileRow);
            if (!evidence.MatchesPackAuthority(agent.Governance, source.Governance, previous.Governance, successor.Governance,
                    governanceContext.CurrentFor(evidence.Agent.Address), governanceContext.GetBootstrapApplication(evidence.Agent.Address)))
                return new(new(evidence, new(AgentModelProfileAdoptionStatus.Denied, "pack_agent_authority_required")), false);
        }
        else if (agent.Governance.IsManaged || source.Governance.IsManaged)
            return new(new(evidence, new(AgentModelProfileAdoptionStatus.Unsupported, "managed_agent")), false);
        if (!await CanUseAdoptionResourceAsync(context, agentRow.Scope, profileRow, evidence.ProfileAccessPolicyETag, cancellationToken))
            return new(new(evidence, new(AgentModelProfileAdoptionStatus.Denied, "profile_access_denied")), false);
        var requiredUse = RequiredAdoptionUseProofs(source.Definition, owner, documents);
        if (requiredUse is null || requiredUse.Count != useProofs.Count || !requiredUse.SetEquals(useProofs.Select(proof => proof.Resource.Uid))
            || useProofs.Any(proof => !evidence.OtherDependencies.Contains(proof.Resource)))
            return AdoptionConflict(evidence, "dependency_use_evidence_changed");
        if (!await CanUseRetainedAdoptionDependenciesAsync(context, agentRow.Scope, documents, useProofs, cancellationToken))
            return new(new(evidence, new(AgentModelProfileAdoptionStatus.Denied, "dependency_access_denied")), false);

        AgentModelProfileAdoptionReceipt receipt;
        if (evidence.PackSwitch is null && write.Agent is null && write.Revision is null
            && evidence.PinnedProfile.Generation == evidence.ProposedProfile.Generation)
        {
            receipt = new(evidence, new(AgentModelProfileAdoptionStatus.Unchanged, "profile_is_current",
                new(evidence.Agent, evidence.SourceRevision, source.DefinitionHash, evidence.ProposedProfile)));
        }
        else if (write.Agent is { } nextAgent && write.Revision is { } nextRevision
            && (evidence.PackSwitch is not null || evidence.PinnedProfile.Generation < evidence.ProposedProfile.Generation))
        {
            var generation = checked(agent.Generation + 1);
            var normalName = AgentRevision.NameFor(agent.Name, generation);
            var suffixedName = AgentRevision.NameFor(agent.Name, generation, agentRow.Uid);
            if (nextAgent.Generation != generation || nextAgent.Uid != agentRow.Uid || nextAgent.ScopeRef != owner
                || nextRevision.Kind != AgentResourceKinds.AgentRevision || nextRevision.AgentUid != agentRow.Uid
                || nextRevision.AgentVersion != generation || nextRevision.ScopeRef != owner
                || nextRevision.Namespace != agent.Namespace || (nextRevision.Name != normalName && nextRevision.Name != suffixedName)
                || await context.Documents.FromSqlInterpolated($"""
                    SELECT * FROM management."ControlPlaneResources" WHERE "ScopeId" = {agentRow.ScopeId}
                        AND "Kind" = {AgentResourceKinds.AgentRevision}
                        AND "Payload"::jsonb->>'agentUid' = {agentRow.Uid.ToString()}
                        AND ("Payload"::jsonb->>'agentVersion')::bigint = {generation}
                    """).AnyAsync(cancellationToken))
                return AdoptionConflict(evidence, "agent_publication_conflict");

            var now = timeProvider.GetUtcNow();
            var adoptedPin = evidence.AdoptedPin;
            var revision = nextRevision with
            {
                ModelProfileAdoptionSource = sourceRow.Uid,
                Governance = evidence.PackSwitch is null ? ResourceGovernance.User : source.Governance with { AppliedBy = null },
                Definition = source.Definition with
                {
                    AgentVersion = generation,
                    ModelProfileName = evidence.PackSwitch is null ? source.Definition.ModelProfileName : adoptedPin.Name,
                    ModelProfileNamespace = evidence.PackSwitch is null ? source.Definition.ModelProfileNamespace : adoptedPin.Namespace,
                    ModelProfilePin = adoptedPin,
                    DefinitionHash = nextRevision.DefinitionHash
                }
            };
            var definition = evidence.PackSwitch is null ? agent.Definition : agent.Definition with
            { ModelProfile = new(adoptedPin.Name, adoptedPin.ScopeRef, adoptedPin.Namespace) };
            var versionedAgent = ApplySystemState(agent with { Definition = definition, Generation = generation, Status = nextAgent.Status },
                agentRow.Uid, owner, NewETag());
            var versionedRevision = ApplySystemState(revision, Guid.NewGuid(), owner, NewETag());
            agentRow.Payload = JsonSerializer.Serialize(versionedAgent, JsonOptions);
            agentRow.ETag = versionedAgent.ETag!;
            agentRow.UpdatedAt = now;
            context.Documents.Add(new()
            {
                StorageKey = versionedRevision.Uid.ToString("N"),
                Uid = versionedRevision.Uid,
                Kind = AgentResourceKinds.AgentRevision,
                Name = versionedRevision.Name,
                Namespace = versionedRevision.Namespace.Value,
                ScopeId = agentRow.ScopeId,
                Scope = agentRow.Scope,
                Payload = JsonSerializer.Serialize(versionedRevision, JsonOptions),
                ETag = versionedRevision.ETag!,
                UpdatedAt = now
            });
            receipt = new(evidence, new(AgentModelProfileAdoptionStatus.Published, "profile_adopted",
                new(AdoptionVersion(versionedAgent, owner), AdoptionVersion(versionedRevision, owner),
                    versionedRevision.DefinitionHash, evidence.ProposedProfile)));
        }
        else
        {
            return AdoptionConflict(evidence, "resource_evidence_changed");
        }

        context.AgentModelProfileAdoptionReceipts.Add(new()
        {
            OwnerScopeRef = owner.Value,
            ActionId = write.ActionId,
            Payload = JsonSerializer.Serialize(receipt, JsonOptions)
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(receipt, true);
    }

    private static async Task<AgentModelProfileAdoptionReceipt?> ReadAdoptionReceiptAsync(ResourceManagementDbContext context,
        ResourceScopeRef ownerScope, Guid actionId, CancellationToken cancellationToken)
    {
        var row = await context.AgentModelProfileAdoptionReceipts.AsNoTracking().SingleOrDefaultAsync(
            value => value.OwnerScopeRef == ownerScope.Value && value.ActionId == actionId, cancellationToken);
        return row is null ? null : JsonSerializer.Deserialize<AgentModelProfileAdoptionReceipt>(row.Payload, JsonOptions)
            ?? throw new InvalidOperationException("The stored Agent Model Profile adoption receipt is invalid.");
    }

    private static bool MatchesAdoptionVersion(ControlPlaneDocument document, AgentAdoptionResourceVersion version)
    {
        if (document.Scope.Ref != version.Scope.Value || document.Namespace != version.Namespace.Value || document.Kind != version.Kind
            || document.Name != version.Name || document.ETag != version.ETag) return false;
        using var payload = JsonDocument.Parse(document.Payload);
        var generation = payload.RootElement.TryGetProperty("generation", out var value) && value.TryGetInt64(out var number) ? number : 0;
        return generation == version.Generation;
    }

    private static HashSet<Guid>? RequiredAdoptionUseProofs(ResolvedAgentDefinition source, ResourceScopeRef owner,
        IReadOnlyDictionary<Guid, ControlPlaneDocument> documents)
    {
        var required = new HashSet<Guid>();
        if (source.RuntimeProfilePin is { } runtime && runtime.ScopeRef != owner)
            required.Add(runtime.Uid);

        var inheritedDirectTools = source.ToolPins.Where(pin => pin.ScopeRef != owner).ToList();
        foreach (var assignment in source.ToolSetAssignments)
        {
            if (!documents.TryGetValue(assignment.ToolSetUid, out var document) || document.Kind != ToolResourceKinds.ToolSetVersion)
                return null;
            var published = DeserializeValue<ToolSetVersionResource>(document);
            if (assignment.ToolSetScopeRef != owner)
                required.Add(published.ToolSetUid);
            foreach (var member in published.Members.Where(member => assignment.Members.Contains(
                         ToolResourceIdentity.CatalogId(member.ToolNamespace, member.ToolName), StringComparer.Ordinal)))
                inheritedDirectTools.Remove(new(member.ToolUid, member.ToolScopeRef, member.ToolNamespace,
                    ToolResourceKinds.Tool, member.ToolName, member.ToolGeneration));
        }
        required.UnionWith(inheritedDirectTools.Select(pin => pin.Uid));
        foreach (var binding in source.SchemaBindings.Values)
        {
            if (binding.Source is null) continue;
            if (binding.Source.ScopeRef is not { } scope || binding.SchemaUid is not { } uid) return null;
            if (scope != owner) required.Add(uid);
        }
        return required;
    }

    private static async Task<bool> CanUseRetainedAdoptionDependenciesAsync(ResourceManagementDbContext context,
        ResourceScopeRow owner, IReadOnlyDictionary<Guid, ControlPlaneDocument> documents, IReadOnlyList<AgentAdoptionUseProof> proofs,
        CancellationToken cancellationToken)
    {
        if (proofs.Count == 0) return true;
        var sources = await LoadAccessPolicySourcesAsync(context, proofs.Select(proof => documents[proof.Resource.Uid]), cancellationToken);
        foreach (var proof in proofs.OrderBy(proof => proof.PolicySource.Uid))
        {
            var sourceUid = sources.TryGetValue(proof.Resource.Uid, out var source) ? source.Document.Uid : proof.Resource.Uid;
            if (sourceUid != proof.PolicySource.Uid || !await CanUseAdoptionResourceAsync(context, owner, documents[sourceUid],
                    proof.PolicyETag, cancellationToken)) return false;
        }
        return true;
    }

    private static async Task<bool> CanUseAdoptionResourceAsync(ResourceManagementDbContext context, ResourceScopeRow owner,
        ControlPlaneDocument resource, string? policyETag, CancellationToken cancellationToken)
    {
        if (resource.ScopeId == owner.Id) return policyETag is null;
        var scopes = await VisibleScopeIdsAsync(context, owner, cancellationToken);
        if (!scopes.Contains(resource.ScopeId)) return false;
        var policy = await context.ResourceAccessPolicies.FromSqlInterpolated($"""
            SELECT * FROM management."ResourceAccessPolicies" WHERE "ResourceUid" = {resource.Uid} FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (policy is null || policy.ETag != policyETag || !MatchesAccessIdentity(policy, resource)) return false;
        var propagationScopes = scopes.Skip(1).TakeWhile(value => value != resource.ScopeId).ToArray();
        var propagationTargets = await context.ResourceScopes.AsNoTracking().Where(value => propagationScopes.Contains(value.Id))
            .Select(value => value.Ref).ToArrayAsync(cancellationToken);
        var grants = JsonSerializer.Deserialize<ResourceAccessGrant[]>(policy.GrantsJson, JsonOptions) ?? [];
        return grants.Any(grant => grant.Actions.Contains(ResourceAccessAction.Use)
            && (grant.TargetScopeRef.Value == owner.Ref || grant.IncludeDescendants && propagationTargets.Contains(grant.TargetScopeRef.Value)));
    }

    private static AgentAdoptionResourceVersion AdoptionVersion(Resource value, ResourceScopeRef owner) =>
        new(owner, value.Namespace, value.Kind, value.Name, value.Uid, value.Generation, value.ETag!);

    private static AgentModelProfileAdoptionCommit ReplayAdoption(AgentModelProfileAdoptionReceipt receipt,
        AgentModelProfileAdoptionEvidence evidence) => receipt.Evidence.Matches(evidence)
        ? new(receipt, false) : AdoptionConflict(evidence, "action_identity_reused");

    private static AgentModelProfileAdoptionCommit AdoptionConflict(AgentModelProfileAdoptionEvidence evidence, string reason) =>
        new(new(evidence, new(AgentModelProfileAdoptionStatus.Conflict, reason)), false);
}
