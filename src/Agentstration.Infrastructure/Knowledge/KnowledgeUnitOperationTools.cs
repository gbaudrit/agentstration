using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Client;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Knowledge;

internal sealed class KnowledgeUnitOperationTools(StoreBoundToolInvoker storeTools, DataSourceQueryToolService queries,
    IResourceStore resources, IResourceAccessPolicyService access, DataSourceManagementService dataSources) : IKnowledgeUnitOperationTools
{
    internal static bool SupportsDirectTool(StoreOperationRequirement operation) =>
        operation is { Operation: "acquire" or "query" or KnowledgeToolNames.ListSnapshots, Profile: null, ProfileVersion: null };

    public async Task<KnowledgeUnitToolContract?> DescribeAsync(KnowledgeBindingResource binding, KnowledgeUnitBinding unit,
        StoreOperationRequirement operation, CancellationToken ct)
    {
        var scope = binding.ScopeRef!.Value;
        if (unit.DataSource is { } source)
        {
            var listing = operation.Operation == KnowledgeToolNames.ListSnapshots;
            var contract = await DescribeDirectAsync(scope, source, listing ? unit.PublishedDiscoveryTool : unit.PublishedQueryTool, operation, ct);
            if (contract is null || operation.Operation == "acquire") return contract;
            var tool = (await resources.GetExactAsync<ToolResource>(contract.Source.Address, ct))?.Value;
            if (tool is null) return null;
            if (await queries.SnapshotAdmissionAsync(tool, null, ct) is { } snapshot)
            {
                if (listing != snapshot.Offer.Discovery) return null;
                var version = (await resources.GetExactAsync<KnowledgeVersionResource>(binding.Definition.Version.Address, ct))?.Value;
                if (version is null || version.Uid != binding.Definition.Version.Uid || version.Digest != binding.Definition.Version.Digest
                    || version.KnowledgeUid != snapshot.Policy.KnowledgeUid || version.Version != snapshot.Offer.Release
                    || !version.Units.Any(u => u.Uid == unit.UnitUid && u.Definition.Key == snapshot.Policy.Unit)) return null;
                return contract with
                {
                    Snapshot = snapshot.Offer,
                    MappingDigest = Convert.ToHexStringLower(SHA256.HashData(
                        JsonSerializer.SerializeToUtf8Bytes(new { contract.MappingDigest, snapshot.Offer, version.Digest })))
                };
            }
            return listing ? null : contract;
        }

        var profile = unit.StoreProfile;
        if (profile is null && unit.ExistingStore is { } existing)
        {
            var store = (await resources.GetExactAsync<StoreResource>(existing.Address, ct))?.Value;
            if (store?.Uid != existing.Uid) return null;
            profile = store.Definition.ProfileVersion;
        }
        if (profile is null) return null;
        try
        {
            var resolved = await storeTools.DescribeAsync(profile, operation, new(scope, binding.Address), ct);
            return Contract(resolved.Tool, resolved.Provider, resolved.MappingDigest, resolved.CallerSchema, resolved.Mapping.Output.Schema, profile);
        }
        catch (Exception exception) when (exception is StoreException or ToolResolutionException or ToolDefinitionValidationException or AepProtocolException)
        { return null; }
    }

    internal Task<KnowledgeUnitToolContract?> DescribeDirectAsync(ResourceScopeRef scope, KnowledgeDataSourceReference source,
        ResourceReference? toolReference, StoreOperationRequirement operation, CancellationToken ct) =>
        DescribeDirectAsync(scope, source, toolReference, operation, plannedReactivation: false, ct);

    internal Task<KnowledgeUnitToolContract?> DescribeForReactivationAsync(ResourceScopeRef scope, KnowledgeDataSourceReference source,
        ResourceReference toolReference, StoreOperationRequirement operation, CancellationToken ct) =>
        DescribeDirectAsync(scope, source, toolReference, operation, plannedReactivation: true, ct);

    private async Task<KnowledgeUnitToolContract?> DescribeDirectAsync(ResourceScopeRef scope, KnowledgeDataSourceReference source,
        ResourceReference? toolReference, StoreOperationRequirement operation, bool plannedReactivation, CancellationToken ct)
    {
        if (!SupportsDirectTool(operation)) return null;
        if (operation.Operation == "acquire")
            return await DescribeAcquisitionAsync(scope, source, ct);
        if (toolReference is not { ScopeRef: { } toolScope, Namespace: { } toolNamespace } selection)
            return null;
        var available = await queries.ListAsync(source.Address.ScopeRef, source.Uid, ct);
        var selected = available.Where(item => item.Tool == selection && !item.Generic && !item.Legacy
            && item.Acquisition is null && (item.Exposed || plannedReactivation && item.Managed))
            .Take(2).ToArray();
        if (selected is not [var query]
            || (query.Snapshot?.Discovery == true) != (operation.Operation == KnowledgeToolNames.ListSnapshots)) return null;
        var tool = (await resources.GetExactAsync<ToolResource>(new(toolScope, toolNamespace, ToolResourceKinds.Tool, selection.Name), ct))?.Value;
        if (tool is null || !tool.Definition.Enabled || tool.Definition.Schema is not { } schema
            || tool.Definition.Provider is not { ScopeRef: { } providerScope, Namespace: { } providerNamespace } providerRef)
            return null;
        var provider = (await resources.GetExactAsync<ToolProviderResource>(
            new(providerScope, providerNamespace, ToolResourceKinds.ToolProvider, providerRef.Name), ct))?.Value;
        if (provider?.Definition is not { Enabled: true, Mcp.Internal: true }
            || !await CanUseAsync(tool, scope, ct) || !await CanUseAsync(provider, scope, ct))
            return null;
        if (plannedReactivation)
        {
            var target = new ResourceReference(source.Address.Name, source.Address.ScopeRef, source.Address.Namespace);
            if (!query.Managed || !await queries.CanReactivateDefaultExposureAsync(tool, target, source.Uid, ct)) return null;
        }
        else if (!await queries.IsPublicationOwnerEnabledAsync(tool, ct)) return null;

        var evidence = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { source, query.QueryUid, query.ToolVersion, query.SelectedQueryVersion, schema.Input, schema.Output })));
        return Contract(tool, provider, evidence, schema.Input, schema.Output, null);
    }

    private async Task<KnowledgeUnitToolContract?> DescribeAcquisitionAsync(ResourceScopeRef scope,
        KnowledgeDataSourceReference source, CancellationToken ct)
    {
        if (source.Address.ScopeRef != scope) return null;
        var toolScope = scope.Kind == ResourceScopeKind.Workspace ? scope : ResourceScopeRef.Instance;
        var tool = (await resources.GetExactAsync<ToolResource>(new(toolScope, ResourceNamespace.Default,
            ToolResourceKinds.Tool, AgentstrationToolProvider.ToolResourceName(KnowledgeAcquireTool.Acquire.Name)), ct))?.Value;
        var provider = (await resources.GetExactAsync<ToolProviderResource>(new(toolScope, ResourceNamespace.Default,
            ToolResourceKinds.ToolProvider, AgentstrationToolProvider.Name), ct))?.Value;
        if (tool is null || !KnowledgeAcquireTool.Matches(tool) || provider?.Definition is not { Enabled: true, Mcp.Internal: true }
            || provider.Governance.ManagedBy is not { Kind: ResourceManagementAuthorityKind.Core, Reference: "tools.internal-mcp" }
            || !await CanUseAsync(tool, scope, ct) || !await CanUseAsync(provider, scope, ct))
            return null;
        var target = (await resources.GetExactAsync<DataSourceResource>(source.Address, ct))?.Value;
        if (target?.Uid != source.Uid || target.Generation != source.Generation
            || await dataSources.KnowledgeAcquisitionDigestAsync(target, ct) is not { } digest)
            return null;
        var definition = KnowledgeAcquireTool.Acquire;
        return Contract(tool, provider, digest, definition.InputSchema, definition.OutputSchema, null);
    }

    private async Task<bool> CanUseAsync(Resource resource, ResourceScopeRef consumer, CancellationToken ct) =>
        (await access.EvaluateAsync(new(resource.Uid, resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Generation),
            consumer, ResourceAccessAction.Use, ct)).Allowed;

    internal static KnowledgeUnitToolContract Contract(ToolResource tool, ToolProviderResource provider, string mapping,
        JsonElement input, JsonElement? output, StoreProfileVersionReference? profile)
    {
        var policy = tool.Definition.Execution;
        return new(new(Exact(tool), tool.Uid, tool.Generation, Exact(provider), provider.Uid, provider.Generation,
            tool.Definition.ExternalId ?? tool.Name), mapping, input, output, tool.Definition.DisplayName,
            tool.Definition.Description, tool.Definition.RequiresApproval, profile,
            new(policy.Mode == ToolExecutionMode.Deferred, policy.AttemptTimeout, policy.TotalTimeout));
    }

    private static ScopedResourceAddress Exact(Resource item) => new(item.ScopeRef!.Value, item.Namespace, item.Kind, item.Name);
}
