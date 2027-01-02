using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs;

public sealed partial class PackAuthoringService(
    IResourceStore store,
    IPackArtifactStore artifacts,
    IPackArchiveReader archiveReader,
    PackManagementService installations,
    TimeProvider timeProvider)
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public Task<IReadOnlyList<StoredResource<PackProjectResource>>> ListProjectsAsync(CancellationToken cancellationToken) =>
        store.ListAllAsync<PackProjectResource>(PackAuthoringKinds.PackProject, cancellationToken);

    public async Task<StoredResource<PackProjectResource>?> GetProjectAsync(Guid projectId, CancellationToken cancellationToken) =>
        (await ListProjectsAsync(cancellationToken)).SingleOrDefault(value => value.Value.Uid == projectId);

    public Task<StoredResource<PackProjectResource>?> GetProjectExactAsync(ResourceScopeRef owner, ResourceNamespace ns, string name, CancellationToken token) =>
        owner.Kind != ResourceScopeKind.Workspace || !ns.IsDefault || !Guid.TryParseExact(name, "N", out _)
            ? Task.FromResult<StoredResource<PackProjectResource>?>(null)
            : store.GetExactAsync<PackProjectResource>(ScopedResourceAddress.Create(owner, ns, PackAuthoringKinds.PackProject, name), token);

    public async Task<StoredResource<PackProjectResource>> ForkAsync(PackIdentity source, ForkPackCommand command, CancellationToken cancellationToken)
    {
        ValidateCoordinate(command.Publisher, command.Name, command.Version);
        var installed = await installations.GetAsync(source, cancellationToken) ?? throw new PackNotFoundException(source);
        var sourceArtifact = installed.Value.Definition.SourceArtifact
            ?? throw new PackValidationException("pack_source_unavailable", "The installed Pack predates source retention and cannot be forked exactly.");
        var duplicate = (await ListProjectsAsync(cancellationToken)).Any(value =>
            string.Equals(value.Value.Definition.Publisher, command.Publisher, StringComparison.Ordinal)
            && string.Equals(value.Value.Definition.PackName, command.Name, StringComparison.Ordinal));
        if (duplicate) throw new PackValidationException("pack_project_identity_conflict", $"Pack Project '{command.Publisher}/{command.Name}' already exists.");

        var sourceBytes = await ReadArtifactAsync(sourceArtifact, cancellationToken);
        await using var sourceStream = new MemoryStream(sourceBytes, writable: false);
        var sourceArchive = await archiveReader.ReadAsync(sourceStream, sourceArtifact.FileName, cancellationToken);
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
                Audience = command.Audience ?? sourceArchive.Manifest.Metadata.Audience,
                Purpose = command.Purpose ?? sourceArchive.Manifest.Metadata.Purpose,
                DisplayName = command.DisplayName ?? sourceArchive.Manifest.Metadata.DisplayName ?? command.Name,
                Description = command.Description ?? sourceArchive.Manifest.Metadata.Description,
                Categories = sourceArchive.Manifest.Metadata.Categories.ToArray(),
                Tags = sourceArchive.Manifest.Metadata.Tags.ToArray(),
                Origin = new(source.Publisher, source.Name, installed.Value.Definition.Version, sourceArtifact.Sha256, installed.Value.Name),
                SourceResources = SourceResources(sourceArchive),
                SourceArtifact = sourceArtifact,
                CreatedAt = now,
                UpdatedAt = now
            }
        }, null, true, cancellationToken);
    }

    public async Task<StoredResource<PackProjectResource>> UpdateProjectAsync(Guid projectId, UpdatePackProjectCommand command, string etag, CancellationToken cancellationToken)
    {
        var current = await RequiredProjectAsync(projectId, cancellationToken);
        ValidateCoordinate(current.Value.Definition.Publisher, current.Value.Definition.PackName, command.Version);
        if (current.Value.Definition.SourceKind == PackProjectSourceKind.PortableProfile) PortablePackProfile.ValidateVersion(command.Version);
        var definition = current.Value.Definition with
        {
            Version = command.Version,
            Audience = command.Audience ?? current.Value.Definition.Audience,
            Purpose = command.Purpose ?? current.Value.Definition.Purpose,
            DisplayName = command.DisplayName,
            Description = command.Description,
            Categories = command.Categories?.ToArray() ?? current.Value.Definition.Categories,
            Tags = command.Tags?.ToArray() ?? current.Value.Definition.Tags,
            State = PackProjectState.Draft,
            Revision = checked(current.Value.Definition.Revision + 1),
            UpdatedAt = timeProvider.GetUtcNow()
        };
        return await store.PutAsync(current.Value with
        {
            Generation = checked(current.Value.Generation + 1),
            Definition = definition,
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded }
        }, etag, false, cancellationToken);
    }

    public async Task<IReadOnlyList<PackProjectSourceDocument>> ListSourceDocumentsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await RequiredProjectAsync(projectId, cancellationToken);
        var archive = await ReadSourceArchiveAsync(project.Value.Definition.SourceArtifact, cancellationToken);
        return ClaimedResources(archive)
            .OrderBy(resource => resource.Path, StringComparer.Ordinal)
            .Select(resource => new PackProjectSourceDocument(resource.Path, resource.Kind, resource.Name, JsonSerializer.Serialize(resource.Manifest, JsonOptions)))
            .ToArray();
    }

    public async Task<IReadOnlyList<PackProjectSourceDocument>> ListInstalledSourceDocumentsAsync(PackIdentity identity, CancellationToken cancellationToken)
    {
        var installed = await installations.GetAsync(identity, cancellationToken) ?? throw new PackNotFoundException(identity);
        if (installed.Value.Definition.SourceArtifact is not { } sourceArtifact) return [];
        var archive = await ReadSourceArchiveAsync(sourceArtifact, cancellationToken);
        return archive.Resources
            .OrderBy(resource => resource.Path, StringComparer.Ordinal)
            .Select(resource => new PackProjectSourceDocument(resource.Path, resource.Kind, resource.Name, JsonSerializer.Serialize(resource.Manifest, JsonOptions)))
            .ToArray();
    }

    public async Task<StoredResource<PackProjectResource>> UpdateSourceDocumentAsync(Guid projectId, UpdatePackProjectSourceCommand command, string etag, CancellationToken cancellationToken)
    {
        var current = await RequiredProjectAsync(projectId, cancellationToken);
        if (!string.Equals(current.ETag, etag, StringComparison.Ordinal)) throw new ResourceConcurrencyException("The Pack Project changed while its source was being edited.");
        var source = await ReadArtifactAsync(current.Value.Definition.SourceArtifact, cancellationToken);
        await using var sourceStream = new MemoryStream(source, writable: false);
        var archive = await archiveReader.ReadAsync(sourceStream, current.Value.Definition.SourceArtifact.FileName, cancellationToken);
        var existing = ClaimedResources(archive).SingleOrDefault(resource => string.Equals(resource.Path, command.Path, StringComparison.Ordinal))
            ?? throw new PackValidationException("pack_project_resource_not_found", $"Pack source resource '{command.Path}' was not found.");
        var manifest = JsonSerializer.Deserialize<JsonElement>(command.Source, JsonOptions);
        var identity = ReadIdentity(manifest, command.Path);
        if (!string.Equals(identity.Kind, existing.Kind, StringComparison.Ordinal) || !string.Equals(identity.Name, existing.Name, StringComparison.Ordinal))
            throw new PackValidationException("pack_project_resource_identity_immutable", "A Pack source resource kind and metadata.name cannot be changed in place.");
        if (current.Value.Definition.SourceKind == PackProjectSourceKind.PortableProfile)
        {
            var sourceNamespace = ReadNamespace(existing.Manifest);
            if (ReadNamespace(manifest) != sourceNamespace)
                throw new PackValidationException("pack_project_resource_identity_immutable", "A portable resource namespace cannot be changed in place.");
            manifest = PortablePackProfile.Definition(manifest, new(existing.Kind, existing.Name, sourceNamespace));
        }
        var bytes = BuildArchive(source, archive.Manifest, existing.Path, manifest);
        await using (var validationStream = new MemoryStream(bytes, writable: false))
            archive = await archiveReader.ReadAsync(validationStream, current.Value.Definition.SourceArtifact.FileName, cancellationToken);
        var artifact = await artifacts.SaveAsync(bytes, current.Value.Definition.SourceArtifact.FileName, cancellationToken);
        var now = timeProvider.GetUtcNow();
        return await store.PutAsync(current.Value with
        {
            Generation = checked(current.Value.Generation + 1),
            Definition = current.Value.Definition with
            {
                SourceArtifact = artifact,
                SourceResources = SourceResources(archive),
                State = PackProjectState.Draft,
                Revision = checked(current.Value.Definition.Revision + 1),
                LastBuildId = null,
                UpdatedAt = now
            },
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded }
        }, etag, false, cancellationToken);
    }

    public async Task<StoredResource<PackProjectBuildResource>> BuildAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await RequiredProjectAsync(projectId, cancellationToken);
        var source = await ReadArtifactAsync(project.Value.Definition.SourceArtifact, cancellationToken);
        await using var sourceStream = new MemoryStream(source, writable: false);
        var parsed = await archiveReader.ReadAsync(sourceStream, project.Value.Definition.SourceArtifact.FileName, cancellationToken);
        var manifest = parsed.Manifest with
        {
            Metadata = parsed.Manifest.Metadata with
            {
                Publisher = project.Value.Definition.Publisher,
                Name = project.Value.Definition.PackName,
                Version = project.Value.Definition.Version,
                Audience = project.Value.Definition.Audience,
                Purpose = project.Value.Definition.Purpose,
                DisplayName = project.Value.Definition.DisplayName,
                Description = project.Value.Definition.Description,
                Categories = project.Value.Definition.Categories,
                Tags = project.Value.Definition.Tags
            }
        };
        byte[] bytes;
        if (project.Value.Definition.SourceKind == PackProjectSourceKind.PortableProfile)
        {
            var profile = parsed.ProfileContents.Single();
            var updated = PortablePackProfile.UpdateDescriptor(manifest, profile);
            bytes = BuildArchive(source, updated.Manifest, updated.Path, updated.Document);
        }
        else
        {
            bytes = BuildArchive(source, manifest);
        }
        await using (var validationStream = new MemoryStream(bytes, writable: false))
            _ = await archiveReader.ReadAsync(validationStream, BuildFileName(project.Value.Definition), cancellationToken);
        var artifact = await artifacts.SaveAsync(bytes, BuildFileName(project.Value.Definition), cancellationToken);
        var now = timeProvider.GetUtcNow();
        var buildId = Guid.NewGuid();
        var build = await store.CreateImmutableAsync(new PackProjectBuildResource
        {
            Uid = buildId,
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackAuthoringKinds.PackProjectBuild,
            Metadata = new ResourceMetadata { Name = buildId.ToString("N") },
            Generation = 1,
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
            Definition = new PackProjectBuildProperties
            {
                ProjectId = projectId,
                ProjectRevision = project.Value.Definition.Revision,
                Publisher = project.Value.Definition.Publisher,
                PackName = project.Value.Definition.PackName,
                Version = project.Value.Definition.Version,
                PortableProfile = parsed.ProfileIndex is not null,
                Artifact = artifact,
                CreatedAt = now
            }
        }, cancellationToken);
        _ = await store.PutAsync(project.Value with
        {
            Generation = checked(project.Value.Generation + 1),
            Definition = project.Value.Definition with { State = PackProjectState.Built, LastBuildId = build.Value.Uid, UpdatedAt = now },
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded }
        }, project.ETag, false, cancellationToken);
        return build;
    }

    public async Task<IReadOnlyList<StoredResource<PackProjectBuildResource>>> ListBuildsAsync(Guid projectId, CancellationToken cancellationToken) =>
        (await store.ListAllAsync<PackProjectBuildResource>(PackAuthoringKinds.PackProjectBuild, cancellationToken))
            .Where(value => value.Value.Definition.ProjectId == projectId)
            .OrderByDescending(value => value.Value.Definition.CreatedAt)
            .ToArray();

    public async Task<StoredResource<PackProjectBuildResource>> GetBuildAsync(Guid projectId, Guid buildId, CancellationToken cancellationToken)
    {
        _ = await RequiredProjectAsync(projectId, cancellationToken);
        var build = (await store.ListAllAsync<PackProjectBuildResource>(PackAuthoringKinds.PackProjectBuild, cancellationToken))
            .SingleOrDefault(value => value.Value.Uid == buildId)
            ?? throw new KeyNotFoundException($"Pack build '{buildId}' was not found.");
        if (build.Value.Definition.ProjectId != projectId) throw new KeyNotFoundException($"Pack build '{buildId}' was not found in project '{projectId}'.");
        return build;
    }

    public async Task<Stream> OpenBuildAsync(Guid projectId, Guid buildId, CancellationToken cancellationToken)
    {
        var build = await GetBuildAsync(projectId, buildId, cancellationToken);
        return await artifacts.OpenReadAsync(build.Value.Definition.Artifact, cancellationToken);
    }

    public async Task<Stream?> OpenExactBuildAsync(ResourceScopeRef owner, Guid projectUid, Guid buildUid,
        PackArchivePin pin, CancellationToken cancellationToken)
    {
        if (owner == default || owner.Kind != ResourceScopeKind.Workspace || projectUid == Guid.Empty || buildUid == Guid.Empty)
            return null;
        var projectAddress = await FindAuthoringAddressAsync(owner, projectUid, PackAuthoringKinds.PackProject, cancellationToken);
        if (projectAddress is not { } exactProjectAddress) return null;
        var project = await store.GetExactAsync<PackProjectResource>(exactProjectAddress, cancellationToken);
        if (project?.Value is not { } exactProject || exactProject.Uid != projectUid || exactProject.ScopeRef != owner)
            return null;
        var buildAddress = await FindAuthoringAddressAsync(owner, buildUid, PackAuthoringKinds.PackProjectBuild, cancellationToken);
        if (buildAddress is not { } exactBuildAddress) return null;
        var build = await store.GetExactAsync<PackProjectBuildResource>(exactBuildAddress, cancellationToken);
        if (build?.Value is not { } exact || exact.ScopeRef != owner || exact.Uid != buildUid
            || exact.Definition.ProjectId != projectUid || exact.Definition.State != PackBuildState.Succeeded
            || exact.Definition.Publisher != pin.Identity.Publisher || exact.Definition.PackName != pin.Identity.Name
            || exact.Definition.Version != pin.Version || $"sha256:{exact.Definition.Artifact.Sha256}" != pin.ArchiveDigest)
            return null;
        return await artifacts.OpenReadAsync(exact.Definition.Artifact, cancellationToken);
    }

    private async Task<ScopedResourceAddress?> FindAuthoringAddressAsync(ResourceScopeRef owner, Guid uid, string kind, CancellationToken token)
    {
        var identity = await store.GetIdentityByUidAsync(uid, token);
        return identity is { Namespace.IsDefault: true } && identity.Uid == uid && identity.ScopeRef == owner && identity.Kind == kind
            && Guid.TryParseExact(identity.Name, "N", out _)
            ? new(owner, identity.Namespace, kind, identity.Name) : null;
    }

    public async Task<PackInstallationPreview> PreviewBuildAsync(Guid projectId, Guid buildId, CancellationToken cancellationToken)
    {
        var archive = await ReadBuildArchiveAsync(projectId, buildId, cancellationToken);
        RequireLegacyBuild(archive);
        return await installations.PreviewAsync(archive, cancellationToken);
    }

    public async Task<StoredResource<InstalledPackResource>> InstallBuildAsync(Guid projectId, Guid buildId, bool replaceExisting, CancellationToken cancellationToken)
        => await InstallBuildAsync(projectId, buildId, replaceExisting, [], cancellationToken);

    public async Task<StoredResource<InstalledPackResource>> InstallBuildAsync(
        Guid projectId,
        Guid buildId,
        bool replaceExisting,
        IReadOnlyList<PackBindingSelection> bindings,
        CancellationToken cancellationToken)
    {
        var archive = await ReadBuildArchiveAsync(projectId, buildId, cancellationToken);
        RequireLegacyBuild(archive);
        return await installations.InstallAsync(archive, replaceExisting, bindings, cancellationToken);
    }

    public Task<StoredResource<InstalledPackResource>> InstallBuildAsync(Guid projectId, Guid buildId, CancellationToken cancellationToken) =>
        InstallBuildAsync(projectId, buildId, false, cancellationToken);

    private async Task<PackArchive> ReadBuildArchiveAsync(Guid projectId, Guid buildId, CancellationToken cancellationToken)
    {
        var build = await GetBuildAsync(projectId, buildId, cancellationToken);
        var bytes = await ReadArtifactAsync(build.Value.Definition.Artifact, cancellationToken);
        await using var stream = new MemoryStream(bytes, writable: false);
        return await archiveReader.ReadAsync(stream, build.Value.Definition.Artifact.FileName, cancellationToken);
    }

    private async Task<PackArchive> ReadSourceArchiveAsync(PackArtifactReference reference, CancellationToken cancellationToken)
    {
        var bytes = await ReadArtifactAsync(reference, cancellationToken);
        await using var stream = new MemoryStream(bytes, writable: false);
        return await archiveReader.ReadAsync(stream, reference.FileName, cancellationToken);
    }

    private async Task<StoredResource<PackProjectResource>> RequiredProjectAsync(Guid projectId, CancellationToken cancellationToken) =>
        await GetProjectAsync(projectId, cancellationToken) ?? throw new KeyNotFoundException($"Pack Project '{projectId}' was not found.");

    private async Task<byte[]> ReadArtifactAsync(PackArtifactReference reference, CancellationToken cancellationToken)
    {
        await using var stream = await artifacts.OpenReadAsync(reference, cancellationToken);
        await using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        if (bytes.LongLength != reference.Length || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), reference.Sha256, StringComparison.Ordinal))
            throw new PackValidationException("pack_artifact_integrity_failed", "The stored Pack artifact does not match its recorded hash and length.");
        return bytes;
    }

    private static byte[] BuildArchive(byte[] source, PackManifest manifest)
        => BuildArchive(source, manifest, null, default);

    private static byte[] BuildArchive(byte[] source, PackManifest manifest, string? replacementPath, JsonElement replacement)
    {
        using var input = new ZipArchive(new MemoryStream(source, writable: false), ZipArchiveMode.Read);
        using var outputStream = new MemoryStream();
        using (var output = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            Write(output, "pack.json", manifestBytes);
            foreach (var entry in input.Entries
                         .Where(value => !string.IsNullOrEmpty(value.Name) && !IsManifest(value.FullName))
                         .OrderBy(value => value.FullName.Replace('\\', '/'), StringComparer.Ordinal))
            {
                var path = entry.FullName.Replace('\\', '/');
                if (string.Equals(path, replacementPath, StringComparison.Ordinal))
                {
                    var replacementBytes = JsonSerializer.SerializeToUtf8Bytes(replacement, JsonOptions);
                    Write(output, path, replacementBytes);
                }
                else
                {
                    using var sourceStream = entry.Open();
                    using var content = new MemoryStream();
                    sourceStream.CopyTo(content);
                    Write(output, path, content.ToArray());
                }
            }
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

    private static bool IsManifest(string path) => path.Replace('\\', '/') is "pack.yaml" or "pack.yml" or "pack.json";
    private static IEnumerable<PackResourceDocument> ClaimedResources(PackArchive archive) => archive.ProfileIndex is null
        ? archive.Resources : archive.ProfileContents.SelectMany(profile => profile.Resources).DistinctBy(resource => resource.Path, StringComparer.Ordinal);

    private static IReadOnlyList<PackProjectSourceResource> SourceResources(PackArchive archive) => ClaimedResources(archive)
        .Select(resource => new PackProjectSourceResource(resource.Kind, resource.Name, ReadNamespace(resource.Manifest), resource.Path, true))
        .ToArray();

    private static string ReadNamespace(JsonElement manifest) =>
        manifest.GetProperty("metadata").TryGetProperty("namespace", out var ns) && ns.ValueKind == JsonValueKind.String
            ? ns.GetString()! : ResourceNamespace.DefaultValue;

    private static void RequireLegacyBuild(PackArchive archive)
    {
        if (archive.ProfileIndex is not null)
            throw new PackValidationException("pack_profile_requires_bootstrap", "Browse this build's portable profiles and select an exact profile for Bootstrap preview.");
    }
    private static (string Kind, string Name) ReadIdentity(JsonElement manifest, string path)
    {
        if (manifest.ValueKind != JsonValueKind.Object || !manifest.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
            || !manifest.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object
            || !metadata.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            throw new PackValidationException("pack_project_resource_invalid", $"Pack source resource '{path}' requires kind and metadata.name.");
        return (kind.GetString()!, name.GetString()!);
    }
    private static string BuildFileName(PackProjectProperties value) => $"{value.Publisher}-{value.PackName}-{value.Version}.pack.zip";

    internal static void ValidateCoordinate(string publisher, string name, string version)
    {
        if (!NameRegex().IsMatch(publisher) || !NameRegex().IsMatch(name)) throw new PackValidationException("pack_project_identity_invalid", "Pack Project publisher and name must use lowercase ASCII letters, digits or '-' and start with a letter or digit.");
        if (!VersionRegex().IsMatch(version)) throw new PackValidationException("pack_project_version_invalid", "Pack Project versions must use Semantic Versioning.");
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,59}$", RegexOptions.CultureInvariant)] private static partial Regex NameRegex();
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$", RegexOptions.CultureInvariant)] private static partial Regex VersionRegex();
}
