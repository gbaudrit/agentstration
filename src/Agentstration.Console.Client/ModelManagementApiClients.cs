using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Models;
using Agentstration.Models.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;

namespace Agentstration.Web.Console;

internal sealed record PutAepEnrollmentSettingsRequest(
    bool PairingCodeEnabled,
    bool SharedKeyFileEnabled,
    string? ETag);
internal sealed record AssignAepEnrollmentRequest(ResourceScopeRef ScopeRef);

public interface IModelProvidersClient
{
    Task<IReadOnlyList<ModelProviderResponse>> GetModelProvidersAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ModelProviderResponse>> GetModelProvidersAsync(ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        GetModelProvidersAsync(cancellationToken);
    Task<ResourceSnapshot<ModelProviderResource>> GetModelProviderAsync(string providerName, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ModelProviderResource>> GetModelProviderAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) => GetModelProviderAsync(providerName, cancellationToken);
    Task<ResourceSnapshot<ModelProviderResource>> GetModelProviderAsync(ResourceNamespace ns, string name, ResourceScopeRef owner, CancellationToken token) =>
        throw new NotSupportedException("This client does not support exact scoped Model Provider reads.");
    Task<ResourceSnapshot<ModelProviderResource>> CreateModelProviderAsync(CreateModelProviderRequest request, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ModelProviderResource>> UpdateModelProviderAsync(string providerName, PutModelProviderRequest request, string etag, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ModelProviderResource>> UpdateModelProviderAsync(ResourceNamespace @namespace, string providerName, PutModelProviderRequest request, string etag, CancellationToken cancellationToken) => UpdateModelProviderAsync(providerName, request, etag, cancellationToken);
    Task DeleteModelProviderAsync(string providerName, string etag, CancellationToken cancellationToken);
    Task DeleteModelProviderAsync(ResourceNamespace @namespace, string providerName, string etag, CancellationToken cancellationToken) => DeleteModelProviderAsync(providerName, etag, cancellationToken);
    Task<ModelProviderUsagesResponse> GetModelProviderUsagesAsync(string providerName, CancellationToken cancellationToken);
    Task<ModelProviderUsagesResponse> GetModelProviderUsagesAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) => GetModelProviderUsagesAsync(providerName, cancellationToken);
    Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(string providerName, CancellationToken cancellationToken);
    Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) => GetProviderModelsAsync(providerName, cancellationToken);
    Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(ResourceNamespace @namespace, string providerName, ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        GetProviderModelsAsync(@namespace, providerName, cancellationToken);
    Task<ModelProviderStatusResponse> RefreshProviderModelsAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) =>
        Task.FromException<ModelProviderStatusResponse>(new NotSupportedException("This client does not support model discovery refresh."));
    Task<ModelProviderStatusResponse> GetProviderStatusAsync(string providerName, CancellationToken cancellationToken);
    Task<ModelProviderStatusResponse> GetProviderStatusAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) => GetProviderStatusAsync(providerName, cancellationToken);
    Task<ModelProviderStatusResponse> TestProviderAsync(string providerName, CancellationToken cancellationToken);
    Task<ModelProviderStatusResponse> TestProviderAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) => TestProviderAsync(providerName, cancellationToken);
}

public interface IModelsClient
{
    Task<ResourceSnapshot<ModelResource>> GetModelAsync(ResourceNamespace ns, string name, ResourceScopeRef owner, CancellationToken token) =>
        throw new NotSupportedException("This client does not support exact Model reads.");
    Task<ResourceSnapshot<ModelResource>> GetModelAsync(ResourceNamespace @namespace, string modelName, CancellationToken cancellationToken);
}

public interface IExtensionsClient
{
    Task<IReadOnlyList<AepObservedOptionSetVersion>> ObserveOptionVersionsAsync(ScopedResourceAddress registration,
        string extensionId, Guid instanceId, CancellationToken token) =>
        throw new NotSupportedException();

    Task<ExtensionConfigurationView> GetConfigurationAsync(ResourceNamespace ns, string name, CancellationToken token) =>
        Task.FromResult(new ExtensionConfigurationView(false, null, null, null, false, new Dictionary<string, System.Text.Json.JsonElement>()));
    Task<ExtensionConfigurationView> PutConfigurationAsync(ResourceNamespace ns, string name, PutExtensionConfigurationRequest body, string? etag, CancellationToken token) =>
        throw new NotSupportedException();
    Task<ExtensionConfigurationView> ApplyConfigurationAsync(ResourceNamespace ns, string name, string etag, CancellationToken token) =>
        throw new NotSupportedException();

    Task<IReadOnlyList<ExtensionResponse>> GetExtensionsAsync(CancellationToken cancellationToken);
    async Task<IReadOnlyList<ExtensionInventoryItemResponse>> GetExtensionInventoryAsync(CancellationToken cancellationToken) =>
        (await GetExtensionsAsync(cancellationToken)).Select(value => new ExtensionInventoryItemResponse(
            $"registration:{value.RegistrationNamespace}/{value.RegistrationName}",
            value.RegistrationName,
            value.RegistrationNamespace,
            value.RegistrationScopeRef,
            null,
            value.Extension?.Name ?? value.RegistrationName,
            value.Extension?.Id ?? value.RegistrationName,
            value.Extension?.Version,
            value.Endpoint,
            value.DiscoverySource,
            value.RegistrationEnabled,
            value.Status,
            null,
            null,
            value,
            [new ExtensionInventoryConnectionResponse(
                value.RegistrationName,
                value.RegistrationNamespace,
                value.RegistrationScopeRef,
                value.Extension?.Name ?? value.RegistrationName,
                value.Endpoint,
                value.DiscoverySource,
                value.RegistrationEnabled,
                value.EnrollmentMode,
                value.Status)])).ToArray();
    Task<ExtensionInventoryItemResponse?> GetRegistrationInventoryAsync(ResourceScopeRef? owner, ResourceNamespace resourceNamespace,
        string name, CancellationToken cancellationToken) => Task.FromResult<ExtensionInventoryItemResponse?>(null);
    Task<ExtensionInventoryItemResponse?> GetEnrollmentInventoryAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Task.FromResult<ExtensionInventoryItemResponse?>(null);
    Task<IReadOnlyList<ExtensionRegistrationResource>> GetRegistrationsAsync(CancellationToken cancellationToken);
    Task<ResourceSnapshot<ExtensionRegistrationResource>> GetRegistrationAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ExtensionRegistrationResource>> GetRegistrationAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Exact-scope Extension Registration reads are not implemented by this client.");
    Task<ResourceSnapshot<ExtensionRegistrationResource>> CreateRegistrationAsync(CreateExtensionRegistrationRequest request, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ExtensionRegistrationResource>> UpdateRegistrationAsync(ResourceNamespace @namespace, string name, PutExtensionRegistrationRequest request, string etag, CancellationToken cancellationToken);
    Task DeleteRegistrationAsync(ResourceNamespace @namespace, string name, string etag, CancellationToken cancellationToken);
    Task<AepEnrollmentSettingsSnapshot> GetEnrollmentSettingsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AepEnrollmentSettingsSnapshot(true, true, true, true, null));

