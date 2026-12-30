using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        var disposition = await InspectAsync(definition, existing?.Value, cancellationToken);
        if (disposition != BootstrapResourceDisposition.Create) return new(disposition);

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
        var disposition = await InspectAsync(definition, existing?.Value, cancellationToken);
        if (disposition == BootstrapResourceDisposition.Conflict) return BootstrapResourceApplyResult.Conflict;
        if (disposition == BootstrapResourceDisposition.Skip) return BootstrapResourceApplyResult.Skipped;
        if (existing is not null)
        {
            await service.PublishAsync(scope, definition.Name, definition.Namespace, definition.Definition.Version,
                cancellationToken, existing.ETag);
        }
        else
        {
            await service.PutAsync(definition, ifMatch: null, ifNoneMatch: true, cancellationToken);
        }

        return BootstrapResourceApplyResult.Created;
    }

    private async Task<BootstrapResourceDisposition> InspectAsync(ToolDefinitionResource desired, ToolDefinitionResource? draft,
        CancellationToken cancellationToken)
    {
        if (!desired.Definition.Publish)
            return draft is null ? BootstrapResourceDisposition.Create : BootstrapResourceDisposition.Skip;
        if (draft is not null && (!draft.Definition.Publish || draft.Generation != 1
            || draft.Metadata.Annotations.GetValueOrDefault(DraftProvenance) != desired.Metadata.Annotations[DraftProvenance]))
            return BootstrapResourceDisposition.Skip;

        var scope = desired.ScopeRef!.Value;
        var version = ToolDefinitionService.VersionName(desired.Name, desired.Definition.Version);
        var publication = await service.GetPublicationAsync(version, desired.Namespace, scope, cancellationToken);
        var tool = await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(scope, desired.Namespace,
            ToolResourceKinds.Tool, PublishedToolName(desired)), cancellationToken);
        if (publication is null)
            return tool is null ? BootstrapResourceDisposition.Create : BootstrapResourceDisposition.Conflict;
        if (draft is null || publication.Value.DefinitionUid != draft.Uid || publication.Value.DefinitionName != draft.Name)
            return BootstrapResourceDisposition.Conflict;
        if (tool is null) return BootstrapResourceDisposition.Create;

        var binding = tool.Value.Definition;
        return binding.ExternalId == publication.Value.Name
            && binding.Provider == new ResourceReference(AgentstrationToolProvider.Name, scope, desired.Namespace)
            && Matches("agentstration.toolDefinitionUid", draft.Uid)
            && Matches("agentstration.toolPublicationUid", publication.Value.Uid)
            ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Conflict;

        bool Matches(string key, Guid uid) => binding.Metadata.TryGetValue(key, out var value)
            && value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var actual) && actual == uid;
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
