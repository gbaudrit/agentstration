using System.Security.Cryptography;
using System.Text;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class ToolDefinitionBootstrapResourceHandler(ToolDefinitionService service, IResourceStore store) : IBootstrapResourceHandler
{
    private const string DraftProvenance = "agentstration.io/bootstrap-tool-definition";

    public string Kind => ToolResourceKinds.ToolDefinition;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
    {
        var definition = Parse(resource, operation);
        var existing = await service.GetExactAsync(definition.Name, definition.Namespace, definition.ScopeRef!.Value, cancellationToken);
        if (existing is not null && !await CanResumePublicationAsync(definition, existing.Value, cancellationToken))
            return new(BootstrapResourceDisposition.Skip);

        ToolDefinitionService.Validate(definition);
        if (definition.Definition.Publish)
            planning.Register(ToolResourceKinds.Tool, PublishedToolName(definition), WorkspaceBootstrapResource.PlanningParent(definition.Namespace));
        return WorkspaceBootstrapResource.Created(planning, Kind, definition.Name, definition.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        var definition = Parse(resource, operation);
        var scope = definition.ScopeRef!.Value;
        var existing = await service.GetExactAsync(definition.Name, definition.Namespace, scope, cancellationToken);
        if (existing is not null)
        {
            if (!await CanResumePublicationAsync(definition, existing.Value, cancellationToken))
                return BootstrapResourceApplyResult.Skipped;

            await service.PublishAsync(scope, definition.Name, definition.Namespace, definition.Definition.Version,
                cancellationToken, existing.ETag);
        }
        else
        {
            await service.PutAsync(definition, ifMatch: null, ifNoneMatch: true, cancellationToken);
        }

        return BootstrapResourceApplyResult.Created;
    }

    private async Task<bool> CanResumePublicationAsync(ToolDefinitionResource desired, ToolDefinitionResource draft,
        CancellationToken cancellationToken)
    {
        if (!desired.Definition.Publish || !draft.Definition.Publish || draft.Generation != 1
            || draft.Metadata.Annotations.GetValueOrDefault(DraftProvenance) != desired.Metadata.Annotations[DraftProvenance])
            return false;

        var scope = desired.ScopeRef!.Value;
        var version = ToolDefinitionService.VersionName(desired.Name, desired.Definition.Version);
        var publication = await service.GetPublicationAsync(version, desired.Namespace, scope, cancellationToken);
        var tool = await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(scope, desired.Namespace,
            ToolResourceKinds.Tool, PublishedToolName(desired)), cancellationToken);
        return publication is null || tool is null;
    }

    private static string PublishedToolName(ToolDefinitionResource definition) =>
        AgentstrationToolProvider.ToolResourceName(ToolDefinitionService.VersionName(definition.Name, definition.Definition.Version));

    private static ToolDefinitionResource Parse(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation)
    {
        var definition = WorkspaceBootstrapResource.Parse<ToolDefinitionResource>(resource) with
        { ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation) };
        var annotations = new Dictionary<string, string>(definition.Metadata.Annotations, StringComparer.Ordinal);
        annotations.Remove(DraftProvenance);
        definition = definition with { Metadata = definition.Metadata with { Annotations = annotations } };
        if (definition.Definition.Publish)
        {
            var authored = $"{operation.ProfileName}\n{ResourceManifestSerializer.ToJson(definition)}";
            annotations[DraftProvenance] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(authored)));
        }

        return definition;
    }
}
