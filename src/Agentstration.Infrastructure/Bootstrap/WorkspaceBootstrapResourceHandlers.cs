using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Application.Work;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Extensions;
using Agentstration.Extensions.Aep;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Declarative;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Profiles;
using Agentstration.Tools;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Infrastructure.Bootstrap;

internal static class WorkspaceBootstrapResource
{
    public const string ActiveFlowPlanningKind = "Flow:Active";
    public static string PublishedFlowPlanningKind(string version) => $"Flow:Published:{version}";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static T Parse<T>(BootstrapResourceDocument resource) =>
        ResourceManifestSerializer.FromJson<T>(JsonSerializer.Serialize(resource, JsonOptions));

    public static string PlanningParent(ResourceNamespace @namespace) => @namespace.ToString();

    public static BootstrapResourcePlanResult Created(
        BootstrapPlanningContext planning,
        string kind,
        string name,
        ResourceNamespace @namespace,
        BootstrapResourceDocument? resource = null)
    {
        planning.Register(kind, name, PlanningParent(@namespace), resource);
        return new(BootstrapResourceDisposition.Create);
    }

    public static bool IsAvailable(
        BootstrapPlanningContext planning,
        string kind,
        string name,
        ResourceNamespace @namespace) =>
        planning.Contains(kind, name, PlanningParent(@namespace));

    public static WorkspaceId Workspace(BootstrapResourceOperationContext operation) =>
        new(operation.Target?.WorkspaceId
            ?? throw new InvalidOperationException("A Workspace bootstrap resource requires an explicit Workspace target."));
}