    Task<AepEnrollmentSettingsSnapshot> UpdateEnrollmentSettingsAsync(
        bool pairingCodeEnabled,
        bool sharedKeyFileEnabled,
        string? etag,
        CancellationToken cancellationToken) =>
        Task.FromException<AepEnrollmentSettingsSnapshot>(new NotSupportedException("Enrollment settings are not supported by this client."));

    Task<ResourceSnapshot<AepEnrollmentRequestResource>> GetEnrollmentAtAddressAsync(ScopedResourceAddress address, CancellationToken token) =>
        throw new NotSupportedException("This client does not support exact enrollment summaries.");
    Task<IReadOnlyList<AepEnrollmentRequestResource>> GetEnrollmentsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AepEnrollmentRequestResource>>([]);

    Task AssignEnrollmentAsync(Guid requestId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Enrollment administration is not supported by this client."));

    Task AssignEnrollmentOnlyAsync(Guid requestId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Enrollment-only administration is not supported by this client."));

    Task<AepProvisionalEnrollmentSession> StageEnrollmentCatalogueAsync(Guid requestId, ResourceScopeRef scopeRef,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    Task<AepPairingCodeResult> RotateEnrollmentCodeAsync(Guid requestId, CancellationToken cancellationToken) =>
        Task.FromException<AepPairingCodeResult>(new NotSupportedException("Enrollment administration is not supported by this client."));

    Task RejectEnrollmentAsync(Guid requestId, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Enrollment administration is not supported by this client."));

    Task CancelEnrollmentAsync(Guid requestId, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Enrollment administration is not supported by this client."));

    Task RotateEnrollmentCredentialAsync(Guid requestId, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Enrollment credential lifecycle is not supported by this client."));

    Task RevokeEnrollmentCredentialAsync(Guid requestId, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Enrollment credential lifecycle is not supported by this client."));

    Task UnenrollExtensionAsync(Guid requestId, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Extension unenrollment is not supported by this client."));
}

public sealed class ExtensionsApiClient(HttpClient httpClient) : IExtensionsClient
{
    public async Task<IReadOnlyList<AepObservedOptionSetVersion>> ObserveOptionVersionsAsync(ScopedResourceAddress registration,
        string extensionId, Guid instanceId, CancellationToken token)
    {
        var path = $"api/aep/enrollments/{instanceId:D}/option-versions?extensionId={Uri.EscapeDataString(extensionId)}"
            + $"&scopeRef={Uri.EscapeDataString(registration.ScopeRef.Value)}&resourceNamespace={Uri.EscapeDataString(registration.Namespace.Value)}"
            + $"&registrationName={Uri.EscapeDataString(registration.Name)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation(ConsoleContextHeaders.Name, registration.ScopeRef.Value);
        using var response = await httpClient.SendAsync(request, token);
        await ApiResponse.EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<AepObservedOptionSetVersion[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("The option versions response is empty.");
    }

    public Task<ExtensionConfigurationView> GetConfigurationAsync(ResourceNamespace ns, string name, CancellationToken token) =>
        ApiResponse.ReadAsync<ExtensionConfigurationView>(httpClient, $"api/extensionregistrations/{Uri.EscapeDataString(name)}/configuration?resourceNamespace={Uri.EscapeDataString(ns.Value)}", token);
    public Task<ExtensionConfigurationView> PutConfigurationAsync(ResourceNamespace ns, string name, PutExtensionConfigurationRequest body, string? etag, CancellationToken token) =>
        ConfigurationCommandAsync(HttpMethod.Put, ns, name, body, etag, false, token);
    public Task<ExtensionConfigurationView> ApplyConfigurationAsync(ResourceNamespace ns, string name, string etag, CancellationToken token) =>
        ConfigurationCommandAsync(HttpMethod.Post, ns, name, null, etag, true, token);
    private async Task<ExtensionConfigurationView> ConfigurationCommandAsync(HttpMethod method, ResourceNamespace ns, string name,
        PutExtensionConfigurationRequest? body, string? etag, bool apply, CancellationToken token)
    {
        var path = $"api/extensionregistrations/{Uri.EscapeDataString(name)}/configuration{(apply ? "/apply" : "")}?resourceNamespace={Uri.EscapeDataString(ns.Value)}";
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (etag is not null) request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(request, token);
        await ApiResponse.EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<ExtensionConfigurationView>(cancellationToken: token)
            ?? throw new InvalidOperationException("The configuration response is empty.");
    }

    public Task<ResourceSnapshot<ExtensionRegistrationResource>> GetRegistrationAsync(ResourceScopeRef scopeRef,
        ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        ReadRegistrationAsync(HttpMethod.Get,
            $"api/extensionregistrations/{Uri.EscapeDataString(name)}?resourceNamespace={Uri.EscapeDataString(@namespace.Value)}&scopeRef={Uri.EscapeDataString(scopeRef.Value)}", null, null, cancellationToken);
    public async Task<IReadOnlyList<ExtensionResponse>> GetExtensionsAsync(CancellationToken cancellationToken) =>
        (await ApiResponse.ReadAsync<ValueResponse<ExtensionResponse>>(httpClient, "api/extensions", cancellationToken)).Value;

    public async Task<IReadOnlyList<ExtensionInventoryItemResponse>> GetExtensionInventoryAsync(CancellationToken cancellationToken) =>
        (await ApiResponse.ReadAsync<ValueResponse<ExtensionInventoryItemResponse>>(httpClient, "api/extensions/inventory", cancellationToken)).Value;

    public async Task<ExtensionInventoryItemResponse?> GetRegistrationInventoryAsync(ResourceScopeRef? owner,
        ResourceNamespace resourceNamespace, string name, CancellationToken cancellationToken)
    {
        var path = $"api/extensions/inventory/registrations/{Uri.EscapeDataString(name)}?resourceNamespace={Uri.EscapeDataString(resourceNamespace.Value)}";
        if (owner is { } scope) path += $"&scopeRef={Uri.EscapeDataString(scope.Value)}";
        return await ApiResponse.ReadAsync<ExtensionInventoryItemResponse>(httpClient, path, cancellationToken);
    }

    public async Task<ExtensionInventoryItemResponse?> GetEnrollmentInventoryAsync(Guid instanceId, CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<ExtensionInventoryItemResponse>(httpClient,
            $"api/extensions/inventory/enrollments/{instanceId:D}", cancellationToken);

    public async Task<IReadOnlyList<ExtensionRegistrationResource>> GetRegistrationsAsync(CancellationToken cancellationToken) =>
        (await ApiResponse.ReadAsync<ValueResponse<ExtensionRegistrationResource>>(httpClient, "api/extensionregistrations", cancellationToken)).Value;

    public Task<ResourceSnapshot<ExtensionRegistrationResource>> GetRegistrationAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        ReadRegistrationAsync(HttpMethod.Get, RegistrationPath(@namespace, name), null, null, cancellationToken);

    public Task<ResourceSnapshot<ExtensionRegistrationResource>> CreateRegistrationAsync(CreateExtensionRegistrationRequest request, CancellationToken cancellationToken) =>
        ReadRegistrationAsync(HttpMethod.Post, "api/extensionregistrations", JsonContent.Create(request), null, cancellationToken);

    public Task<ResourceSnapshot<ExtensionRegistrationResource>> UpdateRegistrationAsync(ResourceNamespace @namespace, string name, PutExtensionRegistrationRequest request, string etag, CancellationToken cancellationToken) =>
        ReadRegistrationAsync(HttpMethod.Put, RegistrationPath(@namespace, name), JsonContent.Create(request), etag, cancellationToken);

    public async Task DeleteRegistrationAsync(ResourceNamespace @namespace, string name, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Delete, RegistrationPath(@namespace, name));
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<AepEnrollmentRequestResource>> GetEnrollmentAtAddressAsync(ScopedResourceAddress address, CancellationToken token)
    {
        if (address.Kind != ExtensionKinds.AepEnrollmentRequest || address.ScopeRef != ResourceScopeRef.Instance || !address.Namespace.IsDefault
            || !Guid.TryParseExact(address.Name, "N", out var id) || id == Guid.Empty)
            throw new HttpRequestException("The exact enrollment address is unavailable.", null, System.Net.HttpStatusCode.NotFound);
        using var response = await httpClient.GetAsync($"api/aep/enrollments/{id:D}/summary?scopeRef={Uri.EscapeDataString(address.ScopeRef.Value)}&namespace={Uri.EscapeDataString(address.Namespace.Value)}", token);
        await ApiResponse.EnsureSuccessAsync(response, token);
        var value = await response.Content.ReadFromJsonAsync<AepEnrollmentRequestResource>(token)
            ?? throw new AgentstrationApiException("The enrollment snapshot is empty.", Guid.NewGuid().ToString("N"));
        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(etag)) throw new AgentstrationApiException("The enrollment ETag is missing.", Guid.NewGuid().ToString("N"));
        return new(value, etag);
    }

    public async Task<IReadOnlyList<AepEnrollmentRequestResource>> GetEnrollmentsAsync(CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<AepEnrollmentRequestResource[]>(httpClient, "api/aep/enrollments", cancellationToken);

    public Task AssignEnrollmentAsync(Guid requestId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        AssignEnrollmentActionAsync(requestId, scopeRef, "assign", cancellationToken);

    public Task AssignEnrollmentOnlyAsync(Guid requestId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        AssignEnrollmentActionAsync(requestId, scopeRef, "assign-enrollment-only", cancellationToken);

    public async Task<AepProvisionalEnrollmentSession> StageEnrollmentCatalogueAsync(Guid requestId, ResourceScopeRef scopeRef,
        CancellationToken cancellationToken)
    {
        using var request = EnrollmentAssignment(requestId, scopeRef, "stage-catalogue");
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AepProvisionalEnrollmentSession>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty enrollment stage.", Guid.NewGuid().ToString("N"));
    }

    private async Task AssignEnrollmentActionAsync(Guid requestId, ResourceScopeRef scopeRef, string action, CancellationToken cancellationToken)
    {
        using var request = EnrollmentAssignment(requestId, scopeRef, action);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    private static HttpRequestMessage EnrollmentAssignment(Guid requestId, ResourceScopeRef scopeRef, string action)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"api/aep/enrollments/{requestId:D}/{action}")
        {
            Content = JsonContent.Create(new AssignAepEnrollmentRequest(scopeRef))
        };
        request.Headers.TryAddWithoutValidation(ConsoleContextHeaders.Name, scopeRef.Value);
        return request;
    }

    public Task<AepEnrollmentSettingsSnapshot> GetEnrollmentSettingsAsync(CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<AepEnrollmentSettingsSnapshot>(httpClient, "api/aep/enrollments/settings", cancellationToken);

    public async Task<AepEnrollmentSettingsSnapshot> UpdateEnrollmentSettingsAsync(
        bool pairingCodeEnabled,
        bool sharedKeyFileEnabled,
        string? etag,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync(
            "api/aep/enrollments/settings",
            new PutAepEnrollmentSettingsRequest(pairingCodeEnabled, sharedKeyFileEnabled, etag),
            cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AepEnrollmentSettingsSnapshot>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned empty enrollment settings.", Guid.NewGuid().ToString("N"));
    }

    public async Task<AepPairingCodeResult> RotateEnrollmentCodeAsync(Guid requestId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"api/aep/enrollments/{requestId:D}/rotate", null, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AepPairingCodeResult>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty pairing code.", Guid.NewGuid().ToString("N"));
    }

    public Task RejectEnrollmentAsync(Guid requestId, CancellationToken cancellationToken) =>
        EnrollmentActionAsync(requestId, "reject", cancellationToken);

    public Task CancelEnrollmentAsync(Guid requestId, CancellationToken cancellationToken) =>
        EnrollmentActionAsync(requestId, "cancel", cancellationToken);

    public Task RotateEnrollmentCredentialAsync(Guid requestId, CancellationToken cancellationToken) =>
        EnrollmentActionAsync(requestId, "rotate-credential", cancellationToken);

    public Task RevokeEnrollmentCredentialAsync(Guid requestId, CancellationToken cancellationToken) =>
        EnrollmentActionAsync(requestId, "revoke", cancellationToken);

    public Task UnenrollExtensionAsync(Guid requestId, CancellationToken cancellationToken) =>
        EnrollmentActionAsync(requestId, "unenroll", cancellationToken);

    private async Task EnrollmentActionAsync(Guid requestId, string action, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"api/aep/enrollments/{requestId:D}/{action}", null, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<ResourceSnapshot<ExtensionRegistrationResource>> ReadRegistrationAsync(HttpMethod method, string path, HttpContent? content, string? etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(method, path) { Content = content };
        if (!string.IsNullOrWhiteSpace(etag)) message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<ExtensionRegistrationResource>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty extension registration.", Guid.NewGuid().ToString("N"));
        var responseEtag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(responseEtag)) throw new AgentstrationApiException("Agentstration API did not return the extension registration ETag.", Guid.NewGuid().ToString("N"));
        return new(value, responseEtag);
    }

    private static string RegistrationPath(ResourceNamespace @namespace, string name) =>
        $"api/extensionregistrations/{Uri.EscapeDataString(name)}?resourceNamespace={Uri.EscapeDataString(@namespace.Value)}";
}

public interface IModelProfilesClient
{
    Task<IReadOnlyList<ModelProfileSummaryResponse>> GetModelProfilesAsync(string? search, string? provider, string? status, CancellationToken cancellationToken);
    async Task<ModelProfileLookupPageResponse> LookupModelProfilesAsync(string? search, string? provider, string? ownerKind, string? cursor, CancellationToken cancellationToken)
    {
        var values = await GetModelProfilesAsync(search, provider, null, cancellationToken);
        var offset = int.TryParse(cursor, out var parsed) ? parsed : 0;
        var filtered = values.Where(value => (string.IsNullOrEmpty(ownerKind) || value.ScopeRef?.Kind.ToString() == ownerKind)
            && (string.IsNullOrWhiteSpace(provider) || value.Properties.Provider.Name.Contains(provider.Trim(), StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(search) || new[] { value.Name, value.Namespace, value.Properties.DisplayName, value.Properties.Provider.Name, value.Properties.Model.Name }
                .Any(text => text.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)))).ToArray();
        return new(filtered.Skip(offset).Take(20).ToArray(), offset + 20 < filtered.Length ? (offset + 20).ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }
    async Task<ModelProfileSummaryResponse?> FindModelProfileChoiceAsync(ResourceNamespace @namespace, string name, ResourceScopeRef? scope, CancellationToken cancellationToken)
    {
        var matches = (await GetModelProfilesAsync(name, null, null, cancellationToken)).Where(value => value.Name == name && value.Namespace == @namespace.Value && (scope is null || value.ScopeRef == scope)).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    async Task<ModelProfileUsagePageResponse> GetModelProfileUsagePageAsync(ResourceNamespace @namespace, string name, ResourceScopeRef? scope, ResourceScopeRef? context, string? search, string? cursor, CancellationToken cancellationToken)
    {
        var response = scope is { } exact && context is { } target ? await GetModelProfileUsagesAsync(@namespace, name, exact, target, cancellationToken)
            : scope is { } owner ? await GetModelProfileUsagesAsync(@namespace, name, owner, cancellationToken) : await GetModelProfileUsagesAsync(@namespace, name, cancellationToken);
        var filtered = response.Value.Where(value => string.IsNullOrEmpty(search) || new[] { value.DisplayName, value.Name, value.Namespace, value.ScopeDisplayName }.Any(text => text.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        var offset = int.TryParse(cursor, out var parsed) ? parsed : 0;
        return new(filtered.Skip(offset).Take(20).ToArray(), offset + 20 < filtered.Length ? (offset + 20).ToString(System.Globalization.CultureInfo.InvariantCulture) : null, filtered.Length);
    }

    Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(string profileName, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) => GetModelProfileAsync(profileName, cancellationToken);
    Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetModelProfileAsync(@namespace, profileName, cancellationToken);
    Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, ResourceScopeRef contextScope, CancellationToken cancellationToken) => GetModelProfileAsync(@namespace, profileName, scopeRef, cancellationToken);
    Task<ResourceSnapshot<ModelProfileResource>> CreateModelProfileAsync(CreateModelProfileRequest request, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ModelProfileResource>> UpdateModelProfileAsync(string profileName, PutModelProfileRequest request, string etag, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ModelProfileResource>> UpdateModelProfileAsync(ResourceNamespace @namespace, string profileName, PutModelProfileRequest request, string etag, CancellationToken cancellationToken) => UpdateModelProfileAsync(profileName, request, etag, cancellationToken);
    Task<ResourceSnapshot<ModelProfileResource>> UpdateModelProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, PutModelProfileRequest request, string etag, CancellationToken cancellationToken) => UpdateModelProfileAsync(@namespace, profileName, request, etag, cancellationToken);
    Task DeleteModelProfileAsync(string profileName, string etag, CancellationToken cancellationToken);
    Task DeleteModelProfileAsync(ResourceNamespace @namespace, string profileName, string etag, CancellationToken cancellationToken) => DeleteModelProfileAsync(profileName, etag, cancellationToken);
    Task DeleteModelProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, string etag, CancellationToken cancellationToken) => DeleteModelProfileAsync(@namespace, profileName, etag, cancellationToken);
    Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(string profileName, CancellationToken cancellationToken);
    Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) => GetModelProfileUsagesAsync(profileName, cancellationToken);
    Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetModelProfileUsagesAsync(@namespace, profileName, cancellationToken);
    Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, ResourceScopeRef contextScope, CancellationToken cancellationToken) => GetModelProfileUsagesAsync(@namespace, profileName, scopeRef, cancellationToken);
    Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(string profileName, CancellationToken cancellationToken);
    Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) => GetModelProfileResolutionAsync(profileName, cancellationToken);
    Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => GetModelProfileResolutionAsync(@namespace, profileName, cancellationToken);
    Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, ResourceScopeRef contextScope, CancellationToken cancellationToken) => GetModelProfileResolutionAsync(@namespace, profileName, scopeRef, cancellationToken);
    Task<ResourceSnapshot<ModelProfileOptionMigrationPreviewResponse>> PreviewOptionMigrationAsync(ResourceNamespace @namespace, string profileName, string targetVersion, CancellationToken cancellationToken);
    Task<ResourceSnapshot<ModelProfileResource>> ApplyOptionMigrationAsync(ResourceNamespace @namespace, string profileName, string targetVersion, string etag, CancellationToken cancellationToken);
}

public interface IAgentsModelClient
{
    Task<AgentModelResponse> GetAgentModelResolutionAsync(string agentName, CancellationToken cancellationToken);
    Task<AgentModelResponse> GetAgentModelResolutionAsync(ResourceNamespace @namespace, string agentName, CancellationToken cancellationToken) =>
        @namespace.IsDefault ? GetAgentModelResolutionAsync(agentName, cancellationToken) : throw new NotSupportedException("This client does not support namespaced Agents.");
    Task<AgentModelResponse> GetAgentModelResolutionAsync(ResourceNamespace @namespace, string agentName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support exact scoped Agent model resolution.");
}

public interface IRuntimeProfilesClient
{
    Task<IReadOnlyList<RuntimeProfileSummaryResponse>> GetRuntimeProfilesAsync(CancellationToken cancellationToken);
    Task<ResourceSnapshot<RuntimeProfileResource>> GetRuntimeProfileAsync(string profileName, CancellationToken cancellationToken);
    Task<ResourceSnapshot<RuntimeProfileResource>> GetRuntimeProfileAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) => GetRuntimeProfileAsync(profileName, cancellationToken);
    Task<ResourceSnapshot<RuntimeProfileResource>> GetRuntimeProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not support exact scoped Runtime Profile reads.");
    Task<ResourceSnapshot<RuntimeProfileResource>> CreateRuntimeProfileAsync(CreateRuntimeProfileRequest request, CancellationToken cancellationToken);
    Task<ResourceSnapshot<RuntimeProfileResource>> UpdateRuntimeProfileAsync(string profileName, PutRuntimeProfileRequest request, string etag, CancellationToken cancellationToken);
    Task<ResourceSnapshot<RuntimeProfileResource>> UpdateRuntimeProfileAsync(ResourceNamespace @namespace, string profileName, PutRuntimeProfileRequest request, string etag, CancellationToken cancellationToken) => UpdateRuntimeProfileAsync(profileName, request, etag, cancellationToken);
    Task DeleteRuntimeProfileAsync(string profileName, string etag, CancellationToken cancellationToken);
    Task DeleteRuntimeProfileAsync(ResourceNamespace @namespace, string profileName, string etag, CancellationToken cancellationToken) => DeleteRuntimeProfileAsync(profileName, etag, cancellationToken);
    Task<RuntimeProfileUsagesResponse> GetRuntimeProfileUsagesAsync(string profileName, CancellationToken cancellationToken);
    Task<RuntimeProfileUsagesResponse> GetRuntimeProfileUsagesAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) => GetRuntimeProfileUsagesAsync(profileName, cancellationToken);
}

public sealed class ModelProvidersApiClient(HttpClient httpClient) : IModelProvidersClient
{
    public async Task<IReadOnlyList<ModelProviderResponse>> GetModelProvidersAsync(CancellationToken cancellationToken) =>
        (await ApiResponse.ReadAsync<ValueResponse<ModelProviderResponse>>(httpClient, "api/modelproviders", cancellationToken)).Value;

    public Task<IReadOnlyList<ModelProviderResponse>> GetModelProvidersAsync(
        ResourceScopeRef contextScope,
        CancellationToken cancellationToken) =>
        ReadValuesAsync<ModelProviderResponse>("api/modelproviders", contextScope, cancellationToken);

    public Task<ResourceSnapshot<ModelProviderResource>> GetModelProviderAsync(string providerName, CancellationToken cancellationToken) =>
        GetModelProviderAsync(ResourceNamespace.Default, providerName, cancellationToken);

    public Task<ResourceSnapshot<ModelProviderResource>> GetModelProviderAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) =>
        ReadResourceAsync(HttpMethod.Get, Path(@namespace, providerName), null, null, cancellationToken);

    public Task<ResourceSnapshot<ModelProviderResource>> GetModelProviderAsync(ResourceNamespace ns, string name, ResourceScopeRef owner, CancellationToken token) =>
        ReadResourceAsync(HttpMethod.Get, Path(ns, name) + $"&scopeRef={Uri.EscapeDataString(owner.Value)}", null, null, token);

    public Task<ResourceSnapshot<ModelProviderResource>> CreateModelProviderAsync(CreateModelProviderRequest request, CancellationToken cancellationToken) =>
        ReadResourceAsync(HttpMethod.Post, "api/modelproviders", JsonContent.Create(request), null, cancellationToken);

    public Task<ResourceSnapshot<ModelProviderResource>> UpdateModelProviderAsync(string providerName, PutModelProviderRequest request, string etag, CancellationToken cancellationToken) =>
        UpdateModelProviderAsync(ResourceNamespace.Default, providerName, request, etag, cancellationToken);

    public Task<ResourceSnapshot<ModelProviderResource>> UpdateModelProviderAsync(ResourceNamespace @namespace, string providerName, PutModelProviderRequest request, string etag, CancellationToken cancellationToken) =>
        ReadResourceAsync(HttpMethod.Put, Path(@namespace, providerName), JsonContent.Create(request), etag, cancellationToken);

    public async Task DeleteModelProviderAsync(string providerName, string etag, CancellationToken cancellationToken)
        => await DeleteModelProviderAsync(ResourceNamespace.Default, providerName, etag, cancellationToken);

    public async Task DeleteModelProviderAsync(ResourceNamespace @namespace, string providerName, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Delete, Path(@namespace, providerName));
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public Task<ModelProviderUsagesResponse> GetModelProviderUsagesAsync(string providerName, CancellationToken cancellationToken) =>
        GetModelProviderUsagesAsync(ResourceNamespace.Default, providerName, cancellationToken);

    public Task<ModelProviderUsagesResponse> GetModelProviderUsagesAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelProviderUsagesResponse>(httpClient, ChildPath(@namespace, providerName, "usages"), cancellationToken);

    public async Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(string providerName, CancellationToken cancellationToken) =>
        await GetProviderModelsAsync(ResourceNamespace.Default, providerName, cancellationToken);

    public async Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) =>
        (await ApiResponse.ReadAsync<ValueResponse<AvailableModelResponse>>(httpClient, ChildPath(@namespace, providerName, "models"), cancellationToken)).Value;

    public Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(
        ResourceNamespace @namespace,
        string providerName,
        ResourceScopeRef contextScope,
        CancellationToken cancellationToken) =>
        ReadValuesAsync<AvailableModelResponse>(ChildPath(@namespace, providerName, "models"), contextScope, cancellationToken);

    public async Task<ModelProviderStatusResponse> RefreshProviderModelsAsync(
        ResourceNamespace @namespace,
        string providerName,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(ChildPath(@namespace, providerName, "models/refresh"), null, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<ModelProviderStatusResponse>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty model discovery result.", Guid.NewGuid().ToString("N"));
    }

    public Task<ModelProviderStatusResponse> GetProviderStatusAsync(string providerName, CancellationToken cancellationToken) =>
        GetProviderStatusAsync(ResourceNamespace.Default, providerName, cancellationToken);

    public Task<ModelProviderStatusResponse> GetProviderStatusAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelProviderStatusResponse>(httpClient, ChildPath(@namespace, providerName, "status"), cancellationToken);

    public async Task<ModelProviderStatusResponse> TestProviderAsync(string providerName, CancellationToken cancellationToken)
        => await TestProviderAsync(ResourceNamespace.Default, providerName, cancellationToken);

    public async Task<ModelProviderStatusResponse> TestProviderAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(ChildPath(@namespace, providerName, "test"), null, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<ModelProviderStatusResponse>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty provider status.", Guid.NewGuid().ToString("N"));
    }

    private async Task<ResourceSnapshot<ModelProviderResource>> ReadResourceAsync(HttpMethod method, string path, HttpContent? content, string? etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(method, path) { Content = content };
        if (!string.IsNullOrWhiteSpace(etag)) message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<ModelProviderResource>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty model provider.", Guid.NewGuid().ToString("N"));
        var responseEtag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(responseEtag)) throw new AgentstrationApiException("Agentstration API did not return the provider ETag.", Guid.NewGuid().ToString("N"));
        return new ResourceSnapshot<ModelProviderResource>(value, responseEtag);
    }

    private async Task<IReadOnlyList<T>> ReadValuesAsync<T>(
        string path,
        ResourceScopeRef contextScope,
        CancellationToken cancellationToken) =>
        (await ApiResponse.ReadAsync<ValueResponse<T>>(
            httpClient, path, contextScope, cancellationToken)).Value;

    private static string Path(ResourceNamespace @namespace, string providerName) => $"api/modelproviders/{Escape(providerName)}?resourceNamespace={Escape(@namespace.Value)}";
    private static string ChildPath(ResourceNamespace @namespace, string providerName, string child) => $"api/modelproviders/{Escape(providerName)}/{child}?resourceNamespace={Escape(@namespace.Value)}";

    private static string Escape(string value) => Uri.EscapeDataString(value);
}

public sealed class ModelsApiClient(HttpClient httpClient) : IModelsClient
{
    public async Task<ResourceSnapshot<ModelResource>> GetModelAsync(ResourceNamespace ns, string name, ResourceScopeRef owner, CancellationToken token)
    {
        using var response = await httpClient.GetAsync($"api/models/{Uri.EscapeDataString(name)}?resourceNamespace={Uri.EscapeDataString(ns.Value)}&scopeRef={Uri.EscapeDataString(owner.Value)}", token);
        await ApiResponse.EnsureSuccessAsync(response, token);
        var resource = await response.Content.ReadFromJsonAsync<ModelResource>(token)
            ?? throw new AgentstrationApiException("The model snapshot is empty.", Guid.NewGuid().ToString("N"));
        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(etag)) throw new AgentstrationApiException("The model ETag is missing.", Guid.NewGuid().ToString("N"));
        return new(resource, etag);
    }

    public async Task<ResourceSnapshot<ModelResource>> GetModelAsync(
        ResourceNamespace @namespace,
        string modelName,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(
            $"api/models/{Uri.EscapeDataString(modelName)}?resourceNamespace={Uri.EscapeDataString(@namespace.Value)}",
            cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<ModelResource>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty model.", Guid.NewGuid().ToString("N"));
        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(etag))
            throw new AgentstrationApiException("Agentstration API did not return the model ETag.", Guid.NewGuid().ToString("N"));
        return new ResourceSnapshot<ModelResource>(value, etag);
    }
}

public sealed class ModelProfilesApiClient(HttpClient httpClient) : IModelProfilesClient
{
    public async Task<IReadOnlyList<ModelProfileSummaryResponse>> GetModelProfilesAsync(string? search, string? provider, string? status, CancellationToken cancellationToken)
    {
        var query = new List<string>();
        AddQuery(query, "search", search);
        AddQuery(query, "provider", provider);
        AddQuery(query, "status", status);
        var suffix = query.Count == 0 ? string.Empty : "?" + string.Join('&', query);
        return (await ApiResponse.ReadAsync<ValueResponse<ModelProfileSummaryResponse>>(httpClient, "api/modelprofiles" + suffix, cancellationToken)).Value;
    }

    public Task<ModelProfileLookupPageResponse> LookupModelProfilesAsync(string? search, string? provider, string? ownerKind, string? cursor, CancellationToken cancellationToken)
    {
        var query = new List<string>();
        AddQuery(query, "search", search); AddQuery(query, "provider", provider); AddQuery(query, "ownerKind", ownerKind); AddQuery(query, "cursor", cursor);
        return ApiResponse.ReadAsync<ModelProfileLookupPageResponse>(httpClient, "api/modelprofiles/queries/lookup?" + string.Join('&', query), cancellationToken);
    }
    public async Task<ModelProfileSummaryResponse?> FindModelProfileChoiceAsync(ResourceNamespace @namespace, string name, ResourceScopeRef? scope, CancellationToken cancellationToken)
    {
        var stored = scope is { } exact ? await GetModelProfileAsync(@namespace, name, exact, cancellationToken) : await GetModelProfileAsync(@namespace, name, cancellationToken);
        var profile = stored.Value;
        var resolved = scope is { } owner ? await GetModelProfileResolutionAsync(@namespace, name, owner, cancellationToken) : await GetModelProfileResolutionAsync(@namespace, name, cancellationToken);
        return new(profile.Name, profile.Name, new(profile.Definition.DisplayName, profile.Definition.Description,
            new(profile.Definition.Provider.Name, profile.Definition.Provider.Name, resolved.Provider?.DisplayName, Namespace: (profile.Definition.Provider.Namespace ?? profile.Namespace).Value), new(profile.Definition.Model.Name),
            profile.Definition.Generation, profile.Definition.Reasoning, resolved.Status, null), profile.Namespace.Value, profile.ScopeRef)
        { IsManaged = profile.Governance.IsManaged };
    }
    public Task<ModelProfileUsagePageResponse> GetModelProfileUsagePageAsync(ResourceNamespace @namespace, string name, ResourceScopeRef? scope, ResourceScopeRef? context, string? search, string? cursor, CancellationToken cancellationToken)
    {
        var path = ProfilePath(@namespace, name, "usages/page", scope);
        var query = new List<string>(); AddQuery(query, "search", search); AddQuery(query, "cursor", cursor);
        if (query.Count > 0) path += (path.Contains('?', StringComparison.Ordinal) ? "&" : "?") + string.Join('&', query);
        return context is { } target ? ApiResponse.ReadAsync<ModelProfileUsagePageResponse>(httpClient, path, target, cancellationToken)
            : ApiResponse.ReadAsync<ModelProfileUsagePageResponse>(httpClient, path, cancellationToken);
    }

    public async Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(string profileName, CancellationToken cancellationToken)
        => await GetModelProfileAsync(ResourceNamespace.Default, profileName, cancellationToken);

    public async Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(ProfilePath(@namespace, profileName), cancellationToken);
        return await ReadResourceAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(ProfilePath(@namespace, profileName, scopeRef: scopeRef), cancellationToken);
        return await ReadResourceAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, ResourceScopeRef contextScope, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ProfilePath(@namespace, profileName, scopeRef: scopeRef));
        request.Headers.TryAddWithoutValidation("X-Agentstration-Context", contextScope.Value);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        return await ReadResourceAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<ModelProfileResource>> CreateModelProfileAsync(CreateModelProfileRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("api/modelprofiles", request, cancellationToken);
        return await ReadResourceAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<ModelProfileResource>> UpdateModelProfileAsync(string profileName, PutModelProfileRequest request, string etag, CancellationToken cancellationToken)
        => await UpdateModelProfileAsync(ResourceNamespace.Default, profileName, request, etag, cancellationToken);

    public async Task<ResourceSnapshot<ModelProfileResource>> UpdateModelProfileAsync(ResourceNamespace @namespace, string profileName, PutModelProfileRequest request, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Put, ProfilePath(@namespace, profileName)) { Content = JsonContent.Create(request) };
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadResourceAsync(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<ModelProfileResource>> UpdateModelProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, PutModelProfileRequest request, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Put, ProfilePath(@namespace, profileName, scopeRef: scopeRef)) { Content = JsonContent.Create(request) };
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadResourceAsync(response, cancellationToken);
    }

    public async Task DeleteModelProfileAsync(string profileName, string etag, CancellationToken cancellationToken)
        => await DeleteModelProfileAsync(ResourceNamespace.Default, profileName, etag, cancellationToken);

    public async Task DeleteModelProfileAsync(ResourceNamespace @namespace, string profileName, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Delete, ProfilePath(@namespace, profileName));
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task DeleteModelProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Delete, ProfilePath(@namespace, profileName, scopeRef: scopeRef));
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(string profileName, CancellationToken cancellationToken) =>
        GetModelProfileUsagesAsync(ResourceNamespace.Default, profileName, cancellationToken);

    public Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelProfileUsagesResponse>(httpClient, ProfilePath(@namespace, profileName, "usages"), cancellationToken);

    public Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelProfileUsagesResponse>(httpClient, ProfilePath(@namespace, profileName, "usages", scopeRef), cancellationToken);

    public Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelProfileUsagesResponse>(httpClient, ProfilePath(@namespace, profileName, "usages", scopeRef), contextScope, cancellationToken);

    public Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(string profileName, CancellationToken cancellationToken) =>
        GetModelProfileResolutionAsync(ResourceNamespace.Default, profileName, cancellationToken);

    public Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelProfileResolutionResponse>(httpClient, ProfilePath(@namespace, profileName, "resolution"), cancellationToken);

    public Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelProfileResolutionResponse>(httpClient, ProfilePath(@namespace, profileName, "resolution", scopeRef), cancellationToken);

    public Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelProfileResolutionResponse>(httpClient, ProfilePath(@namespace, profileName, "resolution", scopeRef), contextScope, cancellationToken);

    public async Task<ResourceSnapshot<ModelProfileOptionMigrationPreviewResponse>> PreviewOptionMigrationAsync(
        ResourceNamespace @namespace,
        string profileName,
        string targetVersion,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            ProfilePath(@namespace, profileName, "option-migrations/preview"),
            new PreviewModelProfileOptionMigrationRequest(targetVersion),
            cancellationToken);
        return await ReadSnapshotAsync<ModelProfileOptionMigrationPreviewResponse>(response, "option migration preview", cancellationToken);
    }

    public async Task<ResourceSnapshot<ModelProfileResource>> ApplyOptionMigrationAsync(
        ResourceNamespace @namespace,
        string profileName,
        string targetVersion,
        string etag,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, ProfilePath(@namespace, profileName, "option-migrations/apply"))
        {
            Content = JsonContent.Create(new PreviewModelProfileOptionMigrationRequest(targetVersion))
        };
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadResourceAsync(response, cancellationToken);
    }

    private static string ProfilePath(ResourceNamespace @namespace, string profileName, string? child = null, ResourceScopeRef? scopeRef = null)
    {
        var path = $"api/modelprofiles/{Uri.EscapeDataString(profileName)}";
        if (child is not null) path += $"/{child}";
        var query = $"resourceNamespace={Uri.EscapeDataString(@namespace.Value)}";
        if (scopeRef is not null) query += $"&scopeRef={Uri.EscapeDataString(scopeRef.Value.Value)}";
        return $"{path}?{query}";
    }

    private static void AddQuery(List<string> query, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) query.Add($"{name}={Uri.EscapeDataString(value)}");
    }

    private static async Task<ResourceSnapshot<ModelProfileResource>> ReadResourceAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<ModelProfileResource>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty model profile.", Guid.NewGuid().ToString("N"));
        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(etag))
            throw new AgentstrationApiException("Agentstration API did not return the model profile ETag.", Guid.NewGuid().ToString("N"));
        return new ResourceSnapshot<ModelProfileResource>(value, etag);
    }

    private static async Task<ResourceSnapshot<T>> ReadSnapshotAsync<T>(HttpResponseMessage response, string resourceName, CancellationToken cancellationToken)
    {
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<T>(cancellationToken)
            ?? throw new AgentstrationApiException($"Agentstration API returned an empty {resourceName}.", Guid.NewGuid().ToString("N"));
        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(etag))
            throw new AgentstrationApiException($"Agentstration API did not return the {resourceName} ETag.", Guid.NewGuid().ToString("N"));
        return new(value, etag);
    }
}

public sealed class AgentsModelApiClient(HttpClient httpClient) : IAgentsModelClient
{
    public Task<AgentModelResponse> GetAgentModelResolutionAsync(string agentName, CancellationToken cancellationToken) =>
        GetAgentModelResolutionAsync(ResourceNamespace.Default, agentName, cancellationToken);

