using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Work;

namespace Agentstration.Packs;

public sealed partial class PackCompositionService(
    IResourceStore store,
    IPackArtifactStore artifacts,
    IPackArchiveReader archiveReader,
    IPackWorkspaceResourceCatalog catalog,
    TimeProvider timeProvider)
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public Task<IReadOnlyList<PackCompositionCatalogItem>> ListResourcesAsync(CancellationToken cancellationToken) =>
        catalog.ListAsync(cancellationToken);

    public async Task<PackCompositionPreview> PreviewAsync(
        PreviewPackCompositionCommand command,
        CancellationToken cancellationToken) => (await ComposeAsync(command, cancellationToken)).Preview;

    private async Task<(PackCompositionPreview Preview, IReadOnlyList<(string Path, JsonElement Manifest)>? Manifests)> ComposeAsync(
        PreviewPackCompositionCommand command, CancellationToken cancellationToken)
    {
        if (command.PortableProfile && catalog.WorkspaceScope is null)
            return (new([], [], [new("pack_portable_workspace_required", "Select a Workspace before composing a portable profile.",
                PackCompositionIssueSeverity.Error)]), null);

        var issues = new List<PackCompositionIssue>();
        var included = new Dictionary<ResourceAddress, (PackCompositionResourceSnapshot Snapshot, bool Explicit)>();
        var bindingUsages = new Dictionary<PackCompositionResourceKey, BindingUsage>();
        var visiting = new HashSet<ResourceAddress>();
        var selected = command.Resources.Distinct()
            .OrderBy(resource => resource.Kind switch
            {
                ProjectionKinds.Projection => 0,
                EntryResourceKinds.Entry => 1,
                FlowResourceKinds.Flow => 2,
                AgentResourceKinds.Agent => 3,
                _ => 4
            })
            .ThenBy(resource => resource.Kind, StringComparer.Ordinal)
            .ThenBy(resource => resource.Name, StringComparer.Ordinal)
            .ToArray();
        var selectedAddresses = selected.Select(resource => resource.Address).ToHashSet();
        var exactSelections = new Dictionary<ResourceAddress, PackCompositionResourceKey>();
        var seenSelections = new HashSet<HashSet<PackCompositionResourceKey>>(HashSet<PackCompositionResourceKey>.CreateSetComparer());
        var snapshots = new Dictionary<PackCompositionResourceKey, PackCompositionResourceSnapshot?>();

        while (true)
        {
            seenSelections.Add(exactSelections.Values.ToHashSet());
            included.Clear();
            bindingUsages.Clear();
            issues.Clear();
            var requiredSelections = new Dictionary<ResourceAddress, PackCompositionResourceKey>();
            foreach (var resource in selected)
                await IncludeAsync(resource, true, command.PortableProfile, selectedAddresses, included, bindingUsages, visiting, issues,
                    exactSelections, requiredSelections, snapshots, cancellationToken);

            // Only requirements reached in this traversal can constrain the next one.
            var required = requiredSelections.Values.ToHashSet();
            if (required.SetEquals(exactSelections.Values)) break;
            if (seenSelections.Contains(required))
            {
                issues.Add(new("pack_composition_flow_cycle", "Flow publication dependencies do not form a stable Pack composition.",
                    PackCompositionIssueSeverity.Error));
                break;
            }
            exactSelections = requiredSelections;
        }

        if (selected.Length == 0)
            issues.Add(new("pack_composition_empty", "Select at least one resource for the Pack.", PackCompositionIssueSeverity.Error));

        var bindingNames = CreateBindingNames(bindingUsages, command.PortableProfile);
        var ranks = new Dictionary<ResourceAddress, int>();
        var orderFlows = !issues.Any(issue => issue.Severity == PackCompositionIssueSeverity.Error)
            && included.Values.Any(value => value.Snapshot.Resource.Resource.Kind == FlowResourceKinds.Flow
                && value.Snapshot.Dependencies.Any(dependency => dependency.Target.Kind == FlowResourceKinds.Flow));
        var resources = included.Values
            .OrderBy(value => KindOrder(value.Snapshot.Resource.Resource.Kind))
            .ThenBy(value => value.Snapshot.Resource.Resource.Name, StringComparer.Ordinal)
            .Select(value => new PackCompositionPreviewResource(
                value.Snapshot.Resource.Resource,
                value.Snapshot.Resource.DisplayName,
                ResourcePath(value.Snapshot.Resource.Resource, orderFlows && value.Snapshot.Resource.Resource.Kind == FlowResourceKinds.Flow
                    ? FlowRank(value.Snapshot.Resource.Resource.Address) : null),
                value.Explicit,
                value.Snapshot.Dependencies))
            .ToArray();
        var bindings = bindingUsages
            .OrderBy(pair => bindingNames[pair.Key], StringComparer.Ordinal)
            .Select(pair => new PackCompositionPreviewBinding(
                bindingNames[pair.Key],
                pair.Value.TargetKind,
                pair.Value.DisplayName,
                pair.Value.Resource,
                pair.Value.UsedBy.OrderBy(value => value.Kind, StringComparer.Ordinal).ThenBy(value => value.Name, StringComparer.Ordinal).ToArray(),
                pair.Value.Required))
            .ToArray();
        var preview = new PackCompositionPreview(resources, bindings, issues);
        var manifests = command.PortableProfile && preview.CanCreate ? await ExportAsync(preview, issues, cancellationToken) : null;
        return (preview, manifests);

        int FlowRank(ResourceAddress address)
        {
            if (ranks.TryGetValue(address, out var saved)) return saved;
            var rank = included[address].Snapshot.Dependencies
                .Where(dependency => dependency is { Mode: PackCompositionDependencyMode.Include, Target.Kind: FlowResourceKinds.Flow })
                .Select(dependency => FlowRank(dependency.Target.Address) + 1).DefaultIfEmpty().Max();
            ranks.Add(address, rank);
            return rank;
        }
    }

    public async Task<StoredResource<PackProjectResource>> CreateProjectAsync(
        CreatePackProjectFromWorkspaceCommand command,
        CancellationToken cancellationToken)
    {
        PackAuthoringService.ValidateCoordinate(command.Publisher, command.Name, command.Version);
        if (command.PortableProfile) PortablePackProfile.ValidateVersion(command.Version);
        var (preview, exported) = await ComposeAsync(new(command.Resources) { PortableProfile = command.PortableProfile }, cancellationToken);
        var blocking = preview.Issues.FirstOrDefault(issue => issue.Severity == PackCompositionIssueSeverity.Error);
        if (blocking is not null) throw new PackValidationException(blocking.Code, blocking.Message);

        var duplicate = (await store.ListAllAsync<PackProjectResource>(PackAuthoringKinds.PackProject, cancellationToken)).Any(value =>
            string.Equals(value.Value.Definition.Publisher, command.Publisher, StringComparison.Ordinal)
            && string.Equals(value.Value.Definition.PackName, command.Name, StringComparison.Ordinal));
        if (duplicate) throw new PackValidationException("pack_project_identity_conflict", $"Pack Project '{command.Publisher}/{command.Name}' already exists.");

        var manifests = exported ?? await ExportAsync(preview, null, cancellationToken);
        var manifest = new PackManifest
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackKinds.Pack,
            Metadata = new PackMetadata
            {
                Publisher = command.Publisher,
                Name = command.Name,
                Version = command.Version,
                DisplayName = EmptyToNull(command.DisplayName) ?? command.Name,
                Description = EmptyToNull(command.Description),
                Audience = command.Audience,
                Purpose = command.Purpose,
                Categories = Clean(command.Categories),
                Tags = Clean(command.Tags)
            },
            Definition = new PackDefinition
            {
                Resources = manifests.Select(value => value.Path).ToArray(),
                Bindings = preview.Bindings.Select(binding => new PackBindingRequirement
                {
                    Name = binding.Name,
                    TargetKind = binding.TargetKind,
                    DisplayName = command.PortableProfile ? null : binding.DisplayName,
                    Description = command.PortableProfile ? null : $"Workspace {BindingLabel(binding.TargetKind)} used by {string.Join(", ", binding.UsedBy.Select(value => $"{value.Kind}/{value.Name}"))}.",
                    Required = binding.Required
                }).ToArray()
            }
        };
        if (command.PortableProfile)
            (manifest, manifests) = PortablePackProfile.Index(manifest, manifests);
        var archive = BuildArchive(manifest, manifests);
        var fileName = $"{command.Publisher}-{command.Name}-{command.Version}.pack.zip";
        await using (var validationStream = new MemoryStream(archive, writable: false))
            _ = await archiveReader.ReadAsync(validationStream, fileName, cancellationToken);
        var sourceArtifact = await artifacts.SaveAsync(archive, fileName, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var id = Guid.NewGuid();
        return await store.PutAsync(new PackProjectResource
        {
            Uid = id,
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackAuthoringKinds.PackProject,
            Metadata = new ResourceMetadata { Name = id.ToString("N") },
            Generation = 1,
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
            Definition = new PackProjectProperties
            {
                Publisher = command.Publisher,
                PackName = command.Name,
                Version = command.Version,
                Audience = command.Audience,
                Purpose = command.Purpose,
                DisplayName = manifest.Metadata.DisplayName,
                Description = manifest.Metadata.Description,
                Categories = manifest.Metadata.Categories,
                Tags = manifest.Metadata.Tags,
                SourceKind = command.PortableProfile ? PackProjectSourceKind.PortableProfile : PackProjectSourceKind.WorkspaceSnapshot,
                SourceResources = preview.Resources.Select(resource => new PackProjectSourceResource(
                    resource.Resource.Kind,
                    resource.Resource.Name,
                    resource.Resource.Namespace,
                    resource.Path,
                    resource.ExplicitlySelected)).ToArray(),
                SourceArtifact = sourceArtifact,
                CreatedAt = now,
                UpdatedAt = now
            }
        }, null, true, cancellationToken);
    }

    private async Task<List<(string Path, JsonElement Manifest)>> ExportAsync(PackCompositionPreview preview,
        ICollection<PackCompositionIssue>? portableIssues, CancellationToken cancellationToken)
    {
        var manifests = new List<(string Path, JsonElement Manifest)>();
        foreach (var resource in preview.Resources)
        {
            var bindings = preview.Bindings.Where(binding => binding.UsedBy.Contains(resource.Resource))
                .ToDictionary(binding => binding.WorkspaceResource, binding => binding.Name);
            try
            {
                var exportKey = portableIssues is null ? resource.Resource : resource.Resource with { BindingScope = catalog.WorkspaceScope };
                var native = await catalog.ExportAsync(exportKey, bindings, resource.Dependencies, cancellationToken);
                manifests.Add((resource.Path, portableIssues is null ? native : PortablePackProfile.Definition(native, resource.Resource)));
            }
            catch (PackValidationException exception) when (portableIssues is not null)
            {
                portableIssues.Add(new(exception.Code, exception.Message, PackCompositionIssueSeverity.Error, resource.Resource));
            }
            catch (Exception exception) when (portableIssues is not null && exception is (KeyNotFoundException or InvalidOperationException))
            {
                portableIssues.Add(new("pack_portable_definition_unavailable", $"'{resource.Resource.Kind}/{resource.Resource.Name}' could not be exported: {exception.Message}",
                    PackCompositionIssueSeverity.Error, resource.Resource));
            }
        }
        return manifests;
    }

    private async Task IncludeAsync(
        PackCompositionResourceKey resource,
        bool explicitlySelected,
        bool portableProfile,
        IReadOnlySet<ResourceAddress> explicitlySelectedResources,
        IDictionary<ResourceAddress, (PackCompositionResourceSnapshot Snapshot, bool Explicit)> included,
        IDictionary<PackCompositionResourceKey, BindingUsage> bindings,
        ISet<ResourceAddress> visiting,
        ICollection<PackCompositionIssue> issues,
        IReadOnlyDictionary<ResourceAddress, PackCompositionResourceKey> exactSelections,
        IDictionary<ResourceAddress, PackCompositionResourceKey> requiredSelections,
        IDictionary<PackCompositionResourceKey, PackCompositionResourceSnapshot?> snapshots,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsExact(resource))
            requiredSelections.TryAdd(resource.Address, resource);
        else if (exactSelections.TryGetValue(resource.Address, out var exact))
            resource = exact;
        if (!resource.NamespaceValue.IsDefault)
        {
            issues.Add(new("pack_composition_namespace_unsupported", "The first Pack Composer increment accepts resources from the default workspace namespace only.", PackCompositionIssueSeverity.Error, resource));
            return;
        }
        if (included.TryGetValue(resource.Address, out var existing))
        {
            if (resource.Kind == FlowResourceKinds.Flow && visiting.Contains(resource.Address))
            {
                issues.Add(new("pack_composition_flow_cycle", "The Pack contains a cycle of Flow dependencies.",
                    PackCompositionIssueSeverity.Error, resource));
                return;
            }
            var admitted = existing.Snapshot.Resource.Resource;
            if (IsExact(resource) && IsExact(admitted) && admitted != resource)
                issues.Add(resource.Kind == FlowResourceKinds.Flow
                    ? new("pack_composition_flow_version_conflict", "The Pack requires incompatible publications of the same Flow.",
                        PackCompositionIssueSeverity.Error, resource)
                    : new("pack_composition_agent_revision_conflict", "The Pack requires incompatible revisions of the same Agent.",
                        PackCompositionIssueSeverity.Error, resource));
            if (explicitlySelected && !existing.Explicit) included[resource.Address] = (existing.Snapshot, true);
            return;
        }
        if (!visiting.Add(resource.Address)) return;
        var snapshot = await ReadSnapshotAsync(resource);
        if (snapshot is null)
        {
            issues.Add(new("pack_composition_resource_missing", $"Resource '{resource.Kind}/{resource.Name}' was not found.", PackCompositionIssueSeverity.Error, resource));
            visiting.Remove(resource.Address);
            return;
        }
        if (snapshot.Resource.Availability != PackCompositionAvailability.Selectable)
        {
            issues.Add(new("pack_composition_resource_not_selectable", snapshot.Resource.AvailabilityReason ?? $"Resource '{resource.Kind}/{resource.Name}' cannot be included in a Pack.", PackCompositionIssueSeverity.Error, resource));
            visiting.Remove(resource.Address);
            return;
        }
        if (portableProfile && (catalog.WorkspaceScope is not { Kind: ResourceScopeKind.Workspace } owner || snapshot.Resource.Owner != owner))
        {
            issues.Add(new("pack_portable_definition_outside_workspace", $"'{resource.Kind}/{resource.Name}' belongs to another scope. Use it as a binding from a selected Workspace definition.",
                PackCompositionIssueSeverity.Error, resource));
            visiting.Remove(resource.Address);
            return;
        }

        included[resource.Address] = (snapshot, explicitlySelected);
        foreach (var dependency in snapshot.Dependencies)
        {
            if (dependency.Mode == PackCompositionDependencyMode.Include)
            {
                if (portableProfile && !explicitlySelectedResources.Contains(dependency.Target.Address))
                {
                    issues.Add(new("pack_portable_dependency_not_selected", $"Select '{dependency.Target.Kind}/{dependency.Target.Name}' to export '{resource.Kind}/{resource.Name}'.",
                        PackCompositionIssueSeverity.Error, dependency.Target));
                    continue;
                }
                await IncludeAsync(dependency.Target, false, portableProfile, explicitlySelectedResources, included, bindings, visiting, issues,
                    exactSelections, requiredSelections, snapshots, cancellationToken);
                continue;
            }
            if (dependency.Mode == PackCompositionDependencyMode.Binding && dependency.BindingTargetKind is { } targetKind)
            {
                if (targetKind is not (PackBindingTargetKind.Parameter or PackBindingTargetKind.Storage or PackBindingTargetKind.StoreProfile
                    or PackBindingTargetKind.DataSource or PackBindingTargetKind.KnowledgeBinding)
                    && (!portableProfile || dependency.Target.BindingScope is null || dependency.Target.BindingScope == catalog.WorkspaceScope)
                    && explicitlySelectedResources.Contains(dependency.Target.Address))
                {
                    await IncludeAsync(dependency.Target, false, portableProfile, explicitlySelectedResources, included, bindings, visiting, issues,
                    exactSelections, requiredSelections, snapshots, cancellationToken);
                    continue;
                }
                if (portableProfile && !PortablePackProfile.SupportsBinding(targetKind))
                {
                    issues.Add(new("pack_portable_binding_unsupported", $"'{resource.Kind}/{resource.Name}' requires a {BindingLabel(targetKind)} binding that has no portable Bootstrap representation.",
                        PackCompositionIssueSeverity.Error, resource));
                    continue;
                }
                var target = await ReadSnapshotAsync(dependency.Target);
                if (target is null)
                {
                    issues.Add(new("pack_composition_binding_target_missing", $"Required {BindingLabel(targetKind)} '{dependency.Target.Name}' was not found.", PackCompositionIssueSeverity.Error, resource));
                    continue;
                }
                if (!bindings.TryGetValue(dependency.Target, out var usage))
                {
                    usage = new(dependency.Target, targetKind, target.Resource.DisplayName, dependency.Required);
                    bindings[dependency.Target] = usage;
                }
                // A scoped dependency can also be explicitly included. Export indexes the consumer
                // by its catalog identity, while the binding retains the target's exact scope.
                usage.UsedBy.Add(snapshot.Resource.Resource);
                usage.Roles.Add($"{resource.Namespace}-{resource.Kind}-{resource.Name}-{dependency.Relationship}");
                usage.Required |= dependency.Required;
                continue;
            }
            issues.Add(new("pack_composition_dependency_unsupported", $"Dependency '{dependency.Target.Kind}/{dependency.Target.Name}' used by '{resource.Kind}/{resource.Name}' cannot yet be packaged or bound.", PackCompositionIssueSeverity.Error, resource));
        }
        visiting.Remove(resource.Address);

        async Task<PackCompositionResourceSnapshot?> ReadSnapshotAsync(PackCompositionResourceKey key)
        {
            if (!snapshots.TryGetValue(key, out var value))
                snapshots[key] = value = await catalog.GetAsync(key, cancellationToken);
            return value;
        }
    }

    private static bool IsExact(PackCompositionResourceKey resource) =>
        resource.PublishedFlowVersion is not null || resource.AgentRevision is not null;

    private static IReadOnlyDictionary<PackCompositionResourceKey, string> CreateBindingNames(
        IReadOnlyDictionary<PackCompositionResourceKey, BindingUsage> bindings, bool portableProfile)
    {
        var result = new Dictionary<PackCompositionResourceKey, string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in bindings.OrderBy(value => portableProfile ? value.Value.Roles.Min(StringComparer.Ordinal) : string.Empty, StringComparer.Ordinal)
                     .ThenBy(value => value.Key.Kind, StringComparer.Ordinal)
                     .ThenBy(value => value.Key.Name, StringComparer.Ordinal)
                     .ThenBy(value => value.Key.Namespace, StringComparer.Ordinal)
                     .ThenBy(value => value.Key.BindingScope?.Value, StringComparer.Ordinal))
        {
            var prefix = pair.Value.TargetKind switch
            {
                PackBindingTargetKind.Secret => "secret",
                PackBindingTargetKind.Parameter => "parameter",
                PackBindingTargetKind.ModelProvider => "provider",
                PackBindingTargetKind.RuntimeProfile => "runtime",
                PackBindingTargetKind.ExtensionRegistration => "extension",
                PackBindingTargetKind.Storage => "storage",
                PackBindingTargetKind.StoreProfile => "store-profile",
                PackBindingTargetKind.DataSource => "data-source",
                PackBindingTargetKind.KnowledgeBinding => "knowledge-binding",
                _ => "model"
            };
            var role = portableProfile ? pair.Value.Roles.Min(StringComparer.Ordinal) : pair.Value.Resource.Name;
            var baseName = Slug($"{prefix}-{role}");
            var name = baseName;
            var suffix = 1;
            while (!used.Add(name)) name = $"{baseName}-{++suffix}";
            result[pair.Key] = name;
        }
        return result;
    }

    private static byte[] BuildArchive(PackManifest manifest, IReadOnlyList<(string Path, JsonElement Manifest)> resources)
    {
        using var outputStream = new MemoryStream();
        using (var archive = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "pack.json", JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions));
            foreach (var resource in resources.OrderBy(value => value.Path, StringComparer.Ordinal))
                Write(archive, resource.Path, Encoding.UTF8.GetBytes(resource.Manifest.GetRawText()));
        }
        return outputStream.ToArray();
    }

    private static void Write(ZipArchive archive, string path, byte[] content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(content);
    }

    private static string ResourcePath(PackCompositionResourceKey resource, int? flowRank)
    {
        var directory = resource.Kind switch
        {
            AgentResourceKinds.Agent => "agents",
            FlowResourceKinds.Flow => "flows",
            KnowledgeResourceKinds.Projection => "data-projections",
            EntryResourceKinds.Entry => "entries",
            ModelResourceKinds.ModelProfile => "model-profiles",
            ModelResourceKinds.ModelProvider => "model-providers",
            ParameterResourceKinds.Parameter => "parameters",
            RuntimeProfileResourceKinds.RuntimeProfile => "runtime-profiles",
            _ => $"{resource.Kind.ToLowerInvariant()}s"
        };
        // Pack installation orders manifests of the same kind by path.
        return flowRank is { } rank ? FormattableString.Invariant($"{directory}/{rank:D8}/{resource.Name}.json")
            : $"{directory}/{resource.Name}.json";
    }
    private static int KindOrder(string kind) => kind switch { ParameterResourceKinds.Parameter => 5, ModelResourceKinds.ModelProvider => 10, RuntimeProfileResourceKinds.RuntimeProfile => 20, ModelResourceKinds.ModelProfile => 30, AgentResourceKinds.Agent => 40, FlowResourceKinds.Flow => 50, KnowledgeResourceKinds.Projection => 55, EntryResourceKinds.Entry => 60, _ => 100 };
    private static string BindingLabel(PackBindingTargetKind kind) => kind switch
    {
        PackBindingTargetKind.Secret => "Secret",
        PackBindingTargetKind.Parameter => "Parameter",
        PackBindingTargetKind.ModelProvider => "Model Provider",
        PackBindingTargetKind.RuntimeProfile => "Runtime Profile",
        PackBindingTargetKind.ExtensionRegistration => "Extension registration",
        PackBindingTargetKind.Storage => "Storage",
        PackBindingTargetKind.StoreProfile => "Store profile",
        PackBindingTargetKind.KnowledgeBinding => "Knowledge binding",
        PackBindingTargetKind.DataSource => "Data Source",
        _ => "Model Profile"
    };
    private static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static IReadOnlyList<string> Clean(IEnumerable<string> values) => values.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static string Slug(string value)
    {
        var result = InvalidSlugCharacters().Replace(value.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrWhiteSpace(result) ? "resource" : result[..Math.Min(result.Length, 60)];
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private sealed class BindingUsage(PackCompositionResourceKey resource, PackBindingTargetKind targetKind, string displayName, bool required)
    {
        public PackCompositionResourceKey Resource { get; } = resource;
        public PackBindingTargetKind TargetKind { get; } = targetKind;
        public string DisplayName { get; } = displayName;
        public bool Required { get; set; } = required;
        public HashSet<PackCompositionResourceKey> UsedBy { get; } = [];
        public HashSet<string> Roles { get; } = [];
    }

    [GeneratedRegex("[^a-z0-9-]+", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidSlugCharacters();
}
