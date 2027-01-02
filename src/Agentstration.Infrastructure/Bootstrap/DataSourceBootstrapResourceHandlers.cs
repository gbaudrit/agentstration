using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class DataSourceProfileBootstrapResourceHandler(DataSourceProfileService service)
    : IBootstrapResourceHandler
{
    public string Kind => DataSourceResourceKinds.DataSourceProfile;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<DataSourceProfileResource>(resource);
        var scope = value.ScopeRef ?? TargetScope(operation);
        value = PrepareProfile(value, scope);
        if (await service.GetAsync(value.Namespace, value.Name, scope, cancellationToken) is { } existing)
        {
            if (value.Definition.AcquisitionFlow is { ScopeRef: not null, Namespace: not null, UseActiveVersion: false })
            {
                var version = value.Definition.Version;
                var published = existing.Value.ActiveVersion == version
                    ? await service.GetRevisionAsync(value.Namespace, value.Name, version, scope, cancellationToken) : null;
                if (published is null || published.Value.ProfileUid != existing.Value.Uid)
                    return new(BootstrapResourceDisposition.Conflict);
                if ((!SameDefinition(value.Definition, existing.Value.Definition)
                    || !SameDefinition(value.Definition, published.Value.Definition))
                    && (existing.Value.Governance.Origin.Kind != ResourceOriginKind.Extension
                        || !SameDefinition(value.Definition, QualifyPublishedReferences(existing.Value.Definition, published.Value))
                        || !SameDefinition(value.Definition, QualifyPublishedReferences(published.Value.Definition, published.Value))
                        || !await service.MatchesPublishedDependenciesAsync(scope, value.Namespace, value.Definition, published.Value, cancellationToken)))
                    return new(BootstrapResourceDisposition.Conflict);
            }
            return new(BootstrapResourceDisposition.Skip);
        }
        DataSourceProfileService.Validate(value);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<DataSourceProfileResource>(resource);
        var scope = value.ScopeRef ?? TargetScope(operation);
        value = PrepareProfile(value, scope);
        if (await service.GetAsync(value.Namespace, value.Name, scope, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await service.CreateAsync(value, cancellationToken);
        _ = await service.PublishAsync(value.Namespace, value.Name, scope,
            new(value.Definition.Version, true), cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private static DataSourceProfileResource PrepareProfile(DataSourceProfileResource value, ResourceScopeRef owner)
    {
        return value with
        {
            ScopeRef = owner,
            Definition = value.Definition with
            {
                AcquisitionFlow = Qualify(value.Definition.AcquisitionFlow),
                DiscoveryFlow = value.Definition.DiscoveryFlow is { } discovery ? Qualify(discovery) : null
            }
        };

        DataSourceFlowTarget Qualify(DataSourceFlowTarget flow) => flow is { ScopeRef: null, Namespace: not null, UseActiveVersion: false }
            ? flow with { ScopeRef = owner } : flow;
    }

    private static DataSourceProfileProperties QualifyPublishedReferences(DataSourceProfileProperties definition,
        DataSourceProfileRevisionResource publication) => definition with
        {
            AcquisitionFlow = QualifyFlow(definition.AcquisitionFlow, publication.AcquisitionFlow),
            DiscoveryFlow = definition.DiscoveryFlow is { } discovery && publication.DiscoveryFlow is { } discovered
            ? QualifyFlow(discovery, discovered) : definition.DiscoveryFlow,
            ToolBindings = QualifyTools(definition.ToolBindings, publication.ToolBindings),
            DiscoveryToolBindings = QualifyTools(definition.DiscoveryToolBindings, publication.DiscoveryToolBindings)
        };

    private static DataSourceFlowTarget QualifyFlow(DataSourceFlowTarget declared, ResolvedDataSourceFlowBinding resolved) =>
        declared with { ScopeRef = declared.ScopeRef ?? resolved.ScopeRef, Namespace = declared.Namespace ?? resolved.Namespace };

    private static DataSourceProfileToolBinding[] QualifyTools(IReadOnlyList<DataSourceProfileToolBinding> declared,
        IReadOnlyList<ResolvedDataSourceToolBinding> resolved) => declared.Select(binding =>
        resolved.SingleOrDefault(tool => tool.BindingName == binding.Name) is { } published ? binding with
        {
            Tool = binding.Tool with
            {
                ScopeRef = binding.Tool.ScopeRef ?? published.ToolScopeRef,
                Namespace = binding.Tool.Namespace ?? published.ToolNamespace
            },
            RequiredProvider = binding.RequiredProvider ?? new ResourceReference(published.ProviderName, published.ProviderScopeRef, published.ProviderNamespace)
        } : binding).ToArray();

    private static bool SameDefinition(DataSourceProfileProperties expected, DataSourceProfileProperties actual) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected, JsonSerializerOptions.Web),
            JsonSerializer.SerializeToElement(actual, JsonSerializerOptions.Web));

    internal static ResourceScopeRef TargetScope(BootstrapResourceOperationContext operation) => operation.ProfileScope switch
    {
        BootstrapProfileScope.Instance => ResourceScopeRef.Instance,
        BootstrapProfileScope.Tenant => ResourceScopeRef.Tenant(operation.Target?.TenantId
            ?? throw new InvalidOperationException("A Tenant bootstrap profile requires an explicit Tenant target.")),
        BootstrapProfileScope.Workspace => ResourceScopeRef.Workspace(operation.Target?.WorkspaceId
            ?? throw new InvalidOperationException("A Workspace bootstrap profile requires an explicit Workspace target.")),
        _ => throw new InvalidOperationException($"Unsupported bootstrap scope '{operation.ProfileScope}'.")
    };
}

public sealed class DataSourceBootstrapResourceHandler(
    DataSourceManagementService service,
    DataSourceProfileService profiles, DataSourceMaterializationBootstrapBinding materializationBindings) : IBootstrapResourceHandler
{
    public string Kind => DataSourceResourceKinds.DataSource;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var declaration = DataSourceMaterializationBootstrapBinding.Read(resource);
        var value = Parse(resource, declaration);
        var scope = value.ScopeRef ?? DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        value = value with { ScopeRef = scope };
        var existing = await service.GetAsync(value.Namespace, value.Name, scope, cancellationToken);
        if (declaration is not null)
        {
            var dependenciesArePlanned = DataSourceMaterializationBootstrapBinding.IsPlanned(value, declaration, planning);
            if (existing is null && dependenciesArePlanned)
                return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
            value = await materializationBindings.ResolveAsync(value, declaration, cancellationToken);
        }
        if (existing is not null)
        {
            EnsureSameDependencies(existing.Value, value);
            return new(BootstrapResourceDisposition.Skip);
        }
        DataSourceManagementService.Validate(value);
        if (value.Definition.Dataset is not null)
        {
            await service.ValidateForCreateAsync(value, cancellationToken);
            return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
        }
        var reference = value.Definition.Profile;
        var profileNamespace = reference!.Namespace ?? value.Namespace;
        var planned = WorkspaceBootstrapResource.IsAvailable(planning,
            DataSourceResourceKinds.DataSourceProfile, reference.Name, profileNamespace);
        if (!planned && await profiles.GetAsync(profileNamespace, reference.Name, reference.ScopeRef, cancellationToken) is null)
            throw new InvalidOperationException(
                $"Referenced DataSourceProfile '{profileNamespace}/{reference.Name}' does not exist and was not planned earlier.");
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var declaration = DataSourceMaterializationBootstrapBinding.Read(resource);
        var value = Parse(resource, declaration);
        var scope = value.ScopeRef ?? DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        value = value with { ScopeRef = scope };
        if (declaration is not null)
            value = await materializationBindings.ResolveAsync(value, declaration, cancellationToken);
        if (await service.GetAsync(value.Namespace, value.Name, scope, cancellationToken) is { } existing)
        {
            EnsureSameDependencies(existing.Value, value);
            return BootstrapResourceApplyResult.Skipped;
        }
        _ = await service.CreateAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private static DataSourceResource Parse(BootstrapResourceDocument resource, DataSourceMaterializationBootstrapBinding.Declaration? declaration)
    {
        if (declaration is null)
            return WorkspaceBootstrapResource.Parse<DataSourceResource>(resource);
        var definition = JsonNode.Parse(resource.Definition.GetRawText())!.AsObject();
        definition.Remove("materializationBinding");
        return WorkspaceBootstrapResource.Parse<DataSourceResource>(resource with
        { Definition = JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web) });
    }

    private static void EnsureSameDependencies(DataSourceResource existing, DataSourceResource desired)
    {
        if (existing.Definition.Dataset is { } actual && desired.Definition.Dataset is { } requested
            && (actual.Storage != requested.Storage || actual.Acquisition.Operation != requested.Acquisition.Operation
                || (requested.Structured?.Materialization is not null && actual.Structured != requested.Structured)))
            throw new InvalidOperationException("bootstrap_dependency_revision_changed");
    }
}
