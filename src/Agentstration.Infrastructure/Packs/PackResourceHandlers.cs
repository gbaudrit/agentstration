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
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Profiles;
using Agentstration.Tools;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Infrastructure.Packs;

internal static class PackProvenance
{
    public static ResourceMetadata Add(ResourceMetadata metadata, PackIdentity pack, ResourceNamespace @namespace, string version)
    {
        var annotations = new Dictionary<string, string>(metadata.Annotations, StringComparer.Ordinal)
        {
            [PackProvenanceAnnotations.Publisher] = pack.Publisher,
            [PackProvenanceAnnotations.Name] = pack.Name,
            [PackProvenanceAnnotations.Version] = version
        };
        return metadata with { Namespace = @namespace, Annotations = annotations };
    }

    public static IReadOnlyDictionary<string, string> Add(IReadOnlyDictionary<string, string>? metadata, PackIdentity pack, string version)
    {
        var result = metadata is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        result[PackProvenanceAnnotations.Publisher] = pack.Publisher;
        result[PackProvenanceAnnotations.Name] = pack.Name;
        result[PackProvenanceAnnotations.Version] = version;
        return result;
    }
}

public sealed class ModelProviderPackResourceHandler(ModelProviderManagementService service) : IPackResourceHandler
{
    public string Kind => ModelResourceKinds.ModelProvider;
    public int InstallOrder => 10;
    public async Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken cancellationToken) =>
        await service.ValidateForCreateAsync(Parse(resource), cancellationToken);
    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => await service.GetAsync(@namespace, name, cancellationToken) is not null;
    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource); var stored = await service.CreateAsync(value with { Metadata = PackProvenance.Add(value.Metadata, pack, @namespace, packVersion) }, cancellationToken);
        return Managed(resource, @namespace, stored.ETag);
    }
    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var stored = await service.PutAsync(current.Namespace, current.Name, Parse(resource).Definition, current.VersionToken, cancellationToken);
        return Managed(resource, current.Namespace, stored.ETag);
    }
    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => (await service.GetAsync(@namespace, name, cancellationToken))?.ETag;
    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) => service.DeleteAsync(resource.Namespace, resource.Name, resource.VersionToken, cancellationToken);
    private static ModelProviderResource Parse(PackResourceDocument resource) => ResourceManifestSerializer.FromJson<ModelProviderResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace @namespace, string token) => new() { Namespace = @namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = token };
}

public sealed class ParameterPackResourceHandler(
    ParameterManagementService service,
    IResourceScopeOperations scopeOperations) : IPackResourceHandler
{
    public string Kind => ParameterResourceKinds.Parameter;
    public int InstallOrder => 5;
    public async Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken cancellationToken) =>
        await service.ValidateForCreateAsync(Parse(resource), cancellationToken);
    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        await service.GetExactAsync(TargetScope(), name, cancellationToken) is not null;
    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack,
        ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource);
        var stored = await service.CreateAsync(value with
        {
            ScopeRef = TargetScope(),
            Metadata = PackProvenance.Add(value.Metadata, pack, ResourceNamespace.Default, packVersion)
        }, cancellationToken);
        return Managed(resource, stored.ETag);
    }
    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current,
        PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var stored = await service.PutExactAsync(TargetScope(), current.Name, Parse(resource).Definition,
            current.VersionToken, cancellationToken);
        return Managed(resource, stored.ETag);
    }
    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        (await service.GetExactAsync(TargetScope(), name, cancellationToken))?.ETag;
    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) =>
        service.DeleteExactAsync(TargetScope(), resource.Name, resource.VersionToken, cancellationToken);
    private static ParameterResource Parse(PackResourceDocument resource) =>
        ResourceManifestSerializer.FromJson<ParameterResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, string token) => new()
    {
        Namespace = ResourceNamespace.Default,
        Kind = resource.Kind,
        Name = resource.Name,
        Path = resource.Path,
        VersionToken = token
    };

    private ResourceScopeRef TargetScope() => scopeOperations.DefaultScopeRef(ParameterResourceKinds.Parameter);
}