public sealed class ModelProviderBootstrapResourceHandler(ModelProviderManagementService service) : IBootstrapResourceHandler
{
    public IReadOnlyList<string> ExtensionReferencePaths => ["extension"];
    public string Kind => ModelResourceKinds.ModelProvider;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ModelProviderResource>(resource);
        var scopeRef = value.ScopeRef ?? TargetScope(operation);
        value = value with { ScopeRef = scopeRef };
        if (await service.GetExactAsync(scopeRef, value.Namespace, value.Name, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        var plannedParameters = new Dictionary<ScopedResourceAddress, JsonElement>();
        foreach (var binding in value.Definition.ValueBindings.Where(candidate =>
                     candidate.Kind == ModelProviderValueBindingKind.Parameter))
        {
            var parameter = binding.Parameter!;
            if (!planning.TryGetDocument(ParameterResourceKinds.Parameter, parameter.Address.Name,
                    WorkspaceBootstrapResource.PlanningParent(parameter.Address.Namespace), out var planned))
                continue;
            var plannedParameter = WorkspaceBootstrapResource.Parse<ParameterResource>(planned);
            var plannedScope = plannedParameter.ScopeRef ?? TargetScope(operation);
            plannedParameters[ScopedResourceAddress.Create(plannedScope, plannedParameter.Namespace,
                ParameterResourceKinds.Parameter, plannedParameter.Name)] = plannedParameter.Definition.Value;
        }
        await service.ValidateForCreateAsync(value, plannedParameters, cancellationToken);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ModelProviderResource>(resource);
        var scopeRef = value.ScopeRef ?? TargetScope(operation);
        value = value with { ScopeRef = scopeRef };
        if (await service.GetExactAsync(scopeRef, value.Namespace, value.Name, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await service.CreateAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private static ResourceScopeRef TargetScope(BootstrapResourceOperationContext operation) =>
        ResourceScopeRef.Instance;
}

public sealed class ParameterBootstrapResourceHandler(ParameterManagementService service) : IBootstrapResourceHandler
{
    public string Kind => ParameterResourceKinds.Parameter;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Tenant;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ParameterResource>(resource);
        var scopeRef = value.ScopeRef ?? TargetScope(operation);
        value = value with { ScopeRef = scopeRef };
        if (await service.GetExactAsync(scopeRef, value.Name, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        await service.ValidateForCreateAsync(value, cancellationToken);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ParameterResource>(resource);
        var scopeRef = value.ScopeRef ?? TargetScope(operation);
        value = value with { ScopeRef = scopeRef };
        if (await service.GetExactAsync(scopeRef, value.Name, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await service.CreateAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private static ResourceScopeRef TargetScope(BootstrapResourceOperationContext operation) =>
        ResourceScopeRef.Tenant(operation.Target?.TenantId
            ?? throw new InvalidOperationException("A Parameter bootstrap resource requires an explicit Tenant target."));
}

public sealed class RuntimeProfileBootstrapResourceHandler(RuntimeProfileManagementService service) : IBootstrapResourceHandler
{
    public string Kind => RuntimeProfileResourceKinds.RuntimeProfile;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<RuntimeProfileResource>(resource) with { ScopeRef = ResourceScopeRef.Instance };
        if (await service.GetExactAsync(ResourceScopeRef.Instance, value.Namespace, value.Name, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        service.ValidateForCreate(value);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<RuntimeProfileResource>(resource) with { ScopeRef = ResourceScopeRef.Instance };
        if (await service.GetExactAsync(ResourceScopeRef.Instance, value.Namespace, value.Name, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await service.CreateAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }
}

public sealed class ModelProfileBootstrapResourceHandler(
    ModelProfileManagementService service,
    ModelProviderManagementService providers,
    BootstrapModelDependencies? dependencies = null,
    BootstrapStartupState? startup = null) : IBootstrapResourceHandler
{
    public string Kind => ModelResourceKinds.ModelProfile;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ModelProfileResource>(resource);
        var scopeRef = value.ScopeRef ?? TargetScope(operation);
        value = value with { ScopeRef = scopeRef };
        if (await service.GetExactAsync(scopeRef, value.Namespace, value.Name, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        ValidateBasic(value);
        var provider = value.Definition.Provider.Resolve(value.Namespace, ModelResourceKinds.ModelProvider);
        var providerScope = value.Definition.Provider.ScopeRef ?? ResourceScopeRef.Instance;
        var existingProvider = await providers.GetExactAsync(providerScope, provider.Namespace, provider.Name, cancellationToken);
        if (existingProvider is null
            && !WorkspaceBootstrapResource.IsAvailable(planning, provider.Kind, provider.Name, provider.Namespace))
            throw new InvalidOperationException($"Referenced model provider '{provider}' does not exist and was not planned earlier.");
        if (existingProvider is not null)
            await service.ValidateForCreateAsync(value, cancellationToken);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        if (operation.WaitForDependencies && dependencies is not null)
            resource = await dependencies.WaitAsync(resource, operation, cancellationToken);
        var value = WorkspaceBootstrapResource.Parse<ModelProfileResource>(resource);
        var scopeRef = value.ScopeRef ?? TargetScope(operation);
        value = value with { ScopeRef = scopeRef };
        var existing = await service.GetExactAsync(scopeRef, value.Namespace, value.Name, cancellationToken);
        if (existing is not null)
        {
            if (startup is not null && operation.StartupResourceId is { } id
                && startup.FindResource(startup.Read().AttemptId, id)?.Substitution is not null
                && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(existing.Value.Definition), JsonSerializer.SerializeToElement(value.Definition)))
                throw new ResourceConcurrencyException("bootstrap_profile_changed_during_substitution");
            return BootstrapResourceApplyResult.Skipped;
        }
        _ = await service.CreateAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private static void ValidateBasic(ModelProfileResource resource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Definition.DisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Definition.Provider.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Definition.Model.Name);
        if (resource.Definition.Generation.Temperature is < 0 or > 2)
            throw new InvalidOperationException("Model profile temperature must be between 0 and 2.");
    }

    private static ResourceScopeRef TargetScope(BootstrapResourceOperationContext operation) =>
        operation.ProfileScope switch
        {
            BootstrapProfileScope.Instance => ResourceScopeRef.Instance,
            BootstrapProfileScope.Tenant => ResourceScopeRef.Tenant(operation.Target?.TenantId
                ?? throw new InvalidOperationException("A Tenant Model Profile requires an explicit Tenant target.")),
            BootstrapProfileScope.Workspace => ResourceScopeRef.Workspace(operation.Target?.WorkspaceId
                ?? throw new InvalidOperationException("A Workspace Model Profile requires an explicit Workspace target.")),
            _ => throw new InvalidOperationException($"Unsupported Model Profile scope '{operation.ProfileScope}'.")
        };
}

public sealed class ToolSetBootstrapResourceHandler(ToolSetService service) : IBootstrapResourceHandler
{
    public string Kind => ToolResourceKinds.ToolSet;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ToolSetResource>(resource) with
        {
            ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation)
        };
        if (await service.GetExactAsync(value.ScopeRef.Value, value.Namespace, value.Name, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        ToolSetService.Validate(value);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ToolSetResource>(resource) with
        {
            ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation)
        };
        if (await service.GetExactAsync(value.ScopeRef.Value, value.Namespace, value.Name, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await service.CreateAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }
}

internal sealed class AgentBootstrapResourceHandler(
    AgentManagementService service,
    ModelProfileManagementService modelProfiles,
    RuntimeProfileManagementService runtimeProfiles,
    ToolSetService serviceToolSets,
    AgentBootstrapInformationBindings information) : IBootstrapResourceHandler
{
    public string Kind => AgentResourceKinds.Agent;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<AgentResource>(resource) with
        {
            ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation)
        };
        var existing = await service.GetAgentExactAsync(value.ScopeRef.Value, value.Namespace, value.Name, cancellationToken);
        var resolved = await information.ResolveAsync(resource, value, existing?.Value, planning, cancellationToken);
        if (existing is not null)
        {
            if (AgentBootstrapInformationBindings.HasRequirements(resource)
                && (resolved is null || !SameInformation(existing.Value, resolved)))
                throw new InvalidOperationException("bootstrap_agent_information_conflict");
            return new(BootstrapResourceDisposition.Skip);
        }
        ValidateBasic(value);
        var model = value.Definition.ModelProfile.Resolve(value.Namespace, ModelResourceKinds.ModelProfile);
        var runtime = value.Definition.RuntimeProfile.Resolve(value.Namespace, RuntimeProfileResourceKinds.RuntimeProfile);
        var modelExists = await modelProfiles.GetAsync(model.Namespace, model.Name, cancellationToken) is not null;
        var runtimeExists = await runtimeProfiles.GetAsync(runtime.Namespace, runtime.Name, cancellationToken) is not null;
        var toolSetsExist = true;
        foreach (var assignment in value.Definition.ToolSets)
        {
            var ns = assignment.ToolSet.Namespace ?? value.Namespace;
            var exists = await serviceToolSets.GetVersionAsync(ns, assignment.ToolSet.Name, assignment.Version, cancellationToken) is not null;
            if (!exists && !WorkspaceBootstrapResource.IsAvailable(planning, ToolResourceKinds.ToolSet, assignment.ToolSet.Name, ns))
                throw new InvalidOperationException($"Referenced ToolSet '{ns}/{assignment.ToolSet.Name}:{assignment.Version}' does not exist and was not planned earlier.");
            toolSetsExist &= exists;
        }
        if (!modelExists && !WorkspaceBootstrapResource.IsAvailable(planning, model.Kind, model.Name, model.Namespace))
            throw new InvalidOperationException($"Referenced model profile '{model}' does not exist and was not planned earlier.");
        if (!runtimeExists && !WorkspaceBootstrapResource.IsAvailable(planning, runtime.Kind, runtime.Name, runtime.Namespace))
            throw new InvalidOperationException($"Referenced runtime profile '{runtime}' does not exist and was not planned earlier.");
        if (resolved is not null)
        {
            if (modelExists && runtimeExists && toolSetsExist)
                await service.ValidateForCreateAsync(resolved, cancellationToken);
            else if (AgentBootstrapInformationBindings.HasRequirements(resource))
                await information.ValidateResolvedAsync(resolved, cancellationToken);
        }
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<AgentResource>(resource) with
        {
            ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation)
        };
        var existing = await service.GetAgentExactAsync(value.ScopeRef.Value, value.Namespace, value.Name, cancellationToken);
        value = await information.ResolveAsync(resource, value, existing?.Value, null, cancellationToken)
            ?? throw new InvalidOperationException("bootstrap_agent_information_dependency_missing");
        if (existing is not null)
        {
            if (AgentBootstrapInformationBindings.HasRequirements(resource) && !SameInformation(existing.Value, value))
                return BootstrapResourceApplyResult.Conflict;
            // Resume an interrupted initial preparation, including Agents created by
            // older Bootstrap versions. Never activate later user-authored generations
            // or substitute a changed catalog definition for the saved definition.
            if (existing.Value.Generation == 1 && JsonElement.DeepEquals(
                    JsonSerializer.SerializeToElement(existing.Value.Definition),
                    JsonSerializer.SerializeToElement(value.Definition)))
            {
                _ = await service.EnsureExecutionRevisionAsync(
                    existing.Value.Namespace, existing.Value.Name, existing.Value.ScopeRef,
                    existing.Value.Generation, cancellationToken);
                operation.ObserveOperation?.Invoke("generation_apply", "succeeded");
            }
            operation.ObserveOperation?.Invoke("definition", "skipped");
            return BootstrapResourceApplyResult.Skipped;
        }
        var created = await service.PutAgentAsync(value, null, true, cancellationToken);
        operation.ObserveOperation?.Invoke("definition", "created");
        _ = await service.EnsureExecutionRevisionAsync(
            created.Value.Namespace, created.Value.Name, created.Value.ScopeRef,
            created.Value.Generation, cancellationToken);
        operation.ObserveOperation?.Invoke("generation_apply", "succeeded");
        return BootstrapResourceApplyResult.Created;
    }

    private static bool SameInformation(AgentResource existing, AgentResource desired) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(existing.Definition.Knowledge),
            JsonSerializer.SerializeToElement(desired.Definition.Knowledge))
        && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(existing.Definition.PrivateStores),
            JsonSerializer.SerializeToElement(desired.Definition.PrivateStores));

    private static void ValidateBasic(AgentResource resource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Definition.DisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Definition.Instructions);
    }
}

public sealed class FlowBootstrapResourceHandler(
    FlowService service,
    IFlowDefinitionValidator graphValidator,
    TimeProvider timeProvider,
    FlowCollectionSourceCatalog? collections = null,
    IOperationalTopologyProvisioner? topology = null,
    IRequestContextScopeFactory? requestScopes = null) : IBootstrapResourceHandler
{
    public string Kind => FlowResourceKinds.Flow;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<DeclarativeResourceEnvelope<DeclarativeFlowDefinition>>(resource);
        var scopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        if (await service.GetExactAsync(scopeRef, new(value.Metadata.Name, value.Metadata.Namespace), cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        var now = timeProvider.GetUtcNow();
        FlowValidator.Validate(new(
            scopeRef,
            new(value.Metadata.Name, value.Metadata.Namespace),
            value.Metadata.Name,
            value.Definition.Description,
            value.Definition.Version,
            value.Definition.Enabled,
            null,
            value.Definition.Spec,
            value.Definition.Metadata,
            now,
            now,
            value.Definition.DisplayName,
            value.Definition.Graph));
        if (value.Definition.Graph is not null)
        {
            var validation = await graphValidator.ValidateAsync(value.Definition.Graph, new(ResolveResources: false), cancellationToken);
            var error = validation.Issues.FirstOrDefault(issue => issue.Severity == FlowValidationSeverity.Error);
            if (error is not null) throw new FlowValidationException(error.Code, error.Message);
        }
        var result = WorkspaceBootstrapResource.Created(planning, Kind, value.Metadata.Name, value.Metadata.Namespace, resource);
        if (value.Definition.Publish && value.Definition.Activate)
            planning.Register(
                WorkspaceBootstrapResource.ActiveFlowPlanningKind,
                value.Metadata.Name,
                WorkspaceBootstrapResource.PlanningParent(value.Metadata.Namespace));
        if (value.Definition.Publish)
            planning.Register(
                WorkspaceBootstrapResource.PublishedFlowPlanningKind(value.Definition.Version),
                value.Metadata.Name,
                WorkspaceBootstrapResource.PlanningParent(value.Metadata.Namespace));
        return result;
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<DeclarativeResourceEnvelope<DeclarativeFlowDefinition>>(resource);
        var scopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var flowId = new FlowId(value.Metadata.Name, value.Metadata.Namespace);
        if (await service.GetExactAsync(scopeRef, flowId, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        var definition = value.Definition;
        // The application Worker can run in system scope. Collection contracts are resolved for the actor in the target scope.
        using var execution = definition.Graph?.Steps.OfType<ForeachFlowStepDefinition>().Any(step => step.Source is not null) == true
            && operation.ActorPrincipalId is { } actor && topology is not null && requestScopes is not null
            ? BootstrapOperationalScope.Push(requestScopes, operation.ProfileScope,
                await BootstrapOperationalScope.ResolveAsync(operation, actor, topology, cancellationToken))
            : null;
        if (definition.Graph is { } graph && collections is not null)
            await collections.DemandValidAsync(graph, scopeRef, flowId.Namespace, cancellationToken);
        _ = await service.CreateExactAsync(scopeRef, new(
            value.Metadata.Name,
            definition.Description,
            definition.Version,
            definition.Enabled,
            definition.Spec,
            definition.Metadata,
            definition.Graph,
            definition.DisplayName), value.Metadata.Namespace, cancellationToken);
        if (definition.Publish)
            _ = await service.PublishVersionExactAsync(scopeRef, flowId, definition.Version, definition.Activate, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }
}

public sealed class KnowledgeSourceBootstrapResourceHandler(
    KnowledgeSourceManagementService service,
    DataSourceManagementService dataSources,
    IKnowledgeFlowResolver flows) : IBootstrapResourceHandler
{
    public string Kind => KnowledgeResourceKinds.KnowledgeSource;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<KnowledgeSourceResource>(resource);
        var scopeRef = value.ScopeRef ?? DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        value = value with { ScopeRef = scopeRef };
        var id = new KnowledgeSourceId(value.Name, value.Namespace);
        if (await service.GetExactAsync(scopeRef, id, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        KnowledgeSourceManagementService.ValidateStructure(value);
        foreach (var binding in value.Definition.DataSources)
        {
            var reference = binding.DataSource;
            var ns = reference.Namespace ?? value.Namespace;
            if (!WorkspaceBootstrapResource.IsAvailable(planning, DataSourceResourceKinds.DataSource,
                    reference.Name, ns)
                && await dataSources.GetAsync(ns, reference.Name, reference.ScopeRef, cancellationToken) is null)
                throw new InvalidOperationException($"Referenced DataSource '{ns}/{reference.Name}' does not exist and was not planned earlier.");
            await ValidateBindingAsync(value, binding.TransformationFlow, planning, flows, cancellationToken);
        }
        await ValidateBindingAsync(value, value.Definition.ProjectionFlow, planning, flows, cancellationToken);
        await ValidateBindingAsync(value, value.Definition.RetrievalFlow, planning, flows, cancellationToken);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<KnowledgeSourceResource>(resource);
        var scopeRef = value.ScopeRef ?? DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        value = value with { ScopeRef = scopeRef };
        if (await service.GetExactAsync(scopeRef, new(value.Name, value.Namespace), cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await service.CreateAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private static async Task ValidateBindingAsync(
        KnowledgeSourceResource source,
        KnowledgeFlowTarget? target,
        BootstrapPlanningContext planning,
        IKnowledgeFlowResolver flows,
        CancellationToken cancellationToken)
    {
        if (target is null) return;
        var ns = target.Namespace ?? source.Namespace;
        var plannedKind = target.UseActiveVersion
            ? WorkspaceBootstrapResource.ActiveFlowPlanningKind
            : WorkspaceBootstrapResource.PublishedFlowPlanningKind(target.Version!);
        if (WorkspaceBootstrapResource.IsAvailable(planning, plannedKind, target.Name, ns)) return;
        _ = await flows.ResolveAsync(source.ScopeRef!.Value, source.Namespace, target, cancellationToken);
    }
}

internal sealed record DeclarativeKnowledgeSourceToolExposureDefinition
{
    public string Version { get; init; } = "1.0.0";
    public bool RequiresApproval { get; init; }
    public ResourceScopeRef? SourceScopeRef { get; init; }
}

public sealed class KnowledgeSourceToolExposureBootstrapResourceHandler(
    KnowledgeSourceManagementService sources,
    KnowledgeSourceToolExposureService exposures) : IBootstrapResourceHandler
{
    public string Kind => KnowledgeResourceKinds.KnowledgeSourceToolExposure;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Workspace;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<DeclarativeResourceEnvelope<DeclarativeKnowledgeSourceToolExposureDefinition>>(resource);
        var id = new KnowledgeSourceId(value.Metadata.Name, value.Metadata.Namespace,
            value.Definition.SourceScopeRef);
        if (await exposures.GetAsync(id, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);

        var source = await sources.GetAsync(id, cancellationToken);
        if (source is null && !WorkspaceBootstrapResource.IsAvailable(
                planning, KnowledgeResourceKinds.KnowledgeSource, id.Value, id.Namespace))
            throw new InvalidOperationException($"Referenced KnowledgeSource '{id}' does not exist and was not planned earlier.");

        ArgumentException.ThrowIfNullOrWhiteSpace(value.Definition.Version);
        planning.Register(ToolResourceKinds.ToolSet, id.Value, WorkspaceBootstrapResource.PlanningParent(id.Namespace));
        return WorkspaceBootstrapResource.Created(planning, Kind, id.Value, id.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<DeclarativeResourceEnvelope<DeclarativeKnowledgeSourceToolExposureDefinition>>(resource);
        var id = new KnowledgeSourceId(value.Metadata.Name, value.Metadata.Namespace,
            value.Definition.SourceScopeRef);
        if (await exposures.GetAsync(id, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await exposures.PublishAsync(id, value.Definition.Version, value.Definition.RequiresApproval, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }
}

public sealed class EntryBootstrapResourceHandler(
    EntryAdministrationService service,
    IWorkplaceRepository repository,
    AgentManagementService agents,
    FlowService flows,
    TimeProvider timeProvider) : IBootstrapResourceHandler
{
    public string Kind => EntryResourceKinds.Entry;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Workspace;

    public async Task<BootstrapResourcePlanResult> PlanAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        BootstrapPlanningContext planning,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<DeclarativeResourceEnvelope<DeclarativeEntryDefinition>>(resource);
        var workspaceId = WorkspaceBootstrapResource.Workspace(operation);
        var entryId = new EntryId(value.Metadata.Name, value.Metadata.Namespace);
        if (await repository.GetEntryDraftAsync(workspaceId, entryId, cancellationToken) is not null
            || await repository.GetEntryAsync(workspaceId, entryId, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        var draft = ToDraft(workspaceId, value, timeProvider.GetUtcNow());
        WorkplaceValidation.Validate(draft);
        if (value.Definition.Publish)
            await ValidateTargetAsync(draft, planning, agents, flows, cancellationToken);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Metadata.Name, value.Metadata.Namespace);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(
        BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<DeclarativeResourceEnvelope<DeclarativeEntryDefinition>>(resource);
        var workspaceId = WorkspaceBootstrapResource.Workspace(operation);
        var entryId = new EntryId(value.Metadata.Name, value.Metadata.Namespace);
        if (await repository.GetEntryDraftAsync(workspaceId, entryId, cancellationToken) is not null
            || await repository.GetEntryAsync(workspaceId, entryId, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        var saved = await service.SaveAsync(ToDraft(workspaceId, value, timeProvider.GetUtcNow()), cancellationToken);
        if (value.Definition.Publish)
            _ = await service.PublishAsync(workspaceId, saved.Id, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private static EntryDraft ToDraft(
        WorkspaceId workspaceId,
        DeclarativeResourceEnvelope<DeclarativeEntryDefinition> value,
        DateTimeOffset now) => new()
        {
            WorkspaceId = workspaceId,
            Id = new(value.Metadata.Name, value.Metadata.Namespace),
            Name = value.Metadata.Name,
            DisplayName = value.Definition.DisplayName ?? value.Metadata.Name,
            Description = value.Definition.Description,
            Presentation = value.Definition.Presentation,
            Exposure = value.Definition.Exposure,
            Binding = value.Definition.Binding,
            Behavior = value.Definition.Behavior,
            UpdatedAt = now
        };

    private static async Task ValidateTargetAsync(
        EntryDraft draft,
        BootstrapPlanningContext planning,
        AgentManagementService agents,
        FlowService flows,
        CancellationToken cancellationToken)
    {
        var targetNamespace = draft.Binding.Namespace ?? draft.Id.Namespace;
        if (draft.Binding.Kind == EntryBindingKind.Agent)
        {
            var exists = await agents.GetAgentAsync(targetNamespace, draft.Binding.ResourceId, cancellationToken) is not null;
            if (!exists && !WorkspaceBootstrapResource.IsAvailable(
                    planning,
                    AgentResourceKinds.Agent,
                    draft.Binding.ResourceId,
                    targetNamespace))
                throw new InvalidOperationException(
                    $"Referenced Agent '{targetNamespace}/{draft.Binding.ResourceId}' does not exist and was not planned earlier.");
            return;
        }

        var flow = await flows.GetAsync(draft.WorkspaceId, new(draft.Binding.ResourceId, targetNamespace), cancellationToken);
        var activeFlowPlanned = WorkspaceBootstrapResource.IsAvailable(
            planning,
            WorkspaceBootstrapResource.ActiveFlowPlanningKind,
            draft.Binding.ResourceId,
            targetNamespace);
        if (flow?.Value.ActiveVersion is null && !activeFlowPlanned)
            throw new InvalidOperationException(
                $"Referenced Flow '{targetNamespace}/{draft.Binding.ResourceId}' has no active published version and none was planned earlier.");
    }
}
