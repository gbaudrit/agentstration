using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Agentstration.Agents;
using Agentstration.Application.Work;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Declarative;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas.Contracts;
using Agentstration.Secrets;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Infrastructure.Packs;

public sealed class WorkspacePackResourceCatalog(
    IResourceStore store,
    FlowService flows,
    IWorkplaceRepository workplace,
    IWorkplaceContext workplaceContext,
    ICurrentRequestContext requestContext,
    IResourceLifecycleStore? lifecycle = null) : IPackWorkspaceResourceCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public ResourceScopeRef? WorkspaceScope
    {
        get
        {
            if (requestContext.AccessMode != ControlPlaneAccessMode.Workspace) return null;
            var workspace = requestContext.Current.WorkspaceId;
            return workspace == Guid.Empty ? null : ResourceScopeRef.Workspace(workspace);
        }
    }

    public async Task<IReadOnlyList<PackCompositionCatalogItem>> ListAsync(CancellationToken cancellationToken)
    {
        var resources = new List<PackCompositionCatalogItem>();
        resources.AddRange((await ListCatalogueResourcesAsync<AgentResource>(AgentResourceKinds.Agent, cancellationToken))
            .Select(value => AgentItem(value.Value)));
        var flowPage = await flows.ListAsync(workplaceContext.WorkspaceId, ResourceNamespace.Default, 0, 1000, cancellationToken);
        var unlistedFlows = lifecycle is null ? null : await lifecycle.FindUnlistedAsync(flowPage.Items.Select(value => value.Value.Uid).ToArray(), cancellationToken);
        var visibleFlows = flowPage.Items.Select(value => value.Value).Where(value => unlistedFlows?.Contains(value.Uid) != true).ToArray();
        var flowPublications = await flows.ListCataloguePublicationsAsync(visibleFlows, cancellationToken);
        resources.AddRange(visibleFlows.Select(value =>
        {
            var publication = flowPublications[(value.ScopeRef, value.Id)];
            return FlowItem(value) with { Version = publication.PreferredVersion ?? value.Version };
        }));
        resources.AddRange((await workplace.ListEntryDraftsAsync(workplaceContext.WorkspaceId, cancellationToken))
            .Where(value => value.Id.Namespace.IsDefault)
            .Select(EntryItem));
        resources.AddRange((await ListCatalogueResourcesAsync<ModelProfileResource>(ModelResourceKinds.ModelProfile, cancellationToken))
            .Select(value => ModelProfileItem(value.Value)));
        resources.AddRange((await ListCatalogueResourcesAsync<ModelProviderResource>(ModelResourceKinds.ModelProvider, cancellationToken))
            .Select(value => ModelProviderItem(value.Value)));
        resources.AddRange((await ListCatalogueResourcesAsync<ParameterResource>(ParameterResourceKinds.Parameter, cancellationToken))
            .Select(value => ParameterItem(value.Value)));
        resources.AddRange((await ListCatalogueResourcesAsync<KnowledgeResource>(KnowledgeKinds.Knowledge, cancellationToken))
            .Select(value => KnowledgeItem(value.Value)));
        resources.AddRange((await ListCatalogueResourcesAsync<StoreProfileDefinitionResource>(StoreProfileKinds.Definition, cancellationToken))
            .Select(value => StoreProfileItem(value.Value)));
        resources.AddRange((await ListCatalogueResourcesAsync<StorageResource>(StorageResourceKinds.Storage, cancellationToken))
            .Select(value => BindingItem(value.Value, value.Value.Definition.DisplayName, "Storage is selected at installation.")));
        resources.AddRange((await ListCatalogueResourcesAsync<ProjectionResource>(ProjectionKinds.Projection, cancellationToken))
            .Select(value => ProjectionItem(value.Value)));
        resources.AddRange((await ListCatalogueResourcesAsync<DataSourceResource>(DataSourceResourceKinds.DataSource, cancellationToken))
            .Select(value => BindingItem(value.Value, value.Value.Definition.DisplayName, "The Data Source is selected at installation.")));
        resources.AddRange((await ListCatalogueResourcesAsync<KnowledgeBindingResource>(KnowledgeKinds.Binding, cancellationToken))
            .Select(value => BindingItem(value.Value, value.Value.Name, "The Knowledge binding is selected at installation.")));
        resources.AddRange((await ListCatalogueResourcesAsync<RuntimeProfileResource>(RuntimeProfileResourceKinds.RuntimeProfile, cancellationToken))
            .Select(value => RuntimeProfileItem(value.Value)));
        resources.AddRange((await ListCatalogueResourcesAsync<SecretResource>(SecretResourceKinds.Secret, cancellationToken))
            .Select(value => BindingItem(value.Value, value.Value.Definition.DisplayName, "Secrets are converted to installation bindings; their values are never exported.")));
        resources.AddRange((await ListCatalogueResourcesAsync<ExtensionRegistrationResource>(ExtensionKinds.ExtensionRegistration, cancellationToken))
            .Select(value => BindingItem(value.Value, value.Value.Definition.DisplayName, "Extension registrations are installation bindings; endpoints and credentials are never exported.")));
        await AddUnsupportedAsync<VaultResource>(resources, SecretResourceKinds.Vault, "Vaults and their configuration are never copied into a Pack.", cancellationToken);
        await AddUnsupportedAsync<ToolProviderResource>(resources, ToolResourceKinds.ToolProvider, "Tool Providers are not yet exportable by the Composer.", cancellationToken);
        await AddUnsupportedAsync<ToolResource>(resources, ToolResourceKinds.Tool, "Tools are not yet exportable by the Composer.", cancellationToken);
        return resources
            .OrderBy(value => KindOrder(value.Resource.Kind))
            .ThenBy(value => value.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<PackCompositionResourceSnapshot?> GetAsync(
        PackCompositionResourceKey resource,
        CancellationToken cancellationToken)
    {
        if (!resource.NamespaceValue.IsDefault) return null;
        return resource.Kind switch
        {
            AgentResourceKinds.Agent => await GetAgentAsync(resource, cancellationToken),
            FlowResourceKinds.Flow => await GetFlowAsync(resource, cancellationToken),
            EntryResourceKinds.Entry => await GetEntryAsync(resource, cancellationToken),
            ModelResourceKinds.ModelProfile => await GetModelProfileAsync(resource, cancellationToken),
            ModelResourceKinds.ModelProvider => await GetModelProviderAsync(resource, cancellationToken),
            ParameterResourceKinds.Parameter => await GetParameterAsync(resource, cancellationToken),
            StoreProfileKinds.Definition when resource.BindingScope is not null =>
                await GetBindingAsync<StoreProfileDefinitionResource>(resource, PackBindingTargetKind.StoreProfile, cancellationToken),
            StoreProfileKinds.Definition => await GetStoreProfileAsync(resource, cancellationToken),
            StorageResourceKinds.Storage => await GetBindingAsync<StorageResource>(resource, PackBindingTargetKind.Storage, cancellationToken),
            ProjectionKinds.Projection => await GetProjectionAsync(resource, cancellationToken),
            DataSourceResourceKinds.DataSource => await GetBindingAsync<DataSourceResource>(resource, PackBindingTargetKind.DataSource, cancellationToken),
            KnowledgeKinds.Binding => await GetBindingAsync<KnowledgeBindingResource>(resource, PackBindingTargetKind.KnowledgeBinding, cancellationToken),
            RuntimeProfileResourceKinds.RuntimeProfile => await GetRuntimeProfileAsync(resource, cancellationToken),
            SecretResourceKinds.Secret => await GetBindingAsync<SecretResource>(resource, PackBindingTargetKind.Secret, cancellationToken),
            ExtensionKinds.ExtensionRegistration => await GetBindingAsync<ExtensionRegistrationResource>(resource, PackBindingTargetKind.ExtensionRegistration, cancellationToken),
            _ => (await ListAsync(cancellationToken)).Where(value => value.Resource.Address == resource.Address).Select(value => new PackCompositionResourceSnapshot(value, [])).SingleOrDefault()
        };
    }

    public Task<JsonElement> ExportAsync(
        PackCompositionResourceKey resource,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        CancellationToken cancellationToken) => ExportCoreAsync(resource, bindings, null, cancellationToken);

    public Task<JsonElement> ExportAsync(
        PackCompositionResourceKey resource,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        IReadOnlyList<PackCompositionDependency> dependencies,
        CancellationToken cancellationToken) => ExportCoreAsync(resource, bindings, dependencies, cancellationToken);

    private async Task<JsonElement> ExportCoreAsync(
        PackCompositionResourceKey resource,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        IReadOnlyList<PackCompositionDependency>? dependencies,
        CancellationToken cancellationToken) => resource.Kind switch
        {
            AgentResourceKinds.Agent => await ExportAgentAsync(resource, bindings, cancellationToken),
            FlowResourceKinds.Flow => await ExportFlowAsync(resource, bindings, dependencies, cancellationToken),
            EntryResourceKinds.Entry => await ExportEntryAsync(resource, cancellationToken),
            ModelResourceKinds.ModelProfile => await ExportModelProfileAsync(resource, bindings, cancellationToken),
            ModelResourceKinds.ModelProvider => await ExportModelProviderAsync(resource, bindings, cancellationToken),
            ParameterResourceKinds.Parameter => await ExportParameterAsync(resource, cancellationToken),
            KnowledgeKinds.Knowledge => await ExportKnowledgeAsync(resource, cancellationToken),
            StoreProfileKinds.Definition => await ExportStoreProfileAsync(resource, bindings, cancellationToken),
            ProjectionKinds.Projection => await ExportProjectionAsync(resource, bindings, cancellationToken),
            RuntimeProfileResourceKinds.RuntimeProfile => await ExportRuntimeProfileAsync(resource, cancellationToken),
            _ => throw new InvalidOperationException($"Resource kind '{resource.Kind}' is not exportable by the Pack Composer.")
        };

    private async Task<PackCompositionResourceSnapshot?> GetAgentAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        AgentResource? agent;
        try { agent = await ReadAgentForExportAsync(key, token); }
        catch (PackValidationException exception)
        {
            return new(new()
            {
                Resource = key,
                DisplayName = key.Name,
                Availability = PackCompositionAvailability.Unsupported,
                AvailabilityReason = exception.Message
            }, []);
        }
        if (agent is null) return null;
        var dependencies = new List<PackCompositionDependency>
        {
            BindingDependency(agent.Definition.ModelProfile, agent.Namespace, ModelResourceKinds.ModelProfile, PackBindingTargetKind.ModelProfile, "modelProfile"),
            BindingDependency(agent.Definition.RuntimeProfile, agent.Namespace, RuntimeProfileResourceKinds.RuntimeProfile, PackBindingTargetKind.RuntimeProfile, "runtimeProfile")
        };
        dependencies.AddRange(agent.Definition.Tools.Select(tool => UnsupportedDependency(tool, agent.Namespace, ToolResourceKinds.Tool, "tool")));
        foreach (var requirement in agent.Definition.Knowledge.Where(item => item.Binding is not null))
        {
            var local = requirement.Binding!.Address;
            dependencies.Add(BindingDependency(new(local.Name, local.ScopeRef, local.Namespace), local.Namespace,
                KnowledgeKinds.Binding, PackBindingTargetKind.KnowledgeBinding, $"knowledge.{requirement.Key}") with
            { Required = requirement.Required });
        }
        foreach (var requirement in agent.Definition.PrivateStores.Where(item => item.Target.Profile is not null))
        {
            var exact = requirement.Target.Profile!.Address;
            var publication = (await store.GetExactAsync<StoreProfileVersionResource>(exact, token))?.Value;
            if (publication is null) throw new InvalidOperationException("The private Store profile publication is unavailable.");
            var local = publication.Definition;
            dependencies.Add(BindingDependency(new(local.Name, local.ScopeRef, local.Namespace), local.Namespace,
                StoreProfileKinds.Definition, PackBindingTargetKind.StoreProfile, $"privateStores.{requirement.Key}"));
        }
        return new(AgentItem(agent) with { Resource = key, DependencyCount = dependencies.Count }, dependencies);
    }

    private async Task<AgentResource?> ReadAgentForExportAsync(PackCompositionResourceKey key, CancellationToken ct)
    {
        if (key.AgentRevision is not { } pin)
            return (await ReadDefinitionAsync<AgentResource>(key, ct))?.Value;
        var workspace = ResourceScopeRef.Workspace(workplaceContext.WorkspaceId.Value);
        if (pin.Scope != workspace)
            throw AgentRevisionUnavailable(key.Name, "The revision belongs to a different Workspace.");
        var address = new ScopedResourceAddress(workspace, key.NamespaceValue, AgentResourceKinds.AgentRevision,
            AgentRevision.NameFor(key.Name, pin.Generation));
        var revision = (await store.GetExactAsync<AgentRevision>(address, ct))?.Value;
        if (revision?.Uid != pin.RevisionUid)
            revision = (await store.GetExactAsync<AgentRevision>(
                address with { Name = AgentRevision.NameFor(key.Name, pin.Generation, pin.AgentUid) }, ct))?.Value;
        if (revision?.Uid != pin.RevisionUid || revision.ScopeRef != workspace || revision.AgentUid != pin.AgentUid
            || revision.AgentVersion != pin.Generation || revision.AgentName != key.Name || revision.AgentNamespace != key.NamespaceValue
            || revision.DefinitionHash != pin.DefinitionHash)
            throw AgentRevisionUnavailable(key.Name, "The exact published revision is unavailable.");
        var definition = revision.Definition;
        if (definition.EffectiveToolNames.Count > 0 || definition.ToolPins.Count > 0 || definition.ToolSetAssignments.Count > 0)
            throw AgentRevisionUnavailable(key.Name, "The revision uses Tools that the Pack Composer cannot export.");
        return new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = key.Kind,
            Uid = pin.AgentUid,
            ScopeRef = workspace,
            Generation = pin.Generation,
            Metadata = revision.Metadata with { Name = key.Name, Namespace = key.NamespaceValue },
            Definition = new()
            {
                DisplayName = definition.DisplayName,
                Description = definition.Description,
                Instructions = definition.EffectiveInstructions,
                Handler = definition.Handler,
                ModelProfile = new(definition.ModelProfileName, definition.ModelProfilePin?.ScopeRef, definition.ModelProfileNamespace),
                RuntimeProfile = new(definition.RuntimeProfileName, definition.RuntimeProfilePin?.ScopeRef, definition.RuntimeProfileNamespace),
                Behaviors = definition.Capabilities.ToArray(),
                Middleware = definition.MiddlewareIds.ToArray(),
                ContextProviders = definition.ContextProviderIds.ToArray(),
                Knowledge = definition.Knowledge,
                PrivateStores = definition.PrivateStores,
                InputSchema = definition.InputSchema,
                OutputSchema = definition.OutputSchema,
                OutputContract = definition.OutputContract
            }
        };
    }

    private static PackValidationException AgentRevisionUnavailable(string name, string reason) =>
        new("pack_composition_agent_revision_unavailable", $"Agent '{name}' cannot be exported. {reason}");

    private async Task<PackCompositionResourceSnapshot?> GetFlowAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var flow = await ReadFlowForExportAsync(key, token);
        if (flow is null) return null;
        try
        {
            var dependencies = (await FlowDependenciesAsync(flow, token)).Distinct().ToArray();
            return new(FlowItem(flow) with { Resource = key, DependencyCount = dependencies.Length }, dependencies);
        }
        catch (PackValidationException exception)
        {
            return new(FlowItem(flow) with
            {
                Resource = key,
                Availability = PackCompositionAvailability.Unsupported,
                AvailabilityReason = exception.Message
            }, []);
        }
    }

    private async Task<FlowResource?> ReadFlowForExportAsync(PackCompositionResourceKey key, CancellationToken ct)
    {
        var id = new FlowId(key.Name, key.NamespaceValue);
        var draft = (await flows.GetAsync(workplaceContext.WorkspaceId, id, ct))?.Value;
        if (key.BindingScope is { } owner && draft?.ScopeRef != owner) return null;
        if (key.PublishedFlowVersion is not { } version || draft is null) return draft;
        var scope = ResourceScopeRef.Workspace(workplaceContext.WorkspaceId.Value);
        var publication = (await flows.GetVersionExactAsync(scope, id, version, ct))?.Value;
        if (publication is null || publication.ScopeRef != scope || publication.FlowId != id || publication.Version != version
            || (publication.ResourceUid is { } uid && uid != draft.Uid))
            return null;
        var hash = PublishedHash(publication);
        if (hash != key.PublishedFlowHash) return null;
        return draft with
        {
            Version = publication.Version,
            ActiveVersion = publication.Version,
            Definition = publication.Definition,
            Graph = publication.Graph,
            Metadata = publication.Metadata,
            Description = publication.Description
        };
    }

    private async Task<PackCompositionResourceSnapshot?> GetEntryAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var entry = await workplace.GetEntryDraftAsync(workplaceContext.WorkspaceId, new(key.Name, key.NamespaceValue), token);
        if (entry is null) return null;
        var dependencies = new List<PackCompositionDependency>
        {
            IncludeDependency(entry.Binding.ResourceId, entry.Binding.Namespace ?? entry.Id.Namespace, FlowResourceKinds.Flow, "flow")
        };
        if (entry.Behavior.Conversation?.ContinuationTarget is { } continuation)
            dependencies.Add(IncludeDependency(continuation.FlowResourceId, continuation.Namespace, FlowResourceKinds.Flow, "continuationFlow"));
        return new(EntryItem(entry) with { DependencyCount = dependencies.Count }, dependencies);
    }

    private async Task<PackCompositionResourceSnapshot?> GetModelProfileAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var stored = await ReadDefinitionAsync<ModelProfileResource>(key, token);
        if (stored is null) return null;
        var profile = stored.Value;
        var dependencies = new[]
        {
            BindingDependency(profile.Definition.Provider, profile.Namespace, ModelResourceKinds.ModelProvider, PackBindingTargetKind.ModelProvider, "provider")
        };
        return new(ModelProfileItem(profile) with { DependencyCount = dependencies.Length }, dependencies);
    }

    private async Task<PackCompositionResourceSnapshot?> GetModelProviderAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var stored = await ReadDefinitionAsync<ModelProviderResource>(key, token);
        if (stored is null) return null;
        var provider = stored.Value;
        var dependencies = new List<PackCompositionDependency>
        {
            BindingDependency(provider.Definition.Extension, provider.Namespace, ExtensionKinds.ExtensionRegistration, PackBindingTargetKind.ExtensionRegistration, "extension")
        };
        foreach (var binding in provider.Definition.ValueBindings)
        {
            if (binding.Kind == ModelProviderValueBindingKind.Parameter && binding.Parameter is { } parameter)
                dependencies.Add(BindingDependency(new(parameter.Address.Name, parameter.ScopeRef, parameter.Address.Namespace),
                    provider.Namespace, ParameterResourceKinds.Parameter, PackBindingTargetKind.Parameter,
                    $"valueBindings.{binding.RequirementId}.parameter"));
            else if (binding.Kind == ModelProviderValueBindingKind.Secret && binding.Secret is { } secret)
                dependencies.Add(BindingDependency(new(secret.Address.Name, secret.ScopeRef, secret.Address.Namespace),
                    provider.Namespace, SecretResourceKinds.Secret, PackBindingTargetKind.Secret,
                    $"valueBindings.{binding.RequirementId}.secret"));
        }
        return new(ModelProviderItem(provider) with { DependencyCount = dependencies.Count }, dependencies);
    }

    private async Task<PackCompositionResourceSnapshot?> GetParameterAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var stored = await ReadDefinitionAsync<ParameterResource>(key, token);
        return stored is null ? null : new(ParameterItem(stored.Value), []);
    }

    private async Task<PackCompositionResourceSnapshot?> GetRuntimeProfileAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var stored = await ReadDefinitionAsync<RuntimeProfileResource>(key, token);
        return stored is null ? null : new(RuntimeProfileItem(stored.Value), []);
    }

    private async Task<PackCompositionResourceSnapshot?> GetBindingAsync<T>(
        PackCompositionResourceKey key,
        PackBindingTargetKind targetKind,
        CancellationToken token) where T : Resource
    {
        var stored = key.BindingScope is { } scope
            ? await store.GetExactAsync<T>(new(scope, key.NamespaceValue, key.Kind, key.Name), token)
            : await store.GetAsync<T>(ResourceKey.Create(key.Kind, key.Name, key.NamespaceValue), token);
        if (stored is null) return null;
        var displayName = stored.Value switch
        {
            ModelProfileResource profile => profile.Definition.DisplayName,
            SecretResource secret => secret.Definition.DisplayName,
            _ => stored.Value.Name
        };
        return new(BindingItem(stored.Value, displayName, $"This resource is emitted as a {BindingLabel(targetKind)} binding."), []);
    }

    private Task<StoredResource<T>?> ReadDefinitionAsync<T>(PackCompositionResourceKey key, CancellationToken token) where T : Resource =>
        key.BindingScope is { } owner ? store.GetExactAsync<T>(ScopedResourceAddress.Create(owner, key.NamespaceValue, key.Kind, key.Name), token)
            : store.GetAsync<T>(ResourceKey.Create(key.Kind, key.Name, key.NamespaceValue), token);

    private async Task<JsonElement> ExportAgentAsync(
        PackCompositionResourceKey key,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        CancellationToken token)
    {
        var agent = await ReadAgentForExportAsync(key, token)
            ?? throw new KeyNotFoundException($"Agent '{key.Name}' was not found.");
        var clean = agent with
        {
            Uid = Guid.Empty,
            ScopeRef = null,
            Generation = 1,
            ETag = null,
            Metadata = CleanMetadata(agent.Metadata),
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Accepted }
        };
        var node = JsonSerializer.SerializeToNode(clean, JsonOptions)!.AsObject();
        var definition = node["definition"]!.AsObject();
        var modelProfile = agent.Definition.ModelProfile.Resolve(agent.Namespace, ModelResourceKinds.ModelProfile);
        var runtimeProfile = agent.Definition.RuntimeProfile.Resolve(agent.Namespace, RuntimeProfileResourceKinds.RuntimeProfile);
        definition["modelProfile"] = ReferenceNode(bindings, modelProfile, agent.Definition.ModelProfile.ScopeRef);
        definition["runtimeProfile"] = ReferenceNode(bindings, runtimeProfile, agent.Definition.RuntimeProfile.ScopeRef);
        definition.Remove("knowledge");
        definition.Remove("privateStores");
        if (agent.Definition.Knowledge.Count > 0) node["knowledgeRequirements"] = await ExportAgentKnowledgeAsync(agent, bindings, token);
        if (agent.Definition.PrivateStores.Count > 0) node["privateStoreRequirements"] = await ExportPrivateStoresAsync(agent, bindings, token);
        return ToElement(node);
    }

    private async Task<JsonArray> ExportAgentKnowledgeAsync(AgentResource agent,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings, CancellationToken ct)
    {
        var result = new JsonArray();
        foreach (var use in agent.Definition.Knowledge)
        {
            var entry = new JsonObject
            {
                ["key"] = use.Key,
                ["description"] = use.Description,
                ["required"] = use.Required,
                ["operations"] = new JsonArray(),
                ["contextProviders"] = new JsonArray()
            };
            if (use.Binding is { } exact && use.Version is { } adopted)
            {
                var target = (await store.GetExactAsync<KnowledgeBindingResource>(exact.Address, ct))?.Value;
                var version = (await store.GetExactAsync<KnowledgeVersionResource>(adopted.Address, ct))?.Value;
                if (target is null || target.Uid != exact.Uid || version is null || version.Uid != adopted.Uid || version.Digest != adopted.Digest)
                    throw new InvalidOperationException("The Agent's Knowledge selection has changed.");
                entry["binding"] = BindingNode(bindings, exact.Address.Address, exact.Address.ScopeRef);
                entry["version"] = version.Version;
                var offer = target.ToolOfferPublications.SingleOrDefault(item => item.Digest == use.ToolOfferDigest);
                entry["operations"] = JsonSerializer.SerializeToNode((use.Operations ?? []).Select(item =>
                {
                    var selected = offer?.Operations.SingleOrDefault(operation => operation.UnitUid == item.UnitUid && operation.Name == item.Name)
                        ?? throw new InvalidOperationException("The selected Tool offer is missing.");
                    return new AgentPackInformationBindings.SelectedOperation(selected.UnitKey, selected.Name,
                        AgentPackInformationBindings.OperationContract(selected.Operation, selected.Contract))
                    { PinKnowledgeRelease = item.PinKnowledgeRelease };
                }).ToArray(), JsonOptions);
                entry["contextProviders"] = JsonSerializer.SerializeToNode((use.ContextProviders ?? []).Select(digest =>
                {
                    var provider = target.ContextProviderPublications.Single(item => item.Digest == digest);
                    return new AgentPackInformationBindings.SelectedProvider(provider.Definition.Name,
                        AgentPackInformationBindings.ProviderContract(version, provider));
                }).ToArray(), JsonOptions);
            }
            else if (use.Required) throw new InvalidOperationException("The Agent's required Knowledge is unbound.");
            result.Add(entry);
        }
        return result;
    }

    private async Task<JsonArray> ExportPrivateStoresAsync(AgentResource agent,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings, CancellationToken ct)
    {
        var result = new JsonArray();
        foreach (var use in agent.Definition.PrivateStores)
        {
            if (use.Target is { Profile: not null, Existing: null } && use.ExpectedModelDigest is null)
            {
                var exact = use.Target.Profile;
                var publication = (await store.GetExactAsync<StoreProfileVersionResource>(exact.Address, ct))?.Value;
                if (publication is null || publication.Uid != exact.Uid || publication.Digest != exact.Digest)
                    throw new InvalidOperationException("The Agent's private Store profile publication has changed.");
                var local = publication.Definition;
                result.Add(new JsonObject
                {
                    ["key"] = use.Key,
                    ["version"] = publication.Version,
                    ["knowledgeKey"] = use.KnowledgeKey,
                    ["profile"] = BindingNode(bindings, local.Address, local.ScopeRef),
                    ["policy"] = JsonSerializer.SerializeToNode(use.Target.Policy, JsonOptions),
                    ["operations"] = JsonSerializer.SerializeToNode(use.Operations, JsonOptions)
                });
            }
            else throw new InvalidOperationException("The Agent's private Store requires an installation-specific target or model.");
        }
        return result;
    }

    private async Task<JsonElement> ExportFlowAsync(
        PackCompositionResourceKey key,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        IReadOnlyList<PackCompositionDependency>? dependencies,
        CancellationToken token)
    {
        var flow = await ReadFlowForExportAsync(key, token)
            ?? throw new PackValidationException("pack_composition_flow_unavailable", $"Flow '{key.Name}' or its exact publication was not found.");
        dependencies ??= await FlowDependenciesAsync(flow, token);
        var children = dependencies.Where(dependency => dependency.Target is { Kind: FlowResourceKinds.Flow, PublishedFlowVersion: not null })
            .Select(dependency => dependency.Target).Distinct().ToDictionary(target => target.Address);
        var graph = flow.Graph is { } definitionGraph ? definitionGraph with
        {
            Steps = definitionGraph.Steps.Select(step => step switch
            {
                FlowCallStepDefinition call => call with { Flow = PortableCall(call.Flow) },
                RepeatFlowStepDefinition repeat => repeat with { Flow = PortableCall(repeat.Flow) },
                AgentFlowStepDefinition agent => agent with { Agent = PortableAgent(agent.Agent) },
                RouterFlowStepDefinition router => router with
                {
                    Candidates = router.Candidates.Select(candidate => candidate with { Agent = PortableAgent(candidate.Agent) }).ToArray(),
                    Fallback = router.Fallback is { } fallback ? PortableAgent(fallback) : null
                },
                _ => step
            }).ToArray()
        } : null;
        var envelope = new DeclarativeResourceEnvelope<DeclarativeFlowDefinition>
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FlowResourceKinds.Flow,
            Metadata = new ResourceMetadata
            {
                Name = flow.Name,
                Tags = EditableFlowValues(flow.ResourceMetadata.Tags),
                Annotations = EditableFlowValues(flow.ResourceMetadata.Annotations)
            },
            Definition = new DeclarativeFlowDefinition
            {
                DisplayName = flow.DisplayName,
                Description = flow.Description,
                Version = flow.Version,
                Enabled = flow.Enabled,
                Spec = PortableDefinition(flow.Definition),
                Metadata = WithoutProvenance(flow.Metadata),
                Graph = graph,
                Publish = true,
                Activate = true
            }
        };
        var node = JsonSerializer.SerializeToNode(envelope, JsonOptions)!.AsObject();
        if (flow.Graph is not null)
        {
            var steps = node["definition"]?["graph"]?["steps"]?.AsArray();
            for (var index = 0; index < flow.Graph.Steps.Count; index++)
            {
                if (flow.Graph.Steps[index] is not AgentFlowStepDefinition { ModelProfileOverride: { } profile }) continue;
                var target = ResourceAddress.Create(profile.Namespace ?? flow.Id.Namespace, ModelResourceKinds.ModelProfile, profile.ResourceId);
                steps![index]!.AsObject()["modelProfileOverride"] = ReferenceNode(bindings, target);
            }
        }
        return ToElement(node);

        string PublishedVersion(string name, ResourceNamespace? ns, ResourceScopeRef? scope, string? exact)
        {
            var address = ResourceAddress.Create(ns ?? flow.Id.Namespace, FlowResourceKinds.Flow, name);
            if ((scope is null || scope == flow.ScopeRef) && children.TryGetValue(address, out var child)
                && child.PublishedFlowVersion is { } version && (exact is null || version == exact))
                return version;
            throw new PackValidationException("pack_composition_flow_unavailable", $"Flow '{name}' has no portable publication in the Pack.");
        }

        FlowCallReference PortableCall(FlowCallReference call) => new(call.ResourceId, FlowCallVersionStrategy.Exact,
            PublishedVersion(call.ResourceId, call.Namespace, call.ScopeRef,
                call.VersionStrategy == FlowCallVersionStrategy.Exact ? call.Version : null));

        FlowResourceReference PortableAgent(FlowResourceReference reference) => Dynamic(reference.ResourceId)
            ? reference : new(reference.ResourceId);

        FlowTargetReference PortableTarget(FlowTargetReference target) => Dynamic(target.Id) ? target : target.Kind switch
        {
            FlowTargetKind.Flow => new(FlowTargetKind.Flow, target.Id, PublishedVersion(target.Id, target.Namespace, target.ScopeRef, target.Version)),
            FlowTargetKind.Agent => new(FlowTargetKind.Agent, target.Id),
            _ => target
        };

        FlowDefinition PortableDefinition(FlowDefinition definition) => definition switch
        {
            DirectFlowDefinition direct => direct with { Target = PortableTarget(direct.Target) },
            RoutingFlowDefinition routing => routing with
            {
                Destinations = routing.Destinations.Select(PortableTarget).ToArray(),
                Fallback = routing.Fallback is { } fallback ? PortableTarget(fallback) : null
            },
            WorkflowFlowDefinition workflow => workflow with
            {
                Nodes = workflow.Nodes.Select(item => item.Target is { } target ? item with { Target = PortableTarget(target) } : item).ToArray()
            },
            OrchestrationFlowDefinition orchestration => orchestration with
            {
                Participants = orchestration.Participants.Select(PortableTarget).ToArray(),
                Pattern = orchestration.Pattern is MagenticOrchestrationPattern magentic
                    ? magentic with { Manager = PortableTarget(magentic.Manager) } : orchestration.Pattern
            },
            CompositeFlowDefinition composite => composite with
            {
                Flows = composite.Flows.Select(child => new FlowReference(new(child.FlowId.Value),
                    PublishedVersion(child.FlowId.Value, child.Namespace ?? child.FlowId.Namespace, child.ScopeRef,
                        child.UseActiveVersion ? null : child.Version), UseActiveVersion: false)).ToArray()
            },
            _ => definition
        };
    }

    private async Task<JsonElement> ExportKnowledgeAsync(PackCompositionResourceKey key, CancellationToken ct)
    {
        var stored = await ReadDefinitionAsync<KnowledgeResource>(key, ct)
            ?? throw new KeyNotFoundException($"Knowledge '{key.Name}' was not found.");
        var definition = stored.Value;
        var versions = await PublicationsAsync<KnowledgeVersionResource>(definition.ScopeRef!.Value, KnowledgeKinds.Version,
            item => item.KnowledgeUid == definition.Uid, ct);
        var listed = await ListedPublicationsAsync(versions, ct);
        var publication = listed.Where(item => KnowledgeDefinitionService.MatchesDefinition(item, definition.Definition))
            .MaxBy(item => item.PublishedAt);
        if (publication is null && versions.Count > 0)
            throw new InvalidOperationException("List or publish a version of the current Knowledge definition before exporting it.");
        return JsonSerializer.SerializeToElement(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = KnowledgeKinds.Knowledge,
            metadata = new ResourceMetadata { Name = definition.Name },
            definition = definition.Definition,
            publication = publication?.Version
        }, JsonOptions);
    }

    private async Task<PackCompositionResourceSnapshot?> GetStoreProfileAsync(PackCompositionResourceKey key, CancellationToken ct)
    {
        var stored = await store.GetAsync<StoreProfileDefinitionResource>(ResourceKey.Create(key.Kind, key.Name, key.NamespaceValue), ct);
        if (stored is null) return null;
        var profile = stored.Value;
        var target = profile.Definition.Storage.Storage;
        var binding = new PackCompositionDependency
        {
            Target = new(StorageResourceKinds.Storage, target.Name, target.Namespace) { BindingScope = target.ScopeRef },
            Relationship = "storage",
            Mode = PackCompositionDependencyMode.Binding,
            BindingTargetKind = PackBindingTargetKind.Storage
        };
        return new(StoreProfileItem(profile) with { DependencyCount = 1 }, [binding]);
    }

    private async Task<PackCompositionResourceSnapshot?> GetProjectionAsync(PackCompositionResourceKey key, CancellationToken ct)
    {
        var stored = await store.GetAsync<ProjectionResource>(ResourceKey.Create(key.Kind, key.Name, key.NamespaceValue), ct);
        if (stored is null) return null;
        var projection = stored.Value;
        var dependencies = projection.Definition.DataSources.Select(source => BindingDependency(source.DataSource, projection.Namespace,
            DataSourceResourceKinds.DataSource, PackBindingTargetKind.DataSource, $"dataSources.{source.Name}")).ToList();
        if (CanExportProjection(projection))
        {
            var composition = projection.Composition!;
            dependencies.Add(IncludePublishedFlow(composition.ProjectionFlow, "projectionFlow"));
            if (composition.RetrievalFlow is { } retrieval)
                dependencies.Add(IncludePublishedFlow(retrieval, "retrievalFlow"));
            dependencies.AddRange(composition.TransformationFlows.Select(pair => IncludePublishedFlow(pair.Value,
                $"dataSources.{pair.Key}.transformationFlow")));
        }
        return new(ProjectionItem(projection) with { DependencyCount = dependencies.Count }, dependencies);
    }

    private static PackCompositionDependency IncludePublishedFlow(ResolvedKnowledgeFlowBinding flow, string relationship) => new()
    {
        Target = new(FlowResourceKinds.Flow, flow.Name, flow.Namespace)
        { PublishedFlowVersion = flow.Version, PublishedFlowHash = flow.DefinitionHash },
        Relationship = relationship
    };

    private async Task<JsonElement> ExportProjectionAsync(PackCompositionResourceKey key,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings, CancellationToken ct)
    {
        var stored = await ReadDefinitionAsync<ProjectionResource>(key, ct)
            ?? throw new KeyNotFoundException($"Projection '{key.Name}' was not found.");
        var definition = stored.Value.Definition;
        if (!CanExportProjection(stored.Value))
            throw new InvalidOperationException("The selected Projection requires installation-specific output or acquisition targets.");
        var composition = stored.Value.Composition!;
        var envelope = new DeclarativeResourceEnvelope<ProjectionDefinition>
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ProjectionKinds.Projection,
            Metadata = CleanMetadata(stored.Value.Metadata),
            Definition = definition with
            {
                ProjectionFlow = Relative(composition.ProjectionFlow),
                RetrievalFlow = Relative(composition.RetrievalFlow),
                DataSources = definition.DataSources.Select(source => source with
                { TransformationFlow = Relative(composition.TransformationFlows.GetValueOrDefault(source.Name)) }).ToArray()
            }
        };
        var json = JsonSerializer.SerializeToNode(envelope, JsonOptions)!.AsObject();
        var sources = json["definition"]!["dataSources"]!.AsArray();
        for (var index = 0; index < sources.Count; index++)
        {
            var source = definition.DataSources[index].DataSource;
            sources[index]!["dataSource"] = BindingNode(bindings,
                source.Resolve(stored.Value.Namespace, DataSourceResourceKinds.DataSource), source.ScopeRef);
        }
        return ToElement(json);
    }

    private static KnowledgeFlowTarget? Relative(ResolvedKnowledgeFlowBinding? target) =>
        target is null ? null : new() { Name = target.Name, Version = target.Version, UseActiveVersion = false };

    private bool CanExportProjection(ProjectionResource projection)
    {
        var definition = projection.Definition;
        var composition = projection.Composition;
        var workspace = ResourceScopeRef.Workspace(workplaceContext.WorkspaceId.Value);
        return composition is not null && ProjectionPackResourceHandler.IsPortable(definition)
            && IsLocal(definition.ProjectionFlow?.ScopeRef) && IsLocal(definition.RetrievalFlow?.ScopeRef)
            && definition.DataSources.All(source => IsLocal(source.TransformationFlow?.ScopeRef))
            && IsPublishedLocal(composition.ProjectionFlow)
            && (definition.RetrievalFlow is null || composition.RetrievalFlow is { } retrieval && IsPublishedLocal(retrieval))
            && definition.DataSources.Where(source => source.TransformationFlow is not null).All(source =>
                composition.TransformationFlows.TryGetValue(source.Name, out var flow) && IsPublishedLocal(flow));

        bool IsLocal(ResourceScopeRef? scope) => scope is null || scope == workspace;
        bool IsPublishedLocal(ResolvedKnowledgeFlowBinding flow) => flow.ScopeRef == workspace && !string.IsNullOrWhiteSpace(flow.DefinitionHash);
    }

    private async Task<JsonElement> ExportStoreProfileAsync(PackCompositionResourceKey key,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings, CancellationToken ct)
    {
        var stored = await ReadDefinitionAsync<StoreProfileDefinitionResource>(key, ct)
            ?? throw new KeyNotFoundException($"Store profile '{key.Name}' was not found.");
        var definition = stored.Value.Definition;
        if (!CanExportStoreProfile(definition))
            throw new InvalidOperationException("The selected Store profile requires an installation-specific schema binding.");
        var storage = definition.Storage.Storage;
        var versions = await PublicationsAsync<StoreProfileVersionResource>(stored.Value.ScopeRef!.Value, StoreProfileKinds.Version,
            item => item.DefinitionUid == stored.Value.Uid, ct);
        var listed = await ListedPublicationsAsync(versions, ct);
        var publication = listed.Where(item => item.Snapshot.Storage == definition.Storage && item.Snapshot.StoreType == definition.StoreType
            && MatchesModel(item.Snapshot.ExpectedModel, definition.ExpectedModel?.Inline)
            && item.Snapshot.MinimumDeletionGuarantee == definition.MinimumDeletionGuarantee
            && item.Snapshot.Implementation.Operations.SequenceEqual(definition.Operations) && JsonElement.DeepEquals(item.Snapshot.Options, definition.Options))
            .MaxBy(item => item.PublishedAt);
        if (publication is null && versions.Count > 0)
            throw new InvalidOperationException("List or publish a version of the current Store profile before exporting it.");
        return ToElement(new JsonObject
        {
            ["apiVersion"] = ResourceApiVersions.CoreV1,
            ["kind"] = StoreProfileKinds.Definition,
            ["publication"] = publication?.Version,
            ["metadata"] = JsonSerializer.SerializeToNode(new ResourceMetadata { Name = stored.Value.Name }, JsonOptions),
            ["definition"] = new JsonObject
            {
                ["displayName"] = definition.DisplayName,
                ["description"] = definition.Description,
                ["enabled"] = definition.Enabled,
                ["storage"] = BindingNode(bindings, storage.Address, storage.ScopeRef),
                ["storeType"] = JsonSerializer.SerializeToNode(definition.StoreType, JsonOptions),
                ["options"] = JsonNode.Parse(definition.Options.GetRawText()),
                ["operations"] = JsonSerializer.SerializeToNode(definition.Operations, JsonOptions),
                ["minimumDeletionGuarantee"] = JsonSerializer.SerializeToNode(definition.MinimumDeletionGuarantee, JsonOptions),
                ["expectedModel"] = JsonSerializer.SerializeToNode(definition.ExpectedModel, JsonOptions)
            }
        });
    }

    private static bool CanExportStoreProfile(StoreProfileProperties definition) =>
        definition.ExpectedModel is null or { Inline: not null, Reference: null };

    private static bool MatchesModel(SchemaBindingSnapshot? published, InlineSchemaBinding? inline) =>
        inline is null ? published is null : published is { Source: null }
            && published.Format == inline.Format && published.Dialect == inline.Dialect
            && JsonElement.DeepEquals(published.Content, inline.Content);

    private static bool SameJson<T>(T left, T right) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(left), JsonSerializer.SerializeToElement(right));

    private async Task<IReadOnlyList<T>> ListedPublicationsAsync<T>(IReadOnlyList<T> publications, CancellationToken ct) where T : Resource
    {
        if (lifecycle is null || publications.Count == 0) return publications;
        var unlisted = await lifecycle.FindUnlistedAsync(publications.Select(publication => publication.Uid).ToArray(), ct);
        return publications.Where(publication => !unlisted.Contains(publication.Uid)).ToArray();
    }

    private async Task<IReadOnlyList<T>> PublicationsAsync<T>(ResourceScopeRef scope, string kind, Func<T, bool> matches, CancellationToken ct)
        where T : Resource
    {
        const int pageSize = 100;
        var found = new List<T>();
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await store.ListExactAsync<T>(scope, kind, skip, pageSize, ct);
            found.AddRange(page.Select(item => item.Value).Where(matches));
            if (page.Count < pageSize) return found;
        }
    }

    private async Task<JsonElement> ExportModelProfileAsync(
        PackCompositionResourceKey key,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        CancellationToken token)
    {
        var profile = (await ReadDefinitionAsync<ModelProfileResource>(key, token))?.Value
            ?? throw new KeyNotFoundException($"Model Profile '{key.Name}' was not found.");
        var clean = profile with
        {
            Uid = Guid.Empty,
            ScopeRef = null,
            Generation = 1,
            ETag = null,
            Metadata = CleanMetadata(profile.Metadata),
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Accepted }
        };
        var node = JsonSerializer.SerializeToNode(clean, JsonOptions)!.AsObject();
        var target = profile.Definition.Provider.Resolve(profile.Namespace, ModelResourceKinds.ModelProvider);
        node["definition"]!.AsObject()["provider"] = ReferenceNode(bindings, target, profile.Definition.Provider.ScopeRef);
        return ToElement(node);
    }

    private async Task<JsonElement> ExportModelProviderAsync(
        PackCompositionResourceKey key,
        IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        CancellationToken token)
    {
        var provider = (await ReadDefinitionAsync<ModelProviderResource>(key, token))?.Value
            ?? throw new KeyNotFoundException($"Model Provider '{key.Name}' was not found.");
        var clean = provider with
        {
            Uid = Guid.Empty,
            ScopeRef = null,
            Generation = 1,
            ETag = null,
            Metadata = CleanMetadata(provider.Metadata),
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Accepted }
        };
        var node = JsonSerializer.SerializeToNode(clean, JsonOptions)!.AsObject();
        var target = provider.Definition.Extension.Resolve(provider.Namespace, ExtensionKinds.ExtensionRegistration);
        var definition = node["definition"]!.AsObject();
        definition["extension"] = BindingNode(bindings, target, provider.Definition.Extension.ScopeRef);
        var valueBindings = definition["valueBindings"]?.AsArray();
        for (var index = 0; index < provider.Definition.ValueBindings.Count; index++)
        {
            var binding = provider.Definition.ValueBindings[index];
            var bindingNode = valueBindings![index]!.AsObject();
            if (binding.Kind == ModelProviderValueBindingKind.Parameter && binding.Parameter is { } parameter)
                bindingNode["parameter"] = BindingNode(bindings, parameter.Address, parameter.ScopeRef, "parameter");
            else if (binding.Kind == ModelProviderValueBindingKind.Secret && binding.Secret is { } secret)
                bindingNode["secret"] = BindingNode(bindings, secret.Address, secret.ScopeRef, "secret");
        }
        return ToElement(node);
    }

    private async Task<JsonElement> ExportParameterAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var parameter = (await ReadDefinitionAsync<ParameterResource>(key, token))?.Value
            ?? throw new KeyNotFoundException($"Parameter '{key.Name}' was not found.");
        var clean = parameter with
        {
            Uid = Guid.Empty,
            ScopeRef = null,
            Generation = 1,
            ETag = null,
            Metadata = CleanMetadata(parameter.Metadata),
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Accepted }
        };
        return JsonSerializer.SerializeToElement(clean, JsonOptions);
    }

    private async Task<JsonElement> ExportRuntimeProfileAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var runtime = (await ReadDefinitionAsync<RuntimeProfileResource>(key, token))?.Value
            ?? throw new KeyNotFoundException($"Runtime Profile '{key.Name}' was not found.");
        var clean = runtime with
        {
            Uid = Guid.Empty,
            ScopeRef = null,
            Generation = 1,
            ETag = null,
            Metadata = CleanMetadata(runtime.Metadata),
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Accepted }
        };
        return JsonSerializer.SerializeToElement(clean, JsonOptions);
    }

    private async Task<JsonElement> ExportEntryAsync(PackCompositionResourceKey key, CancellationToken token)
    {
        var entry = await workplace.GetEntryDraftAsync(workplaceContext.WorkspaceId, new(key.Name, key.NamespaceValue), token)
            ?? throw new KeyNotFoundException($"Entry '{key.Name}' was not found.");
        if (key.BindingScope is { } owner && owner != ResourceScopeRef.Workspace(entry.WorkspaceId.Value))
            throw new KeyNotFoundException($"Entry '{key.Name}' was not found in the selected Workspace.");
        var envelope = new DeclarativeResourceEnvelope<DeclarativeEntryDefinition>
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = EntryResourceKinds.Entry,
            Metadata = new ResourceMetadata { Name = entry.Name },
            Definition = new DeclarativeEntryDefinition
            {
                DisplayName = entry.DisplayName,
                Description = entry.Description,
                Presentation = entry.Presentation,
                Exposure = entry.Exposure,
                Binding = Relative(entry.Binding, entry.Id.Namespace),
                Behavior = entry.Behavior,
                Publish = true
            }
        };
        return JsonSerializer.SerializeToElement(envelope, JsonOptions);
    }

    private async Task<IReadOnlyList<PackCompositionDependency>> FlowDependenciesAsync(FlowResource flow, CancellationToken ct)
    {
        var result = new List<PackCompositionDependency>();
        foreach (var target in DefinitionTargets(flow.Definition))
        {
            if (Dynamic(target.Id) && target.Kind == FlowTargetKind.Agent) continue;
            if (target.Kind == FlowTargetKind.Flow)
                result.Add(await PublishedChildAsync(new(target.Id, target.Version is null ? FlowCallVersionStrategy.Active : FlowCallVersionStrategy.Exact,
                    target.Version, target.Namespace, target.ScopeRef)
                { DefinitionHash = target.DefinitionHash, ResourceUid = target.ResourceUid },
                    "flowTarget"));
            else
                result.Add(AgentDependency(new(target.Id, Version: long.TryParse(target.Version, out var generation) ? generation : null,
                    Namespace: target.Namespace, ScopeRef: target.ScopeRef, ResourceUid: target.ResourceUid, RevisionUid: target.RevisionUid,
                    DefinitionHash: target.DefinitionHash), "flowTarget", target.Version is not null));
        }
        foreach (var step in flow.Graph?.Steps ?? [])
        {
            if (step is AgentFlowStepDefinition agent)
            {
                if (!Dynamic(agent.Agent.ResourceId)) result.Add(AgentDependency(agent.Agent, "graphAgent"));
                if (agent.ModelProfileOverride is { } profile && !Dynamic(profile.ResourceId))
                    result.Add(BindingDependency(new(profile.ResourceId, @namespace: profile.Namespace), flow.Id.Namespace, ModelResourceKinds.ModelProfile, PackBindingTargetKind.ModelProfile, "modelProfileOverride"));
            }
            else if (step is RouterFlowStepDefinition router)
            {
                foreach (var candidate in router.Candidates.Where(candidate => !Dynamic(candidate.Agent.ResourceId)))
                    result.Add(AgentDependency(candidate.Agent, "routerAgent"));
                if (router.Fallback is { } fallback && !Dynamic(fallback.ResourceId))
                    result.Add(AgentDependency(fallback, "routerFallback"));
            }
            else if (step is FlowCallStepDefinition flowCall)
            {
                result.Add(await PublishedChildAsync(flowCall.Flow, "graphFlow"));
            }
            else if (step is RepeatFlowStepDefinition repeat)
            {
                result.Add(await PublishedChildAsync(repeat.Flow, "graphRepeatFlow"));
            }
            else if (step is ToolFlowStepDefinition tool)
            {
                result.Add(UnsupportedDependency(
                    new ResourceReference(tool.Tool.ResourceId, @namespace: tool.Tool.Namespace),
                    flow.Id.Namespace,
                    ToolResourceKinds.Tool,
                    "graphTool"));
            }
        }
        return result;

        PackCompositionDependency AgentDependency(FlowResourceReference reference, string relationship, bool requiresGeneration = false)
        {
            var dependency = IncludeDependency(reference.ResourceId, reference.Namespace ?? flow.Id.Namespace, AgentResourceKinds.Agent, relationship);
            if (reference is { Version: > 0, ResourceUid: { } agent, RevisionUid: { } revision, DefinitionHash: { Length: > 0 } hash }
                && agent != Guid.Empty && revision != Guid.Empty)
                return dependency with
                {
                    Target = dependency.Target with
                    {
                        AgentRevision = new(reference.ScopeRef ?? flow.ScopeRef, agent, reference.Version.Value, revision, hash)
                    }
                };
            if (reference.Version is not null || requiresGeneration || reference.ResourceUid is not null || reference.RevisionUid is not null
                || reference.DefinitionHash is not null || reference.ScopeRef is { } scope && scope != flow.ScopeRef)
                throw AgentRevisionUnavailable(reference.ResourceId, "The Flow does not identify a portable Agent revision.");
            return dependency;
        }

        async Task<PackCompositionDependency> PublishedChildAsync(FlowCallReference reference, string relationship)
        {
            var id = reference.Resolve(flow.Id.Namespace);
            var dependency = IncludeDependency(id.Value, id.Namespace, FlowResourceKinds.Flow, relationship);
            var unsupported = dependency with { Mode = PackCompositionDependencyMode.Unsupported };
            if (Dynamic(id.Value) || !id.Namespace.IsDefault || (reference.ScopeRef ?? flow.ScopeRef) != flow.ScopeRef)
                return unsupported;
            var current = (await flows.GetAsync(workplaceContext.WorkspaceId, id, ct))?.Value;
            if (current is null || current.ScopeRef != flow.ScopeRef || !current.Enabled
                || reference.ResourceUid is { } uid && uid != current.Uid)
                return unsupported;
            var version = reference.VersionStrategy == FlowCallVersionStrategy.Active ? current.ActiveVersion : reference.Version;
            if (string.IsNullOrWhiteSpace(version)) return unsupported;
            var child = (await flows.GetVersionExactAsync(flow.ScopeRef, id, version, ct))?.Value;
            if (child is null || child.ScopeRef != flow.ScopeRef || child.FlowId != id || child.Version != version)
                return unsupported;
            var hash = PublishedHash(child);
            if (reference.DefinitionHash is { } expected && expected != hash) return unsupported;
            return dependency with { Target = dependency.Target with { PublishedFlowVersion = version, PublishedFlowHash = hash } };
        }
    }

    private static string PublishedHash(FlowVersion publication) => publication.DefinitionHash ?? (publication.Graph is null
        ? FlowDefinitionHash.Compute(publication.Definition) : FlowDefinitionHash.Compute(publication.Graph));

    private static IEnumerable<FlowTargetReference> DefinitionTargets(FlowDefinition definition) => definition switch
    {
        DirectFlowDefinition direct => [direct.Target],
        RoutingFlowDefinition routing => routing.Destinations.Concat(routing.Fallback is null ? [] : [routing.Fallback]),
        WorkflowFlowDefinition workflow => workflow.Nodes.Where(node => node.Target is not null).Select(node => node.Target!),
        OrchestrationFlowDefinition orchestration => orchestration.Participants.Concat(orchestration.Pattern is MagenticOrchestrationPattern magentic ? [magentic.Manager] : []),
        CompositeFlowDefinition composite => composite.Flows.Select(flow => new FlowTargetReference(FlowTargetKind.Flow,
            flow.FlowId.Value, flow.UseActiveVersion ? null : flow.Version, flow.Namespace ?? flow.FlowId.Namespace, flow.ScopeRef)),
        _ => []
    };

    private Task<IReadOnlyList<StoredResource<T>>> ListCatalogueResourcesAsync<T>(string kind, CancellationToken token) where T : Resource =>
        lifecycle.ListPageAsync<T>((offset, limit, ct) => store.ListAsync<T>(ResourceNamespace.Default, kind, offset, limit, ct), 0, 1000, token);

    private async Task AddUnsupportedAsync<T>(ICollection<PackCompositionCatalogItem> target, string kind, string reason, CancellationToken token) where T : Resource
    {
        foreach (var stored in await ListCatalogueResourcesAsync<T>(kind, token))
            target.Add(new PackCompositionCatalogItem { Resource = new(kind, stored.Value.Name), DisplayName = DisplayName(stored.Value), Availability = PackCompositionAvailability.Unsupported, AvailabilityReason = reason });
    }

    private static PackCompositionCatalogItem AgentItem(AgentResource value) => new() { Owner = value.ScopeRef, Resource = new(AgentResourceKinds.Agent, value.Name, value.Namespace), DisplayName = value.Definition.DisplayName, Description = value.Definition.Description, Version = value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), Status = value.Status.ProvisioningState.ToString() };
    private static PackCompositionCatalogItem FlowItem(FlowResource value) => new() { Owner = value.ScopeRef, Resource = new(FlowResourceKinds.Flow, value.Name, value.Id.Namespace), DisplayName = value.DisplayName ?? value.Name, Description = value.Description, Version = value.ActiveVersion ?? value.Version, Status = value.ActiveVersion is null ? "Draft" : "Published" };
    private static PackCompositionCatalogItem EntryItem(EntryDraft value) => new() { Owner = ResourceScopeRef.Workspace(value.WorkspaceId.Value), Resource = new(EntryResourceKinds.Entry, value.Name, value.Id.Namespace), DisplayName = value.DisplayName, Description = value.Description, Version = value.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), Status = value.PublishedBinding is null ? "Draft" : "Published" };
    private static PackCompositionCatalogItem ModelProfileItem(ModelProfileResource value) => new() { Owner = value.ScopeRef, Resource = new(ModelResourceKinds.ModelProfile, value.Name, value.Namespace), DisplayName = value.Definition.DisplayName, Description = value.Definition.Description, Version = value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), Status = value.Status.ProvisioningState.ToString() };
    private static PackCompositionCatalogItem ModelProviderItem(ModelProviderResource value) => new() { Owner = value.ScopeRef, Resource = new(ModelResourceKinds.ModelProvider, value.Name, value.Namespace), DisplayName = value.Definition.DisplayName, Description = $"AEP contribution: {value.Definition.ContributionId}", Version = value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), Status = value.Status.ProvisioningState.ToString() };
    private static PackCompositionCatalogItem ParameterItem(ParameterResource value) => new() { Owner = value.ScopeRef, Resource = new(ParameterResourceKinds.Parameter, value.Name, value.Namespace), DisplayName = value.Definition.DisplayName, Description = "Visible nonsecret configuration. Explicit selection includes its reviewed value in the Pack.", Version = value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), Status = value.Status.ProvisioningState.ToString() };
    private static PackCompositionCatalogItem KnowledgeItem(KnowledgeResource value) => new()
    {
        Owner = value.ScopeRef,
        Resource = new(KnowledgeKinds.Knowledge, value.Name, value.Namespace),
        DisplayName = value.Definition.DisplayName,
        Description = value.Definition.Description,
        Version = value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Status = value.Status.ProvisioningState.ToString()
    };
    private static PackCompositionCatalogItem StoreProfileItem(StoreProfileDefinitionResource value) => new()
    {
        Owner = value.ScopeRef,
        Resource = new(StoreProfileKinds.Definition, value.Name, value.Namespace),
        DisplayName = value.Definition.DisplayName,
        Description = value.Definition.Description,
        Version = value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Status = value.Status.ProvisioningState.ToString(),
        Availability = CanExportStoreProfile(value.Definition) ? PackCompositionAvailability.Selectable : PackCompositionAvailability.Unsupported,
        AvailabilityReason = CanExportStoreProfile(value.Definition) ? null : "The Store profile requires an installation-specific schema binding."
    };
    private PackCompositionCatalogItem ProjectionItem(ProjectionResource value)
    {
        var portable = CanExportProjection(value);
        return new()
        {
            Owner = value.ScopeRef,
            Resource = new(ProjectionKinds.Projection, value.Name, value.Namespace),
            DisplayName = value.Definition.DisplayName,
            Description = value.Definition.Description,
            Version = value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Status = value.Status.ProvisioningState.ToString(),
            Availability = portable ? PackCompositionAvailability.Selectable : PackCompositionAvailability.Unsupported,
            AvailabilityReason = portable ? null : "The Projection requires installation-specific output or acquisition targets."
        };
    }
    private static PackCompositionCatalogItem RuntimeProfileItem(RuntimeProfileResource value) => new() { Owner = value.ScopeRef, Resource = new(RuntimeProfileResourceKinds.RuntimeProfile, value.Name, value.Namespace), DisplayName = value.Definition.DisplayName, Description = $"Runtime type: {value.Definition.RuntimeType}", Version = value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), Status = value.Status.ProvisioningState.ToString() };
    private static PackCompositionCatalogItem BindingItem(Resource value, string displayName, string reason) => new() { Owner = value.ScopeRef, Resource = new(value.Kind, value.Name, value.Namespace), DisplayName = displayName, Status = value.Status.ProvisioningState.ToString(), Availability = PackCompositionAvailability.BindingOnly, AvailabilityReason = reason };
    private static PackCompositionDependency IncludeDependency(string name, ResourceNamespace @namespace, string kind, string relationship) => new() { Target = new(kind, name, @namespace), Relationship = relationship };
    private static PackCompositionDependency BindingDependency(ResourceReference reference, ResourceNamespace owner, string kind,
        PackBindingTargetKind targetKind, string relationship) => new()
        {
            Target = BindingKey(reference.Resolve(owner, kind), reference.ScopeRef),
            Relationship = relationship,
            Mode = PackCompositionDependencyMode.Binding,
            BindingTargetKind = targetKind
        };
    private static PackCompositionDependency UnsupportedDependency(ResourceReference reference, ResourceNamespace owner, string kind, string relationship) => new() { Target = new(kind, reference.Name, reference.Namespace ?? owner), Relationship = relationship, Mode = PackCompositionDependencyMode.Unsupported };
    private static PackCompositionResourceKey BindingKey(ResourceAddress address, ResourceScopeRef? scope) =>
        new(address.Kind, address.Name, address.Namespace) { BindingScope = scope };

    private static JsonObject BindingNode(IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        ResourceAddress target, ResourceScopeRef? scope, string? referenceKind = null)
    {
        if (!bindings.TryGetValue(BindingKey(target, scope), out var name))
            throw new InvalidOperationException($"No Pack binding was generated for '{target}'.");
        var node = new JsonObject { ["binding"] = name };
        if (referenceKind is not null) node["referenceKind"] = referenceKind;
        return node;
    }

    private static JsonNode ReferenceNode(IReadOnlyDictionary<PackCompositionResourceKey, string> bindings,
        ResourceAddress target, ResourceScopeRef? scope = null) =>
        bindings.TryGetValue(BindingKey(target, scope), out var name)
            ? new JsonObject { ["binding"] = name }
            : JsonSerializer.SerializeToNode(new ResourceReference(target.Name), JsonOptions)!;
    private static JsonElement ToElement(JsonNode node) { using var document = JsonDocument.Parse(node.ToJsonString(JsonOptions)); return document.RootElement.Clone(); }
    private static EntryBinding Relative(EntryBinding binding, ResourceNamespace owner) => binding with { Namespace = binding.Namespace is null || binding.Namespace == owner ? null : binding.Namespace };
    private static IReadOnlyDictionary<string, string> EditableFlowValues(IReadOnlyDictionary<string, string> values) =>
        values.Where(pair => !FlowMetadataPatch.IsProtected(pair.Key)).ToDictionary(StringComparer.Ordinal);

    private static ResourceMetadata CleanMetadata(ResourceMetadata metadata) => metadata with { Namespace = ResourceNamespace.Default, Annotations = WithoutProvenance(metadata.Annotations) };
    private static IReadOnlyDictionary<string, string> WithoutProvenance(IReadOnlyDictionary<string, string> values) => values.Where(pair => !pair.Key.StartsWith("agentstration.io/pack.", StringComparison.Ordinal)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    private static string DisplayName(Resource value) => value switch { ModelProviderResource provider => provider.Definition.DisplayName, RuntimeProfileResource runtime => runtime.Definition.DisplayName, VaultResource vault => vault.Definition.DisplayName, ToolProviderResource provider => provider.Definition.DisplayName, ToolResource tool => tool.Definition.DisplayName, _ => value.Name };
    private static bool Dynamic(string value) => value.StartsWith("${", StringComparison.Ordinal);
    private static string BindingLabel(PackBindingTargetKind kind) => kind switch
    {
        PackBindingTargetKind.Secret => "Secret",
        PackBindingTargetKind.Parameter => "Parameter",
        PackBindingTargetKind.ModelProvider => "Model Provider",
        PackBindingTargetKind.RuntimeProfile => "Runtime Profile",
        PackBindingTargetKind.ExtensionRegistration => "Extension registration",
        _ => "Model Profile"
    };
    private static int KindOrder(string kind) => kind switch { EntryResourceKinds.Entry => 10, KnowledgeResourceKinds.Projection => 15, FlowResourceKinds.Flow => 20, AgentResourceKinds.Agent => 30, ModelResourceKinds.ModelProfile => 40, ModelResourceKinds.ModelProvider => 50, RuntimeProfileResourceKinds.RuntimeProfile => 60, ParameterResourceKinds.Parameter => 65, SecretResourceKinds.Secret => 70, _ => 100 };
    private static JsonSerializerOptions CreateJsonOptions() { var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }; options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)); return options; }
}