public sealed class RuntimeProfilePackResourceHandler(RuntimeProfileManagementService service) : IPackResourceHandler
{
    public string Kind => RuntimeProfileResourceKinds.RuntimeProfile;
    public int InstallOrder => 20;
    public Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken cancellationToken) { _ = Parse(resource); return Task.CompletedTask; }
    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => await service.GetAsync(@namespace, name, cancellationToken) is not null;
    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource); var stored = await service.CreateAsync(value with { Metadata = PackProvenance.Add(value.Metadata, pack, @namespace, packVersion) }, cancellationToken);
        return Managed(resource, @namespace, stored.ETag);
    }
    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var stored = await service.PutAsync(current.Namespace, current.Name, Parse(resource).Definition, current.VersionToken, cancellationToken);
        return Managed(resource, current.Namespace, stored.ETag);
    }
    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => (await service.GetAsync(@namespace, name, cancellationToken))?.ETag;
    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) => service.DeleteAsync(resource.Namespace, resource.Name, resource.VersionToken, cancellationToken);
    private static RuntimeProfileResource Parse(PackResourceDocument resource) => ResourceManifestSerializer.FromJson<RuntimeProfileResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace @namespace, string token) => new() { Namespace = @namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = token };
}

public sealed class ModelProfilePackResourceHandler(ModelProfileManagementService service) : IPackResourceHandler
{
    public string Kind => ModelResourceKinds.ModelProfile;
    public int InstallOrder => 30;
    public Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken cancellationToken) { _ = Parse(resource); return Task.CompletedTask; }
    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => await service.GetAsync(@namespace, name, cancellationToken) is not null;
    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource); var stored = await service.CreateAsync(value with { Metadata = PackProvenance.Add(value.Metadata, pack, @namespace, packVersion) }, cancellationToken);
        return Managed(resource, @namespace, stored.ETag);
    }
    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var stored = await service.PutAsync(current.Namespace, current.Name, Parse(resource).Definition, current.VersionToken, cancellationToken);
        return Managed(resource, current.Namespace, stored.ETag);
    }
    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => (await service.GetAsync(@namespace, name, cancellationToken))?.ETag;
    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) => service.DeleteAsync(resource.Namespace, resource.Name, resource.VersionToken, cancellationToken);
    private static ModelProfileResource Parse(PackResourceDocument resource) => ResourceManifestSerializer.FromJson<ModelProfileResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace @namespace, string token) => new() { Namespace = @namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = token };
}

public sealed class ToolSetPackResourceHandler(ToolSetService service) : IPackResourceHandler
{
    public string Kind => ToolResourceKinds.ToolSet;
    public int InstallOrder => 35;
    public Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken cancellationToken)
    {
        var value = Parse(resource);
        ToolSetService.Validate(value with { ScopeRef = value.ScopeRef ?? ResourceScopeRef.Workspace(Guid.Empty) });
        return Task.CompletedTask;
    }
    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        await service.GetAsync(@namespace, name, cancellationToken) is not null;
    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource);
        var stored = await service.CreateAsync(value with { Metadata = PackProvenance.Add(value.Metadata, pack, @namespace, packVersion) }, cancellationToken);
        return Managed(resource, @namespace, stored.ETag);
    }
    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource);
        var stored = await service.PutAsync(current.Namespace, current.Name, value.Definition, current.VersionToken, cancellationToken);
        return Managed(resource, current.Namespace, stored.ETag);
    }
    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        (await service.GetAsync(@namespace, name, cancellationToken))?.ETag;
    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) =>
        service.DeleteAsync(resource.Namespace, resource.Name, resource.VersionToken, cancellationToken);
    private static ToolSetResource Parse(PackResourceDocument resource) => ResourceManifestSerializer.FromJson<ToolSetResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace @namespace, string token) => new()
    {
        Namespace = @namespace,
        Kind = resource.Kind,
        Name = resource.Name,
        Path = resource.Path,
        VersionToken = token
    };
}

