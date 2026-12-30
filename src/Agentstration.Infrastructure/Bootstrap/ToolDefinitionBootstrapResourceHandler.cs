using Agentstration.ResourceManagement.Contracts;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class ToolDefinitionBootstrapResourceHandler(ToolDefinitionService service) : IBootstrapResourceHandler
{
    public string Kind => ToolResourceKinds.ToolDefinition;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
    {
        var definition = Parse(resource, operation);
        if (await service.GetExactAsync(definition.Name, definition.Namespace, definition.ScopeRef!.Value, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);

        ToolDefinitionService.Validate(definition);
        if (definition.Definition.Publish)
        {
            var version = ToolDefinitionService.VersionName(definition.Name, definition.Definition.Version);
            var toolName = AgentstrationToolProvider.ToolResourceName(version);
            planning.Register(ToolResourceKinds.Tool, toolName, WorkspaceBootstrapResource.PlanningParent(definition.Namespace));
        }
        return WorkspaceBootstrapResource.Created(planning, Kind, definition.Name, definition.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        var definition = Parse(resource, operation);
        if (await service.GetExactAsync(definition.Name, definition.Namespace, definition.ScopeRef!.Value, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;

        await service.PutAsync(definition, ifMatch: null, ifNoneMatch: true, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private static ToolDefinitionResource Parse(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation) =>
        WorkspaceBootstrapResource.Parse<ToolDefinitionResource>(resource) with
        { ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation) };
}
