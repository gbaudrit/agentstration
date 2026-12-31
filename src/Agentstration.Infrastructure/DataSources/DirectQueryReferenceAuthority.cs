using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.DataSources;

/// <summary>Reopens only the accepted, principal-bound page. A missing cursor never starts a fresh acquisition.</summary>
internal sealed class DirectQueryReferenceAuthority(IServiceScopeFactory services) : IRuntimeDirectQueryAuthority
{
    public async Task<RuntimeAuthorizedQueryPage?> ReadAsync(
        RuntimeDirectQueryRead evidence, RuntimeQuerySourceTool tool, CancellationToken ct)
    {
        var direct = !evidence.IsSnapshot && !evidence.IsMaterialized;
        if (string.IsNullOrEmpty(evidence.ProtectedPage) || string.IsNullOrEmpty(evidence.Publication) ||
            evidence.IsSnapshot && evidence.IsMaterialized ||
            (evidence.IsSnapshot ? evidence.AcquisitionUid != Guid.Empty || evidence.Acquisition.Length != 0
                : evidence.AcquisitionUid == Guid.Empty || direct && evidence.Publication != evidence.Acquisition)) return null;
        using var lifetime = services.CreateScope();
        var provider = lifetime.ServiceProvider;
        var current = provider.GetRequiredService<ICurrentRequestContext>();
        if (current.AccessMode is not (ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.TenantAdministration or ControlPlaneAccessMode.Workspace) ||
            current.Current.PrincipalId != evidence.Principal || current.Current.WorkspaceId != evidence.Workspace ||
            current.Current.TenantId != evidence.Tenant) return null;
        var consumer = evidence.Consumer;
        if (consumer.Kind switch
        {
            ResourceScopeKind.Workspace => current.AccessMode != ControlPlaneAccessMode.Workspace || consumer.TargetId != evidence.Workspace,
            ResourceScopeKind.Tenant => current.AccessMode != ControlPlaneAccessMode.TenantAdministration || consumer.TargetId != evidence.Tenant,
            ResourceScopeKind.Instance => current.AccessMode != ControlPlaneAccessMode.Instance,
            _ => true
        }) return null;
        var resources = provider.GetRequiredService<IResourceStore>();
        var stored = await resources.GetExactAsync<ToolResource>(
            new(tool.Scope, tool.Namespace, ToolResourceKinds.Tool, tool.Name), ct);
        if (stored is null || stored.Value.Uid != tool.Uid || stored.Value.Generation != tool.Generation ||
            !stored.Value.Definition.Enabled) return null;
        if (stored.Value.Definition.Provider is not { ScopeRef: { } providerScope, Namespace: { } providerNamespace } reference)
            return null;
        var currentProvider = (await resources.GetExactAsync<ToolProviderResource>(
            new(providerScope, providerNamespace, ToolResourceKinds.ToolProvider, reference.Name), ct))?.Value;
        if (currentProvider is null || currentProvider.Uid != tool.ProviderUid ||
            currentProvider.Generation != tool.ProviderGeneration || !currentProvider.Definition.Enabled)
            return null;
        var policies = provider.GetRequiredService<IResourceAccessPolicyService>();
        if (!(await policies.EvaluateAsync(new(tool.Uid, tool.Scope, tool.Namespace, stored.Value.Kind, tool.Generation),
                consumer, ResourceAccessAction.Use, ct)).Allowed ||
            !(await policies.EvaluateAsync(new(currentProvider.Uid, providerScope, providerNamespace, currentProvider.Kind,
                currentProvider.Generation), consumer, ResourceAccessAction.Use, ct)).Allowed)
            return null;

        var query = JsonSerializer.Deserialize<DataSourceQueryReference>(evidence.QueryReference, JsonSerializerOptions.Web);
        if (query?.Version is null) return null;
        var version = await provider.GetRequiredService<DataSourceQueryService>().ResolveAsync(query, ct);
        if (version.Uid != evidence.VersionUid || version.DefinitionDigest != evidence.DefinitionDigest ||
            version.ContractDigest != evidence.ContractDigest || !version.Definition.Enabled ||
            version.Definition.Selection is not { StorePublication: null } selection ||
            evidence.IsSnapshot != (version.Definition.Snapshot is not null) || selection.Direct != direct) return null;
        var relays = provider.GetRequiredService<DataSourceQueryToolService>();
        if (!await relays.IsPublicationOwnerEnabledAsync(stored.Value, ct)) return null;
        if (selection.Source.ScopeRef is not { } owner || selection.Source.Namespace is not { } ns) return null;
        var source = await provider.GetRequiredService<DataSourceManagementService>()
            .ResolveForUseAsync(ns, selection.Source.Name, owner, consumer, ct);
        if (!source.Value.Definition.Enabled || source.Value.Uid != selection.SourceUid) return null;
        DataSourceDocumentQueryResult result;
        try
        {
            if (evidence.IsSnapshot)
                result = await relays.ReadSnapshotPageAsync(stored.Value, version, evidence.ProtectedPage, ct);
            else
            {
                await relays.ValidateRetainedUseAsync(stored.Value, source.Value, version, ct);
                var documents = provider.GetRequiredService<DataSourceDocumentAccessService>();
                result = evidence.IsMaterialized
                    ? await documents.ReadMaterializedPageAsync(selection, evidence.ProtectedPage, ct)
                    : await documents.QueryAsync(selection, new() { Cursor = evidence.ProtectedPage }, ct);
            }
        }
        catch (DataSourceValidationException) { return null; }
        if (result.AcquisitionId != evidence.Acquisition || result.AcquisitionUid != evidence.AcquisitionUid ||
            result.PublicationId != evidence.Publication || result.Contract != selection.Contract) return null;
        return new(JsonSerializer.SerializeToElement(result.Page.Documents, JsonSerializerOptions.Web), version.Shape?.RowSchema);
    }
}