internal sealed class AgentPackResourceHandler(AgentManagementService service, AgentPackInformationBindings information) : IPackResourceHandler
{
    public string Kind => AgentResourceKinds.Agent;
    public int InstallOrder => 40;
    public async Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken cancellationToken) =>
        _ = await information.ResolveAsync(resource, Parse(resource), null, preview: true, cancellationToken);
    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => await service.GetAgentAsync(@namespace, name, cancellationToken) is not null;
    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = await information.ResolveAsync(resource, Parse(resource), null, preview: false, cancellationToken);
        var stored = await service.PutAgentAsync(value with { Metadata = PackProvenance.Add(value.Metadata, pack, @namespace, packVersion) }, null, true, cancellationToken);
        return Managed(resource, @namespace, stored.ETag);
    }
    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var installed = (await service.GetAgentAsync(current.Namespace, current.Name, cancellationToken))?.Value;
        var value = await information.ResolveAsync(resource, Parse(resource), installed, preview: false, cancellationToken);
        var stored = await service.PutAgentAsync(value with { Metadata = PackProvenance.Add(value.Metadata, pack, current.Namespace, packVersion) }, current.VersionToken, false, cancellationToken);
        return Managed(resource, current.Namespace, stored.ETag);
    }
    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => (await service.GetAgentAsync(@namespace, name, cancellationToken))?.ETag;
    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) => service.DeleteAgentAsync(resource.Namespace, resource.Name, resource.VersionToken, cancellationToken);
    private static AgentResource Parse(PackResourceDocument resource) => ResourceManifestSerializer.FromJson<AgentResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace @namespace, string token) => new() { Namespace = @namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = token };
}

public sealed class FlowPackResourceHandler(FlowService service, IFlowDefinitionValidator graphValidator, TimeProvider timeProvider, ICurrentRequestContext requestContext) : IPackResourceHandler
{
    public string Kind => FlowResourceKinds.Flow;
    public int InstallOrder => 50;
    public async Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken cancellationToken)
    {
        var value = Parse(resource); var now = timeProvider.GetUtcNow();
        var workspaceId = CurrentWorkspaceId();
        FlowValidator.Validate(new(ResourceScopeRef.Workspace(workspaceId.Value), new(resource.Name), resource.Name, value.Definition.Description, value.Definition.Version, value.Definition.Enabled, null, value.Definition.Spec, value.Definition.Metadata, now, now, value.Definition.DisplayName, value.Definition.Graph));
        if (value.Definition.Graph is not null)
        {
            var validation = await graphValidator.ValidateAsync(value.Definition.Graph, new(ResolveResources: false), cancellationToken);
            var error = validation.Issues.FirstOrDefault(issue => issue.Severity == FlowValidationSeverity.Error);
            if (error is not null) throw new FlowValidationException(error.Code, error.Message);
        }
    }
    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => await service.GetAsync(CurrentWorkspaceId(), new(name, @namespace), cancellationToken) is not null;
    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource); var definition = value.Definition;
        var workspaceId = CurrentWorkspaceId();
        var stored = await service.CreateAsync(workspaceId, new(resource.Name, definition.Description, definition.Version, definition.Enabled, definition.Spec, PackProvenance.Add(definition.Metadata, pack, packVersion), definition.Graph, definition.DisplayName), @namespace, cancellationToken);
        var flowId = new FlowId(resource.Name, @namespace);
        if (definition.Publish) { _ = await service.PublishVersionAsync(workspaceId, flowId, definition.Version, definition.Activate, cancellationToken); stored = (await service.GetAsync(workspaceId, flowId, cancellationToken))!; }
        return new() { Namespace = @namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = stored.ETag };
    }
    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource); var definition = value.Definition; var workspaceId = CurrentWorkspaceId(); var flowId = new FlowId(current.Name, current.Namespace);
        var stored = await service.UpdateAsync(workspaceId, flowId, new(definition.Description, definition.Version, definition.Enabled, definition.Spec, PackProvenance.Add(definition.Metadata, pack, packVersion), definition.Graph, definition.DisplayName), current.VersionToken, cancellationToken);
        if (definition.Publish && await service.GetVersionAsync(workspaceId, flowId, definition.Version, cancellationToken) is null)
        {
            _ = await service.PublishVersionAsync(workspaceId, flowId, definition.Version, definition.Activate, cancellationToken);
            stored = (await service.GetAsync(workspaceId, flowId, cancellationToken))!;
        }
        return new() { Namespace = current.Namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = stored.ETag };
    }
    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => (await service.GetAsync(CurrentWorkspaceId(), new(name, @namespace), cancellationToken))?.ETag;
    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) => service.DeleteAsync(CurrentWorkspaceId(), new(resource.Name, resource.Namespace), resource.VersionToken, cancellationToken);
    private WorkspaceId CurrentWorkspaceId() => new(requestContext.Current.WorkspaceId);
    private static DeclarativeResourceEnvelope<DeclarativeFlowDefinition> Parse(PackResourceDocument resource) => ResourceManifestSerializer.FromJson<DeclarativeResourceEnvelope<DeclarativeFlowDefinition>>(resource.Manifest.GetRawText());
}

