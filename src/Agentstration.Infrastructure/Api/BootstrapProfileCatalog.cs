using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Agentstration.Web.Hosting;

internal sealed record BootstrapResourceSource(
    BootstrapResourceDocument Resource,
    string Location);

internal sealed record LoadedBootstrapProfile(
    BootstrapProfileSummary Summary,
    string DirectoryPath,
    IReadOnlyList<BootstrapResourceSource> Resources);

internal sealed record BootstrapProfileFilesSnapshot(
    string Name,
    string DirectoryPath,
    string Digest,
    IReadOnlyList<string> Files);

internal sealed record BootstrapProfileBindingDefinition
{
    public string Name { get; init; } = string.Empty;
    public BootstrapBindingTargetKind? TargetKind { get; init; }
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public bool Required { get; init; } = true;
    public ResourceReference? DefaultTarget { get; init; }
    public BootstrapContributionSelector? ExtensionTarget { get; init; }
}

internal sealed record BootstrapProfileDefinition
{
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public string TargetScope { get; init; } = "workspace";
    public IReadOnlyList<BootstrapProfileBindingDefinition> Bindings { get; init; } = [];
}

public sealed class BootstrapProfileCatalog(
    IConfiguration configuration,
    IHostEnvironment environment)
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private const string ConfigurationSection = "Agentstration:Bootstrap";
    private const string DescriptorFileName = "profile.yaml";
    private const int MaximumCatalogProfiles = 128;
    private const int MaximumProfilesPerApplication = 16;
    private const int MaximumFilesPerProfile = 256;
    private const int MaximumResourceFilesPerProfile = 128;
    private const int MaximumDocumentsPerProfile = 512;
    private const int MaximumBindingsPerProfile = 64;
    private const int MaximumManifestBytes = 1024 * 1024;
    private const long MaximumProfileBytes = 32L * 1024 * 1024;

    public int MaximumSelectedProfiles => MaximumProfilesPerApplication;

    internal static async Task<BootstrapProfileFiles> ReadFilesAsync(LoadedBootstrapProfile profile, string? file,
        CancellationToken cancellationToken)
    {
        // Only the manifests belonging to the already validated profile are exposed.
        var files = Directory.EnumerateFiles(profile.DirectoryPath, "*", SearchOption.TopDirectoryOnly)
            .Where(IsManifest).Select(Path.GetFileName).OfType<string>()
            .Order(StringComparer.Ordinal).ToArray();
        string? yaml = null;
        if (file is not null)
        {
            if (!files.Contains(file, StringComparer.Ordinal))
                throw new DeclarativeBootstrapException("bootstrap_profile_file_invalid");
            var path = Path.Combine(profile.DirectoryPath, file);
            var info = new FileInfo(path);
            RejectReparsePoint(info, "Bootstrap profile source");
            if (info.Length > MaximumManifestBytes)
                throw new DeclarativeBootstrapException("bootstrap_profile_file_invalid");
            yaml = await File.ReadAllTextAsync(path, cancellationToken);
            if (Encoding.UTF8.GetByteCount(yaml) > MaximumManifestBytes)
                throw new DeclarativeBootstrapException("bootstrap_profile_file_invalid");
        }
        return new(profile.Summary.Name, profile.Summary.Digest, files, file, yaml);
    }

    public async Task<BootstrapCatalogSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var options = configuration.GetSection(ConfigurationSection).Get<DeclarativeBootstrapOptions>() ?? new();
        string? rootPath;
        try { rootPath = ResolveRootPath(required: false); }
        catch (DeclarativeBootstrapException exception)
        {
            return new(null, options.InitialBootstrapEnabled, options.InitialProfiles, [], exception.Message);
        }
        if (rootPath is null)
            return new(null, options.InitialBootstrapEnabled, options.InitialProfiles, []);
        if (!Directory.Exists(rootPath))
            return new(rootPath, options.InitialBootstrapEnabled, options.InitialProfiles, [], $"Bootstrap root directory '{rootPath}' does not exist.");

        var directories = Directory.EnumerateDirectories(rootPath, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .Take(MaximumCatalogProfiles + 1)
            .ToArray();
        if (directories.Length > MaximumCatalogProfiles)
            return new(
                rootPath,
                options.InitialBootstrapEnabled,
                options.InitialProfiles,
                [],
                $"Bootstrap catalog contains more than {MaximumCatalogProfiles} profiles.");

        var profiles = new List<BootstrapProfileSummary>();
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(directory);
            try { profiles.Add((await LoadProfileAsync(rootPath, name, cancellationToken)).Summary); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                profiles.Add(new(name, name, null, BootstrapProfileScope.Workspace, 0, 0, string.Empty, [], false, exception.Message));
            }
        }
        return new(rootPath, options.InitialBootstrapEnabled, options.InitialProfiles, profiles);
    }

    internal async Task<IReadOnlyList<LoadedBootstrapProfile>> LoadAsync(
        IReadOnlyList<string> profiles,
        CancellationToken cancellationToken)
    {
        if (profiles.Count > MaximumProfilesPerApplication)
            throw new DeclarativeBootstrapException($"At most {MaximumProfilesPerApplication} bootstrap profiles can be applied together.");
        var duplicate = profiles.GroupBy(value => value, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new DeclarativeBootstrapException($"Bootstrap profile '{duplicate.Key}' is configured more than once.");
        var rootPath = ResolveRootPath(required: true)!;
        var loaded = new List<LoadedBootstrapProfile>(profiles.Count);
        foreach (var profile in profiles)
            loaded.Add(await LoadProfileAsync(rootPath, profile, cancellationToken));
        return loaded;
    }

    internal string ResolveStartupDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new DeclarativeBootstrapException("bootstrap_profile_path_required");
        var full = Path.GetFullPath(path, environment.ContentRootPath);
        for (var directory = new DirectoryInfo(full); directory is not null; directory = directory.Parent)
            RejectReparsePoint(directory, "Bootstrap startup directory");
        return full;
    }

    internal async Task<IReadOnlyList<BootstrapProfileFilesSnapshot>> InspectDirectoriesAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (paths.Count is < 1 or > MaximumProfilesPerApplication)
            throw new DeclarativeBootstrapException("bootstrap_profile_count_invalid");
        var profiles = new List<BootstrapProfileFilesSnapshot>(paths.Count);
        foreach (var path in paths)
        {
            var full = ResolveStartupDirectory(path);
            profiles.Add(await InspectProfileAsync(Path.GetDirectoryName(full)!, Path.GetFileName(full), cancellationToken));
        }
        if (profiles.Select(value => value.Name).Distinct(StringComparer.Ordinal).Count() != profiles.Count)
            throw new DeclarativeBootstrapException("bootstrap_profile_duplicate");
        return profiles;
    }

    internal async Task<IReadOnlyList<LoadedBootstrapProfile>> LoadDirectoriesAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
        await ReadProfilesAsync(await InspectDirectoriesAsync(paths, cancellationToken), cancellationToken);

    internal async Task<IReadOnlyList<LoadedBootstrapProfile>> ReadProfilesAsync(
        IReadOnlyList<BootstrapProfileFilesSnapshot> profiles, CancellationToken cancellationToken)
    {
        var loaded = new List<LoadedBootstrapProfile>(profiles.Count);
        foreach (var profile in profiles)
            loaded.Add(await ReadProfileAsync(profile, cancellationToken));
        return loaded;
    }

    internal Task<LoadedBootstrapProfile> LoadFromRootAsync(
        string rootPath,
        string profile,
        CancellationToken cancellationToken) =>
        LoadProfileAsync(rootPath, profile, cancellationToken);

    private async Task<LoadedBootstrapProfile> LoadProfileAsync(
        string rootPath,
        string profile,
        CancellationToken cancellationToken) =>
        await ReadProfileAsync(await InspectProfileAsync(rootPath, profile, cancellationToken), cancellationToken);

    private static async Task<BootstrapProfileFilesSnapshot> InspectProfileAsync(
        string rootPath,
        string profile,
        CancellationToken cancellationToken)
    {
        ValidateProfileName(profile);
        if (!Directory.Exists(rootPath))
            throw new DeclarativeBootstrapException($"Bootstrap root directory '{rootPath}' does not exist.");
        var profilePath = Path.GetFullPath(Path.Combine(rootPath, profile));
        if (!Directory.Exists(profilePath))
            throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' does not exist under root directory '{rootPath}'.");
        RejectReparsePoint(new DirectoryInfo(profilePath), $"Bootstrap profile '{profile}'");
        foreach (var directory in Directory.EnumerateDirectories(profilePath, "*", SearchOption.AllDirectories))
            RejectReparsePoint(new DirectoryInfo(directory), $"Bootstrap profile directory '{Path.GetRelativePath(profilePath, directory)}'");

        var allFiles = Directory.EnumerateFiles(profilePath, "*", SearchOption.AllDirectories)
            .OrderBy(path => Path.GetRelativePath(profilePath, path), StringComparer.Ordinal)
            .ToArray();
        if (allFiles.Length > MaximumFilesPerProfile)
            throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' contains more than {MaximumFilesPerProfile} files.");
        long totalBytes = 0;
        var buffer = new byte[64 * 1024];
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in allFiles)
        {
            var info = new FileInfo(file);
            var relativePath = Path.GetRelativePath(profilePath, file).Replace('\\', '/');
            RejectReparsePoint(info, $"Bootstrap profile file '{relativePath}'");
            if (info.Length > MaximumProfileBytes - totalBytes)
                throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' exceeds {MaximumProfileBytes} bytes.");
            digest.AppendData(Encoding.UTF8.GetBytes(relativePath));
            digest.AppendData([0]);
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
            {
                totalBytes += read;
                if (totalBytes > MaximumProfileBytes)
                    throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' exceeds {MaximumProfileBytes} bytes.");
                digest.AppendData(buffer.AsSpan(0, read));
            }
        }

        return new(profile, profilePath, Convert.ToHexStringLower(digest.GetHashAndReset()), allFiles);
    }

    private async Task<LoadedBootstrapProfile> ReadProfileAsync(
        BootstrapProfileFilesSnapshot snapshot, CancellationToken cancellationToken)
    {
        var (profile, profilePath, digest, files) = snapshot;
        var displayName = profile;
        string? description = null;
        var scope = BootstrapProfileScope.Workspace;
        IReadOnlyList<BootstrapProfileBinding> bindings = [];
        var descriptorPath = Path.Combine(profilePath, DescriptorFileName);
        if (File.Exists(descriptorPath))
        {
            var descriptor = await ReadDocumentsAsync(descriptorPath, profile, cancellationToken);
            if (descriptor.Count != 1)
                throw new DeclarativeBootstrapException($"Bootstrap profile descriptor '{profile}/{DescriptorFileName}' must contain exactly one document.");
            var document = descriptor[0];
            ValidateEnvelope(document, $"{profile}/{DescriptorFileName}");
            if (!string.Equals(document.Kind, BootstrapKinds.BootstrapProfile, StringComparison.Ordinal))
                throw new DeclarativeBootstrapException($"Bootstrap profile descriptor '{profile}/{DescriptorFileName}' must use kind '{BootstrapKinds.BootstrapProfile}'.");
            if (!string.Equals(document.Metadata.Name, profile, StringComparison.Ordinal))
                throw new DeclarativeBootstrapException($"Bootstrap profile descriptor metadata.name must match directory '{profile}'.");
            var definition = document.Definition.Deserialize<BootstrapProfileDefinition>(SerializerOptions)
                ?? throw new DeclarativeBootstrapException($"Bootstrap profile descriptor '{profile}/{DescriptorFileName}' requires a definition.");
            if (!Enum.TryParse<BootstrapProfileScope>(definition.TargetScope, true, out scope))
                throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' uses unsupported targetScope '{definition.TargetScope}'.");
            displayName = string.IsNullOrWhiteSpace(definition.DisplayName) ? profile : definition.DisplayName.Trim();
            description = string.IsNullOrWhiteSpace(definition.Description) ? null : definition.Description.Trim();
            bindings = ValidateBindings(profile, scope, definition.Bindings);
        }

        var resourceFiles = files.Where(path => Path.GetDirectoryName(path) == profilePath && IsManifest(path))
            .Where(path => !string.Equals(Path.GetFileName(path), DescriptorFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();
        if (resourceFiles.Length > MaximumResourceFilesPerProfile)
            throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' contains more than {MaximumResourceFilesPerProfile} resource files.");
        var resources = new List<BootstrapResourceSource>();
        foreach (var file in resourceFiles)
        {
            var documents = await ReadDocumentsAsync(file, profile, cancellationToken);
            for (var index = 0; index < documents.Count; index++)
            {
                var location = $"{profile}/{Path.GetFileName(file)} document {index + 1}";
                ValidateEnvelope(documents[index], location);
                resources.Add(new(documents[index], location));
                if (resources.Count > MaximumDocumentsPerProfile)
                    throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' contains more than {MaximumDocumentsPerProfile} resources.");
            }
        }

        return new(
            new(profile, displayName, description, scope, resourceFiles.Length, resources.Count, digest, bindings)
            {
                Topology = resources.Where(item => item.Resource.Kind is "Tenant" or "Workspace")
                    .Select(item => new BootstrapTopologyResource(item.Resource.Kind, item.Resource.Metadata.Name,
                        item.Resource.Definition.TryGetProperty("tenantRef", out var tenant) && tenant.TryGetProperty("name", out var name) ? name.GetString() : null)).ToArray()
            },
            profilePath,
            resources);
    }

    private async Task<IReadOnlyList<BootstrapResourceDocument>> ReadDocumentsAsync(
        string path,
        string profile,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (info.Length > MaximumManifestBytes)
            throw new DeclarativeBootstrapException($"Bootstrap file '{profile}/{Path.GetFileName(path)}' exceeds {MaximumManifestBytes} bytes.");
        try
        {
            return ResourceManifestSerializer.FromYamlDocuments<BootstrapResourceDocument>(
                await File.ReadAllTextAsync(path, cancellationToken));
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not DeclarativeBootstrapException)
        {
            throw new DeclarativeBootstrapException($"Bootstrap file '{profile}/{Path.GetFileName(path)}' contains invalid YAML or an invalid resource envelope.", exception);
        }
    }

    private string? ResolveRootPath(bool required)
    {
        var configuredPath = configuration[$"{ConfigurationSection}:Path"];
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            if (required)
                throw new DeclarativeBootstrapException($"{ConfigurationSection}:Path is required when bootstrap profiles are selected.");
            return null;
        }
        return Path.IsPathRooted(configuredPath)
            ? Path.GetFullPath(configuredPath)
            : Path.GetFullPath(configuredPath, environment.ContentRootPath);
    }

    internal static void ValidateProfileName(string profile)
    {
        if (string.IsNullOrWhiteSpace(profile)
            || !string.Equals(profile, profile.Trim(), StringComparison.Ordinal)
            || string.Equals(profile, ".", StringComparison.Ordinal)
            || string.Equals(profile, "..", StringComparison.Ordinal)
            || profile.Contains('/')
            || profile.Contains('\\')
            || !string.Equals(profile, Path.GetFileName(profile), StringComparison.Ordinal)
            || profile.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new DeclarativeBootstrapException($"Bootstrap profile name '{profile}' must be a single valid directory name.");
    }

    internal static void ValidateEnvelope(BootstrapResourceDocument resource, string location)
    {
        if (string.IsNullOrWhiteSpace(resource.ApiVersion))
            throw new DeclarativeBootstrapException($"Bootstrap resource '{location}' is missing apiVersion.");
        if (!string.Equals(resource.ApiVersion, ResourceApiVersions.CoreV1, StringComparison.Ordinal))
            throw new DeclarativeBootstrapException($"Bootstrap resource '{location}' uses unsupported apiVersion '{resource.ApiVersion}'. Expected '{ResourceApiVersions.CoreV1}'.");
        if (string.IsNullOrWhiteSpace(resource.Kind))
            throw new DeclarativeBootstrapException($"Bootstrap resource '{location}' is missing kind.");
        if (string.IsNullOrWhiteSpace(resource.Metadata.Name))
            throw new DeclarativeBootstrapException($"Bootstrap resource '{location}' is missing metadata.name.");
        if (resource.Definition.ValueKind != JsonValueKind.Object)
            throw new DeclarativeBootstrapException($"Bootstrap resource '{location}' requires an object definition.");
    }

    private static IReadOnlyList<BootstrapProfileBinding> ValidateBindings(
        string profile,
        BootstrapProfileScope scope,
        IReadOnlyList<BootstrapProfileBindingDefinition> definitions)
    {
        if (definitions.Count == 0) return [];
        if (scope != BootstrapProfileScope.Workspace && definitions.Any(binding => binding.ExtensionTarget is null
                && binding.TargetKind != BootstrapBindingTargetKind.ConnectedService))
            throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' can declare ordinary bindings only with Workspace scope, except Connected Service bindings.");
        if (definitions.Count > MaximumBindingsPerProfile)
            throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' declares more than {MaximumBindingsPerProfile} bindings.");
        var result = new List<BootstrapProfileBinding>(definitions.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in definitions)
        {
            if (string.IsNullOrWhiteSpace(binding.Name) || !string.Equals(binding.Name, binding.Name.Trim(), StringComparison.Ordinal))
                throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' contains a binding with an invalid name.");
            if (!names.Add(binding.Name))
                throw new DeclarativeBootstrapException($"Bootstrap profile '{profile}' declares binding '{binding.Name}' more than once.");
            if (binding.TargetKind is null)
                throw new DeclarativeBootstrapException($"Bootstrap profile binding '{profile}/{binding.Name}' requires targetKind.");
            if (binding.ExtensionTarget is not null && binding.DefaultTarget is not null)
                throw new DeclarativeBootstrapException($"Bootstrap binding '{profile}/{binding.Name}' cannot declare both defaultTarget and extensionTarget.");
            if (binding.ExtensionTarget is { } extensionTarget)
            {
                BootstrapExtensionReferencePreparation.Validate(extensionTarget);
                if (BootstrapExtensionReferencePreparation.BindingKind(binding.TargetKind.Value) != extensionTarget.Kind)
                    throw new DeclarativeBootstrapException($"Bootstrap binding '{profile}/{binding.Name}' has a contribution kind incompatible with targetKind.");
            }
            result.Add(new(
                binding.Name,
                binding.TargetKind.Value,
                string.IsNullOrWhiteSpace(binding.DisplayName) ? binding.Name : binding.DisplayName.Trim(),
                string.IsNullOrWhiteSpace(binding.Description) ? null : binding.Description.Trim(),
                binding.Required,
                binding.DefaultTarget,
                binding.ExtensionTarget));
        }
        return result;
    }

    private static bool IsManifest(string path) =>
        string.Equals(Path.GetExtension(path), ".yaml", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetExtension(path), ".yml", StringComparison.OrdinalIgnoreCase);

    private static void RejectReparsePoint(FileSystemInfo info, string label)
    {
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new DeclarativeBootstrapException($"{label} cannot be a symbolic link or reparse point.");
    }
}
