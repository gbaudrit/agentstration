using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Web.Console;

public interface IPacksClient
{
    Task<IReadOnlyList<InstalledPackResource>> GetPacksAsync(CancellationToken cancellationToken);
    Task<PackDeploymentInventoryPage> ListDeploymentInventoryAsync(ResourceScopeRef workspace, int limit,
        PackDeploymentInventoryCursor? cursor, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack deployment inventory.");
    Task<PackDeploymentInventoryDetails> GetDeploymentInventoryAsync(ResourceScopeRef workspace, PackIdentity identity,
        Guid deploymentUid, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack deployment inventory.");
    Task<ResourceSnapshot<InstalledPackResource>> GetPackAsync(string publisher, string name, CancellationToken cancellationToken);
    Task<ResourceSnapshot<InstalledPackResource>> GetPackAtScopeAsync(ResourceScopeRef scopeRef, string publisher, string name, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support exact scoped Pack inspection.");
    Task<ResourceSnapshot<InstalledPackResource>> GetPackAtAddressAsync(ScopedResourceAddress address, CancellationToken token) =>
        throw new NotSupportedException("This client does not support exact Pack address reads.");
    Task<IReadOnlyList<PackProjectSourceDocument>> GetPackResourcesAsync(string publisher, string name, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PackProjectSourceDocument>>([]);
    Task<PackInstallationPreview> PreviewAsync(byte[] archive, string fileName, CancellationToken cancellationToken);
    Task<PackImportPreview> PreviewImportAsync(byte[] archive, string fileName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack imports.");
    Task<PackImportResult> ImportAsync(byte[] archive, string fileName, string archiveDigest, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack imports.");
    Task<PackImportPreview> PreviewSourceImportAsync(SourcePackSelection selection, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Source Pack imports.");
    Task<PackImportResult> ImportSourceAsync(PackImportProof proof, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Source Pack imports.");
    Task<ResourceSnapshot<InstalledPackResource>> InstallAsync(byte[] archive, string fileName, bool replaceExisting, bool removeDashboardReferences, IReadOnlyList<PackBindingSelection> bindings, CancellationToken cancellationToken);
    Task UninstallAsync(string publisher, string name, string etag, bool removeDashboardReferences, CancellationToken cancellationToken);
    Task<ResourceSnapshot<InstalledPackResource>> AttachSourceAsync(string publisher, string name, byte[] archive, string fileName, string etag, CancellationToken cancellationToken);
    Task<ResourceSnapshot<PackProjectResource>> ForkAsync(string publisher, string name, ForkPackCommand command, CancellationToken cancellationToken);
    Task<IReadOnlyList<PackCompositionCatalogItem>> GetCompositionResourcesAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack composition.");
    Task<PackCompositionPreview> PreviewCompositionAsync(PreviewPackCompositionCommand command, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack composition.");
    Task<ResourceSnapshot<PackProjectResource>> CreateProjectFromWorkspaceAsync(CreatePackProjectFromWorkspaceCommand command, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack composition.");
    Task<IReadOnlyList<PackProjectResource>> GetProjectsAsync(CancellationToken cancellationToken);
    Task<ResourceSnapshot<PackProjectResource>> GetProjectAsync(Guid projectId, CancellationToken cancellationToken);
    Task<ResourceSnapshot<PackProjectResource>> GetProjectAtAddressAsync(ScopedResourceAddress address, CancellationToken token) =>
        throw new NotSupportedException("This client does not support exact Pack Project reads.");
    Task<ResourceSnapshot<PackProjectResource>> UpdateProjectAsync(Guid projectId, UpdatePackProjectCommand command, string etag, CancellationToken cancellationToken);
    Task<IReadOnlyList<PackProjectSourceDocument>> GetProjectResourcesAsync(Guid projectId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack Project source editing.");
    Task<ResourceSnapshot<PackProjectResource>> UpdateProjectResourceAsync(Guid projectId, UpdatePackProjectSourceCommand command, string etag, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support Pack Project source editing.");
    Task<PackProjectBuildResource> BuildAsync(Guid projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PackProjectBuildResource>> GetBuildsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<PackAvailableVersion> GetBuildProfilesAsync(ResourceScopeRef owner, Guid project, Guid build, PackArchivePin archive,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<PackAvailableVersionPage> ListRetainedVersionsAsync(PackIdentity? identity, ResourceScopeRef? workspace,
        PackAvailableVersionCursor? cursor, CancellationToken cancellationToken, string? version = null) => throw new NotSupportedException();
    async Task<PackAvailableVersion?> GetRetainedVersionAsync(PackArchivePin archive, ResourceScopeRef? workspace, CancellationToken cancellationToken) =>
        (await ListRetainedVersionsAsync(archive.Identity, workspace, null, cancellationToken, archive.Version)).Items.SingleOrDefault(item => item.Archive == archive);
    Task<PackInstallationPreview> PreviewBuildAsync(Guid projectId, Guid buildId, CancellationToken cancellationToken);
    Task<ResourceSnapshot<InstalledPackResource>> InstallBuildAsync(Guid projectId, Guid buildId, bool replaceExisting, IReadOnlyList<PackBindingSelection> bindings, CancellationToken cancellationToken);
}

public sealed class PacksApiClient(HttpClient httpClient) : IPacksClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<PackAvailableVersion> GetBuildProfilesAsync(ResourceScopeRef owner, Guid project, Guid build, PackArchivePin archive,
        CancellationToken cancellationToken) => ApiResponse.ReadAsync<PackAvailableVersion>(httpClient,
            $"{ProjectPath(project)}/builds/{build:D}/profiles?scopeRef={Uri.EscapeDataString(owner.Value)}&publisher={Uri.EscapeDataString(archive.Identity.Publisher)}"
            + $"&name={Uri.EscapeDataString(archive.Identity.Name)}&version={Uri.EscapeDataString(archive.Version)}&archiveDigest={Uri.EscapeDataString(archive.ArchiveDigest)}",
            owner, cancellationToken);

    public Task<PackAvailableVersionPage> ListRetainedVersionsAsync(PackIdentity? identity, ResourceScopeRef? workspace,
        PackAvailableVersionCursor? cursor, CancellationToken cancellationToken, string? version = null)
    {
        var path = "api/pack-imports/catalogue?limit=20";
        if (identity is { } pack)
            path += $"&publisher={Uri.EscapeDataString(pack.Publisher)}&name={Uri.EscapeDataString(pack.Name)}";
        if (version is not null) path += $"&version={Uri.EscapeDataString(version)}";
        if (cursor is not null)
            path += FormattableString.Invariant($"&packOffset={cursor.PackOffset}&versionOffset={cursor.VersionOffset}");
        return ReadRetainedVersionsAsync(path, workspace, cancellationToken);
    }

    public async Task<PackAvailableVersion?> GetRetainedVersionAsync(PackArchivePin archive, ResourceScopeRef? workspace, CancellationToken cancellationToken)
    {
        var path = $"api/pack-imports/catalogue?publisher={Uri.EscapeDataString(archive.Identity.Publisher)}&name={Uri.EscapeDataString(archive.Identity.Name)}"
            + $"&version={Uri.EscapeDataString(archive.Version)}&archiveDigest={Uri.EscapeDataString(archive.ArchiveDigest)}";
        return (await ReadRetainedVersionsAsync(path, workspace, cancellationToken)).Items.SingleOrDefault(item => item.Archive == archive);
    }

    private Task<PackAvailableVersionPage> ReadRetainedVersionsAsync(string path, ResourceScopeRef? workspace, CancellationToken cancellationToken) =>
        workspace is { } owner
            ? ApiResponse.ReadAsync<PackAvailableVersionPage>(httpClient, $"{path}&scopeRef={Uri.EscapeDataString(owner.Value)}", owner, cancellationToken)
            : ApiResponse.ReadAsync<PackAvailableVersionPage>(httpClient, path, cancellationToken);

    public Task<PackDeploymentInventoryPage> ListDeploymentInventoryAsync(ResourceScopeRef workspace, int limit,
        PackDeploymentInventoryCursor? cursor, CancellationToken cancellationToken)
    {
        var path = FormattableString.Invariant($"api/pack-deployments?scopeRef={Uri.EscapeDataString(workspace.Value)}&limit={limit}");
        if (cursor is not null)
            path += FormattableString.Invariant($"&installationOffset={cursor.InstallationOffset}&profileOffset={cursor.ProfileOffset}");
        return ApiResponse.ReadAsync<PackDeploymentInventoryPage>(httpClient, path, workspace, cancellationToken);
    }

    public Task<PackDeploymentInventoryDetails> GetDeploymentInventoryAsync(ResourceScopeRef workspace, PackIdentity identity,
        Guid deploymentUid, CancellationToken cancellationToken) => ApiResponse.ReadAsync<PackDeploymentInventoryDetails>(httpClient,
            $"api/pack-deployments/{Uri.EscapeDataString(identity.Publisher)}/{Uri.EscapeDataString(identity.Name)}/profiles/{deploymentUid:D}?scopeRef={Uri.EscapeDataString(workspace.Value)}",
            workspace, cancellationToken);

    public async Task<IReadOnlyList<InstalledPackResource>> GetPacksAsync(CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<InstalledPackResource[]>(httpClient, "api/packs", cancellationToken);

    public async Task<ResourceSnapshot<InstalledPackResource>> GetPackAsync(string publisher, string name, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(Path(publisher, name), cancellationToken);
        return await ReadInstalledAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<InstalledPackResource>> GetPackAtScopeAsync(ResourceScopeRef scopeRef, string publisher, string name, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"{Path(publisher, name)}?scopeRef={Uri.EscapeDataString(scopeRef.Value)}", cancellationToken);
        return await ReadInstalledAsync(response, cancellationToken);
    }

    public Task<ResourceSnapshot<InstalledPackResource>> GetPackAtAddressAsync(ScopedResourceAddress address, CancellationToken token)
    {
        if (address.Kind != PackKinds.InstalledPack || address.ScopeRef == default || !address.Namespace.IsDefault || !PackIdentity.TryParseResourceName(address.Name, out var identity))
            throw new HttpRequestException("The exact Pack address is unavailable.", null, System.Net.HttpStatusCode.NotFound);
        return GetPackAtScopeAsync(address.ScopeRef, identity.Publisher, identity.Name, token);
    }

    public async Task<IReadOnlyList<PackProjectSourceDocument>> GetPackResourcesAsync(string publisher, string name, CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<PackProjectSourceDocument[]>(httpClient, $"{Path(publisher, name)}/resources/source", cancellationToken);

    public async Task<PackImportPreview> PreviewImportAsync(byte[] archive, string fileName, CancellationToken cancellationToken)
    {
        using var response = await SendArchiveAsync("api/pack-imports/preview", archive, fileName, cancellationToken);
        return await ReadImportAsync<PackImportPreview>(response, cancellationToken);
    }

    public async Task<PackImportResult> ImportAsync(byte[] archive, string fileName, string archiveDigest, CancellationToken cancellationToken)
    {
        using var response = await SendArchiveAsync("api/pack-imports", archive, fileName, cancellationToken, archiveDigest);
        return await ReadImportAsync<PackImportResult>(response, cancellationToken);
    }

    public async Task<PackImportPreview> PreviewSourceImportAsync(SourcePackSelection selection, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("api/pack-imports/source/preview", selection, cancellationToken);
        return await ReadImportAsync<PackImportPreview>(response, cancellationToken);
    }

    public async Task<PackImportResult> ImportSourceAsync(PackImportProof proof, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("api/pack-imports/source", proof, cancellationToken);
        return await ReadImportAsync<PackImportResult>(response, cancellationToken);
    }

    public async Task<PackInstallationPreview> PreviewAsync(byte[] archive, string fileName, CancellationToken cancellationToken)
    {
        using var response = await SendArchiveAsync("api/packs/preview", archive, fileName, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<PackInstallationPreview>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty Pack preview.", Guid.NewGuid().ToString("N"));
    }

    public async Task<ResourceSnapshot<InstalledPackResource>> InstallAsync(byte[] archive, string fileName, bool replaceExisting, bool removeDashboardReferences, IReadOnlyList<PackBindingSelection> bindings, CancellationToken cancellationToken)
    {
        using var response = await SendInstallationAsync(archive, fileName, replaceExisting, removeDashboardReferences, bindings, cancellationToken);
        return await ReadInstalledAsync(response, cancellationToken);
    }

    public async Task UninstallAsync(string publisher, string name, string etag, bool removeDashboardReferences, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Delete, $"{Path(publisher, name)}?removeDashboardReferences={removeDashboardReferences.ToString().ToLowerInvariant()}");
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<InstalledPackResource>> AttachSourceAsync(string publisher, string name, byte[] archive, string fileName, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{Path(publisher, name)}/source");
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        message.Headers.Add("X-Pack-File-Name", fileName);
        message.Content = new ByteArrayContent(archive);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadInstalledAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<PackProjectResource>> ForkAsync(string publisher, string name, ForkPackCommand command, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"{Path(publisher, name)}/fork", command, cancellationToken);
        return await ReadResourceAsync<PackProjectResource>(response, "Pack Project", cancellationToken);
    }

    public async Task<IReadOnlyList<PackCompositionCatalogItem>> GetCompositionResourcesAsync(CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<PackCompositionCatalogItem[]>(httpClient, "api/pack-projects/composer/resources", cancellationToken);

    public async Task<PackCompositionPreview> PreviewCompositionAsync(PreviewPackCompositionCommand command, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("api/pack-projects/composer/preview", command, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<PackCompositionPreview>(cancellationToken)
            ?? throw Empty("Pack composition preview");
    }

    public async Task<ResourceSnapshot<PackProjectResource>> CreateProjectFromWorkspaceAsync(CreatePackProjectFromWorkspaceCommand command, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("api/pack-projects", command, cancellationToken);
        return await ReadResourceAsync<PackProjectResource>(response, "Pack Project", cancellationToken);
    }

    public async Task<IReadOnlyList<PackProjectResource>> GetProjectsAsync(CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<PackProjectResource[]>(httpClient, "api/pack-projects", cancellationToken);

    public async Task<ResourceSnapshot<PackProjectResource>> GetProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(ProjectPath(projectId), cancellationToken);
        return await ReadResourceAsync<PackProjectResource>(response, "Pack Project", cancellationToken);
    }

    public async Task<ResourceSnapshot<PackProjectResource>> GetProjectAtAddressAsync(ScopedResourceAddress address, CancellationToken token)
    {
        if (address.Kind != PackAuthoringKinds.PackProject || address.ScopeRef == default || address.ScopeRef.Kind != ResourceScopeKind.Workspace || !address.Namespace.IsDefault
            || !Guid.TryParseExact(address.Name, "N", out var id) || id == Guid.Empty)
            throw new HttpRequestException("The exact Pack Project address is unavailable.", null, System.Net.HttpStatusCode.NotFound);
        using var response = await httpClient.GetAsync($"api/pack-projects/resources/{Uri.EscapeDataString(address.Name)}?scopeRef={Uri.EscapeDataString(address.ScopeRef.Value)}&namespace={Uri.EscapeDataString(address.Namespace.Value)}", token);
        return await ReadResourceAsync<PackProjectResource>(response, "Pack Project", token);
    }

    public async Task<ResourceSnapshot<PackProjectResource>> UpdateProjectAsync(Guid projectId, UpdatePackProjectCommand command, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Put, ProjectPath(projectId));
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        message.Content = JsonContent.Create(command);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadResourceAsync<PackProjectResource>(response, "Pack Project", cancellationToken);
    }

    public async Task<IReadOnlyList<PackProjectSourceDocument>> GetProjectResourcesAsync(Guid projectId, CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<PackProjectSourceDocument[]>(httpClient, $"{ProjectPath(projectId)}/resources", cancellationToken);

    public async Task<ResourceSnapshot<PackProjectResource>> UpdateProjectResourceAsync(Guid projectId, UpdatePackProjectSourceCommand command, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Put, $"{ProjectPath(projectId)}/resources");
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        message.Content = JsonContent.Create(command);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadResourceAsync<PackProjectResource>(response, "Pack Project", cancellationToken);
    }

    public async Task<PackProjectBuildResource> BuildAsync(Guid projectId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"{ProjectPath(projectId)}/builds", null, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<PackProjectBuildResource>(cancellationToken)
            ?? throw Empty("Pack build");
    }

    public async Task<IReadOnlyList<PackProjectBuildResource>> GetBuildsAsync(Guid projectId, CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<PackProjectBuildResource[]>(httpClient, $"{ProjectPath(projectId)}/builds", cancellationToken);

    public async Task<PackInstallationPreview> PreviewBuildAsync(Guid projectId, Guid buildId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(BuildActionPath(projectId, buildId, "preview", false), null, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<PackInstallationPreview>(cancellationToken)
            ?? throw Empty("Pack build preview");
    }

    public async Task<ResourceSnapshot<InstalledPackResource>> InstallBuildAsync(Guid projectId, Guid buildId, bool replaceExisting, IReadOnlyList<PackBindingSelection> bindings, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            BuildActionPath(projectId, buildId, "install", replaceExisting),
            new PackBuildInstallRequest(replaceExisting, bindings),
            cancellationToken);
        return await ReadInstalledAsync(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendArchiveAsync(string path, byte[] archive, string fileName, CancellationToken cancellationToken,
        string? importDigest = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path);
        message.Headers.Add("X-Pack-File-Name", fileName);
        if (importDigest is not null) message.Headers.Add("X-Pack-Archive-Digest", importDigest);
        message.Content = new ByteArrayContent(archive);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        return await httpClient.SendAsync(message, cancellationToken);
    }

    private static async Task<T> ReadImportAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken) ?? throw Empty("Pack import response");
    }

    private async Task<HttpResponseMessage> SendInstallationAsync(
        byte[] archive,
        string fileName,
        bool replaceExisting,
        bool removeDashboardReferences,
        IReadOnlyList<PackBindingSelection> bindings,
        CancellationToken cancellationToken)
    {
        using var content = new MultipartFormDataContent();
        var archiveContent = new ByteArrayContent(archive);
        archiveContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(archiveContent, "archive", fileName);
        content.Add(new StringContent(JsonSerializer.Serialize(bindings, JsonOptions), Encoding.UTF8, "application/json"), "bindings");
        return await httpClient.PostAsync($"api/packs?replaceExisting={replaceExisting.ToString().ToLowerInvariant()}&removeDashboardReferences={removeDashboardReferences.ToString().ToLowerInvariant()}", content, cancellationToken);
    }

    private static async Task<ResourceSnapshot<InstalledPackResource>> ReadInstalledAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        => await ReadResourceAsync<InstalledPackResource>(response, "installed Pack", cancellationToken);

    private static async Task<ResourceSnapshot<T>> ReadResourceAsync<T>(HttpResponseMessage response, string resourceName, CancellationToken cancellationToken)
    {
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<T>(cancellationToken)
            ?? throw Empty(resourceName);
        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(etag))
            throw new AgentstrationApiException($"Agentstration API did not return the {resourceName} ETag.", Guid.NewGuid().ToString("N"));
        return new(value, etag);
    }

    private static string Path(string publisher, string name) =>
        $"api/packs/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(name)}";

    private static string ProjectPath(Guid projectId) => $"api/pack-projects/{projectId:D}";
    private static string BuildActionPath(Guid projectId, Guid buildId, string action, bool replaceExisting) =>
        $"{ProjectPath(projectId)}/builds/{buildId:D}/{action}?replaceExisting={replaceExisting.ToString().ToLowerInvariant()}";
    private static AgentstrationApiException Empty(string resourceName) =>
        new($"Agentstration API returned an empty {resourceName}.", Guid.NewGuid().ToString("N"));
}