public sealed class DataSourceProfilePackResourceHandler(
    DataSourceProfileService service,
    IResourceScopeOperations scopeOperations) : IPackResourceHandler
{
    public string Kind => DataSourceResourceKinds.DataSourceProfile;
    public int InstallOrder => 52;

    public Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources,
        CancellationToken cancellationToken)
    {
        var value = Parse(resource) with { ScopeRef = TargetScope() };
        DataSourceProfileService.Validate(value);
        return Task.CompletedTask;
    }

    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        await service.GetAsync(@namespace, name, TargetScope(), cancellationToken) is not null;

    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack,
        ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource);
        var stored = await service.CreateAsync(value with
        {
            ScopeRef = TargetScope(),
            Metadata = PackProvenance.Add(value.Metadata, pack, @namespace, packVersion)
        }, cancellationToken);
        _ = await service.PublishAsync(@namespace, value.Name, TargetScope(),
            new(value.Definition.Version, true), cancellationToken);
        stored = (await service.GetAsync(@namespace, value.Name, TargetScope(), cancellationToken))!;
        return Managed(resource, @namespace, stored.ETag);
    }

    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current,
        PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var definition = Parse(resource).Definition;
        var stored = await service.PutAsync(current.Namespace, current.Name, TargetScope(), definition,
            current.VersionToken, cancellationToken);
        if (await service.GetRevisionAsync(current.Namespace, current.Name, definition.Version, TargetScope(), cancellationToken) is null)
        {
            _ = await service.PublishAsync(current.Namespace, current.Name, TargetScope(),
                new(definition.Version, true), cancellationToken);
            stored = (await service.GetAsync(current.Namespace, current.Name, TargetScope(), cancellationToken))!;
        }
        return Managed(resource, current.Namespace, stored.ETag);
    }

    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name,
        CancellationToken cancellationToken) => (await service.GetAsync(@namespace, name, TargetScope(), cancellationToken))?.ETag;

    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) =>
        service.DeleteAsync(resource.Namespace, resource.Name, TargetScope(), resource.VersionToken, cancellationToken);

    private ResourceScopeRef TargetScope() => scopeOperations.DefaultScopeRef(DataSourceResourceKinds.DataSourceProfile);
    private static DataSourceProfileResource Parse(PackResourceDocument resource) =>
        ResourceManifestSerializer.FromJson<DataSourceProfileResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace @namespace, string token) => new()
    {
        Namespace = @namespace,
        Kind = resource.Kind,
        Name = resource.Name,
        Path = resource.Path,
        VersionToken = token
    };
}

public sealed class DataSourcePackResourceHandler(
    DataSourceManagementService service,
    DataSourceProfileService profiles,
    IResourceScopeOperations scopeOperations) : IPackResourceHandler
{
    public string Kind => DataSourceResourceKinds.DataSource;
    public int InstallOrder => 54;

    public async Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources,
        CancellationToken cancellationToken)
    {
        var value = Parse(resource) with { ScopeRef = TargetScope() };
        DataSourceManagementService.Validate(value);
        if (value.Definition.Dataset is not null) return;
        var reference = value.Definition.Profile;
        var ns = reference!.Namespace ?? value.Namespace;
        var planned = allResources.Any(candidate => candidate.Kind == DataSourceResourceKinds.DataSourceProfile
            && string.Equals(candidate.Name, reference.Name, StringComparison.Ordinal));
        if (!planned && await profiles.GetAsync(ns, reference.Name, reference.ScopeRef, cancellationToken) is null)
            throw new InvalidOperationException($"Referenced DataSourceProfile '{ns}/{reference.Name}' is not part of this Pack.");
    }

    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        await service.GetAsync(@namespace, name, TargetScope(), cancellationToken) is not null;

    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack,
        ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var value = Parse(resource);
        var stored = await service.CreateAsync(value with
        {
            ScopeRef = TargetScope(),
            Metadata = PackProvenance.Add(value.Metadata, pack, @namespace, packVersion)
        }, cancellationToken);
        return Managed(resource, @namespace, stored.ETag);
    }

    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current,
        PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var stored = await service.PutAsync(current.Namespace, current.Name, TargetScope(), Parse(resource).Definition,
            current.VersionToken, cancellationToken);
        return Managed(resource, current.Namespace, stored.ETag);
    }

    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name,
        CancellationToken cancellationToken) =>
        (await service.GetAsync(@namespace, name, TargetScope(), cancellationToken))?.ETag;

    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) =>
        service.DeleteAsync(resource.Namespace, resource.Name, TargetScope(), resource.VersionToken, cancellationToken);

    private ResourceScopeRef TargetScope() => scopeOperations.DefaultScopeRef(DataSourceResourceKinds.DataSource);
    private static DataSourceResource Parse(PackResourceDocument resource) =>
        ResourceManifestSerializer.FromJson<DataSourceResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace @namespace, string token) => new()
    {
        Namespace = @namespace,
        Kind = resource.Kind,
        Name = resource.Name,
        Path = resource.Path,
        VersionToken = token
    };
}