    public Task<AgentModelResponse> GetAgentModelResolutionAsync(ResourceNamespace @namespace, string agentName, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<AgentModelResponse>(httpClient, ModelPath(@namespace, agentName), cancellationToken);

    public Task<AgentModelResponse> GetAgentModelResolutionAsync(ResourceNamespace @namespace, string agentName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<AgentModelResponse>(httpClient, $"{ModelPath(@namespace, agentName)}?scopeRef={Uri.EscapeDataString(scopeRef.Value)}", cancellationToken);

    private static string ModelPath(ResourceNamespace @namespace, string agentName) => @namespace.IsDefault
        ? $"api/agents/{Uri.EscapeDataString(agentName)}/model"
        : $"api/namespaces/{Uri.EscapeDataString(@namespace.Value)}/agents/{Uri.EscapeDataString(agentName)}/model";
}

public sealed class RuntimeProfilesApiClient(HttpClient httpClient) : IRuntimeProfilesClient
{
    public async Task<IReadOnlyList<RuntimeProfileSummaryResponse>> GetRuntimeProfilesAsync(CancellationToken cancellationToken) =>
        (await ApiResponse.ReadAsync<ValueResponse<RuntimeProfileSummaryResponse>>(httpClient, "api/runtimeprofiles", cancellationToken)).Value;

    public Task<ResourceSnapshot<RuntimeProfileResource>> GetRuntimeProfileAsync(string profileName, CancellationToken cancellationToken) =>
        GetRuntimeProfileAsync(ResourceNamespace.Default, profileName, cancellationToken);

    public Task<ResourceSnapshot<RuntimeProfileResource>> GetRuntimeProfileAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) =>
        ReadAsync(HttpMethod.Get, Path(@namespace, profileName), null, null, cancellationToken);

    public Task<ResourceSnapshot<RuntimeProfileResource>> GetRuntimeProfileAsync(ResourceNamespace @namespace, string profileName, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        ReadAsync(HttpMethod.Get, Path(@namespace, profileName) + $"&scopeRef={Uri.EscapeDataString(scopeRef.Value)}", null, null, cancellationToken);

    public Task<ResourceSnapshot<RuntimeProfileResource>> CreateRuntimeProfileAsync(CreateRuntimeProfileRequest request, CancellationToken cancellationToken) =>
        ReadAsync(HttpMethod.Post, "api/runtimeprofiles", JsonContent.Create(request), null, cancellationToken);

    public Task<ResourceSnapshot<RuntimeProfileResource>> UpdateRuntimeProfileAsync(string profileName, PutRuntimeProfileRequest request, string etag, CancellationToken cancellationToken) =>
        UpdateRuntimeProfileAsync(ResourceNamespace.Default, profileName, request, etag, cancellationToken);

    public Task<ResourceSnapshot<RuntimeProfileResource>> UpdateRuntimeProfileAsync(ResourceNamespace @namespace, string profileName, PutRuntimeProfileRequest request, string etag, CancellationToken cancellationToken) =>
        ReadAsync(HttpMethod.Put, Path(@namespace, profileName), JsonContent.Create(request), etag, cancellationToken);

    public async Task DeleteRuntimeProfileAsync(string profileName, string etag, CancellationToken cancellationToken)
        => await DeleteRuntimeProfileAsync(ResourceNamespace.Default, profileName, etag, cancellationToken);

    public async Task DeleteRuntimeProfileAsync(ResourceNamespace @namespace, string profileName, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Delete, Path(@namespace, profileName));
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public Task<RuntimeProfileUsagesResponse> GetRuntimeProfileUsagesAsync(string profileName, CancellationToken cancellationToken) =>
        GetRuntimeProfileUsagesAsync(ResourceNamespace.Default, profileName, cancellationToken);

    public Task<RuntimeProfileUsagesResponse> GetRuntimeProfileUsagesAsync(ResourceNamespace @namespace, string profileName, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<RuntimeProfileUsagesResponse>(httpClient, $"api/runtimeprofiles/{Uri.EscapeDataString(profileName)}/usages?resourceNamespace={Uri.EscapeDataString(@namespace.Value)}", cancellationToken);

    private async Task<ResourceSnapshot<RuntimeProfileResource>> ReadAsync(HttpMethod method, string path, HttpContent? content, string? etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(method, path) { Content = content };
        if (!string.IsNullOrWhiteSpace(etag)) message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<RuntimeProfileResource>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty runtime profile.", Guid.NewGuid().ToString("N"));
        var responseEtag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(responseEtag)) throw new AgentstrationApiException("Agentstration API did not return the runtime profile ETag.", Guid.NewGuid().ToString("N"));
        return new ResourceSnapshot<RuntimeProfileResource>(value, responseEtag);
    }

    private static string Path(ResourceNamespace @namespace, string profileName) => $"api/runtimeprofiles/{Uri.EscapeDataString(profileName)}?resourceNamespace={Uri.EscapeDataString(@namespace.Value)}";
}