public sealed class KnowledgeSourcePackResourceHandler(
    KnowledgeSourceManagementService service,
    DataSourceManagementService dataSources,
    IKnowledgeFlowResolver flows,
    IResourceScopeOperations scopeOperations) : IPackResourceHandler
{
    public string Kind => KnowledgeResourceKinds.KnowledgeSource;
    public int InstallOrder => 55;

    public async Task ValidateAsync(
        PackResourceDocument resource,
        IReadOnlyList<PackResourceDocument> allResources,
        CancellationToken cancellationToken)
    {
        var value = Parse(resource) with { ScopeRef = TargetScope() };
        KnowledgeSourceManagementService.ValidateStructure(value);
        foreach (var binding in value.Definition.DataSources)
        {
            var reference = binding.DataSource;
            var ns = reference.Namespace ?? value.Namespace;
            var planned = allResources.Any(candidate => candidate.Kind == DataSourceResourceKinds.DataSource
                && string.Equals(candidate.Name, reference.Name, StringComparison.Ordinal));
            if (!planned && await dataSources.GetAsync(ns, reference.Name, reference.ScopeRef, cancellationToken) is null)
                throw new InvalidOperationException($"Referenced DataSource '{ns}/{reference.Name}' is not part of this Pack.");
            await ValidateBindingAsync(value, binding.TransformationFlow, allResources, cancellationToken);
        }
        await ValidateBindingAsync(value, value.Definition.ProjectionFlow, allResources, cancellationToken);
        await ValidateBindingAsync(value, value.Definition.RetrievalFlow, allResources, cancellationToken);
    }

    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        await service.GetExactAsync(TargetScope(), new(name, @namespace), cancellationToken) is not null;

    public async Task<ManagedPackResource> InstallAsync(
        PackResourceDocument resource,
        PackIdentity pack,
        ResourceNamespace @namespace,
        string packVersion,
        CancellationToken cancellationToken)
    {
        var value = Parse(resource);
        var stored = await service.CreateAsync(value with
        {
            ScopeRef = TargetScope(),
            Metadata = PackProvenance.Add(value.Metadata, pack, @namespace, packVersion)
        }, cancellationToken);
        return Managed(resource, @namespace, stored.ETag);
    }

    public async Task<ManagedPackResource> UpdateAsync(
        PackResourceDocument resource,
        ManagedPackResource current,
        PackIdentity pack,
        string packVersion,
        CancellationToken cancellationToken)
    {
        var stored = await service.PutExactAsync(TargetScope(), new(current.Name, current.Namespace),
            Parse(resource).Definition, current.VersionToken, cancellationToken);
        return Managed(resource, current.Namespace, stored.ETag);
    }

    public async Task<string?> GetVersionTokenAsync(
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken) =>
        (await service.GetExactAsync(TargetScope(), new(name, @namespace), cancellationToken))?.ETag;

    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) =>
        service.DeleteExactAsync(TargetScope(), new(resource.Name, resource.Namespace), resource.VersionToken, cancellationToken);

    private async Task ValidateBindingAsync(
        KnowledgeSourceResource source,
        KnowledgeFlowTarget? target,
        IReadOnlyList<PackResourceDocument> allResources,
        CancellationToken cancellationToken)
    {
        if (target is null) return;
        var planned = allResources.FirstOrDefault(candidate =>
            candidate.Kind == FlowResourceKinds.Flow
            && string.Equals(candidate.Name, target.Name, StringComparison.Ordinal));
        if (planned is not null)
        {
            var flow = ResourceManifestSerializer.FromJson<DeclarativeResourceEnvelope<DeclarativeFlowDefinition>>(
                planned.Manifest.GetRawText());
            var compatible = flow.Definition.Publish
                && (target.UseActiveVersion
                    ? flow.Definition.Activate
                    : string.Equals(flow.Definition.Version, target.Version, StringComparison.Ordinal));
            if (compatible) return;
        }
        _ = await flows.ResolveAsync(TargetScope(), source.Namespace, target, cancellationToken);
    }

    private ResourceScopeRef TargetScope() => scopeOperations.DefaultScopeRef(KnowledgeResourceKinds.KnowledgeSource);
    private static KnowledgeSourceResource Parse(PackResourceDocument resource) =>
        ResourceManifestSerializer.FromJson<KnowledgeSourceResource>(resource.Manifest.GetRawText());
    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace @namespace, string token) => new()
    {
        Namespace = @namespace,
        Kind = resource.Kind,
        Name = resource.Name,
        Path = resource.Path,
        VersionToken = token
    };
}

public sealed class EntryPackResourceHandler(EntryAdministrationService service, IWorkplaceRepository repository, TimeProvider timeProvider, ICurrentRequestContext requestContext) : IPackResourceHandler
{
    public string Kind => EntryResourceKinds.Entry;
    public int InstallOrder => 60;
    public Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken cancellationToken)
    {
        var value = Parse(resource); WorkplaceValidation.Validate(ToDraft(CurrentWorkspaceId(), resource.Name, ResourceNamespace.Default, value.Definition, timeProvider.GetUtcNow())); return Task.CompletedTask;
    }
    public async Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => await repository.GetEntryDraftAsync(CurrentWorkspaceId(), new(name, @namespace), cancellationToken) is not null || await repository.GetEntryAsync(CurrentWorkspaceId(), new(name, @namespace), cancellationToken) is not null;
    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken)
    {
        var workspaceId = CurrentWorkspaceId(); var definition = Parse(resource).Definition; var saved = await service.SaveAsync(ToDraft(workspaceId, resource.Name, @namespace, definition, timeProvider.GetUtcNow()), cancellationToken);
        var published = definition.Publish ? await service.PublishAsync(workspaceId, saved.Id, cancellationToken) : null;
        return new() { Namespace = @namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = $"{saved.Revision}:{published?.Version ?? 0}" };
    }
    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken)
    {
        var workspaceId = CurrentWorkspaceId(); var definition = Parse(resource).Definition; var saved = await service.SaveAsync(ToDraft(workspaceId, current.Name, current.Namespace, definition, timeProvider.GetUtcNow()), cancellationToken);
        var published = definition.Publish ? await service.PublishAsync(workspaceId, saved.Id, cancellationToken) : null;
        return new() { Namespace = current.Namespace, Kind = resource.Kind, Name = resource.Name, Path = resource.Path, VersionToken = $"{saved.Revision}:{published?.Version ?? 0}" };
    }
    public async Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken)
    {
        var workspaceId = CurrentWorkspaceId(); var id = new EntryId(name, @namespace); var draft = await repository.GetEntryDraftAsync(workspaceId, id, cancellationToken); if (draft is null) return null;
        var published = await repository.GetEntryAsync(workspaceId, id, cancellationToken); return $"{draft.Revision}:{published?.Version ?? 0}";
    }
    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) => service.DeleteAsync(CurrentWorkspaceId(), new(resource.Name, resource.Namespace), options.RemoveDashboardReferences, options.CloseInteractions, cancellationToken);
    private static DeclarativeResourceEnvelope<DeclarativeEntryDefinition> Parse(PackResourceDocument resource) => ResourceManifestSerializer.FromJson<DeclarativeResourceEnvelope<DeclarativeEntryDefinition>>(resource.Manifest.GetRawText());
    private WorkspaceId CurrentWorkspaceId() => new(requestContext.Current.WorkspaceId);
    private static EntryDraft ToDraft(WorkspaceId workspaceId, string name, ResourceNamespace @namespace, DeclarativeEntryDefinition definition, DateTimeOffset now) => new() { WorkspaceId = workspaceId, Id = new(name, @namespace), Name = name, DisplayName = definition.DisplayName ?? name, Description = definition.Description, Presentation = definition.Presentation, Exposure = definition.Exposure, Binding = definition.Binding, Behavior = definition.Behavior, UpdatedAt = now };
}
