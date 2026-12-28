using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Tools.Mcp;
using ModelContextProtocol.Client;

namespace Agentstration.Infrastructure.Storage;

public sealed partial class StorageAscRemoteAdapter
{
    public async Task<T> ExecuteDocumentsAsync<T>(ProtectedStorageContext context, StorageResolutionContext consumer,
        AscDocumentContext effective, Func<AscDocumentClient, CancellationToken, Task<T>> execute, CancellationToken ct,
        StoreDocumentCollection? collection = null)
    {
        var limits = ingestionLimits ?? new();
        var reference = context.Type.Type;
        var type = (await resources.GetExactAsync<StorageTypeResource>(new(reference.ScopeRef!.Value,
            reference.Namespace ?? ResourceNamespace.Default, StorageResourceKinds.StorageType, reference.Name), ct))?.Value
            ?? throw new AscException("provider_stale", "The exact document implementation is unavailable.");
        var version = type.Definition.Versions.Single(v => v.Version == context.Type.Version);
        if (version.Contribution is not { } proof || version.Asc is not { Profile: AscDocuments.Profile } mapping)
            throw new AscException("unsupported_capability", "This Storage has no document implementation.");
        ExtensionRegistrationResource registration;
        using (requestScopes.PushSystem()) registration = (await resources.GetExactAsync<ExtensionRegistrationResource>(proof.Provider, ct))?.Value
            ?? throw new AscException("provider_stale", "The exact extension registration is unavailable.");
        AscValidation.Require(registration.Uid == proof.ProviderUid && registration.Generation == proof.ProviderGeneration
            && registration.Definition.Enabled && registration.Definition.ExpectedExtensionId == type.Governance.Origin.Reference,
            "provider_stale", "The document extension registration changed.");
        var extension = new ResolvedAepExtension(registration, AepExtensionCredentials.Create(registration, secrets));
        var manifest = await transport.DiscoverAsync(extension, registration.Definition.ExpectedExtensionId, ct, limits.DocumentDiscoveryTimeout);
        var declared = manifest.Contributions.StorageTypes?.SingleOrDefault(c => c.Id == proof.ContributionId)?.Versions.SingleOrDefault(v => v.Version == proof.Version);
        AscValidation.Require(declared?.Documents is not null && AepStorageProtocol.Digest(declared) == proof.Digest,
            "provider_stale", "The exact document contribution changed.");
        var server = manifest.Mcp?.Servers.SingleOrDefault(s => s.Id == mapping.McpServer)
            ?? throw new AscException("provider_stale", "The declared document MCP server is unavailable.");
        var handles = new List<SecretCapabilityHandle>(); McpClient? connection = null;
        try
        {
            _ = await storages.ResolveAsync(context.Reference, consumer, ct);
            if (current.AccessMode != ControlPlaneAccessMode.System)
                await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.RunsExecute, ct);
            var values = await BindAsync(context, proof, manifest, handles, ct);
            var declarations = collection is null ? [] : new[] { new AscDocumentCollectionDeclaration(collection.Uid.ToString("N"),
                collection.Schema, StorageDocumentGateway.Map(collection.Policy, collection.Uid.ToString("N"))) };
            var request = new AepStorageBindingRequest(proof.ContributionId, proof.Version, proof.Digest,
                JsonSerializer.SerializeToElement(effective.Store, AscContract.JsonOptions), values, context.Configuration, context.Envelope,
                JsonSerializer.SerializeToElement(effective.Policy, AscContract.JsonOptions),
                AscValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(new { effective.Subject, effective.AuthorizationRevision }, AscContract.JsonOptions)),
                clock.GetUtcNow().Add(limits.DocumentBindingLifetime))
            {
                DocumentCollections = effective.ModelBinding is null
                    ? JsonSerializer.SerializeToElement(declarations, AscContract.JsonOptions) : null,
                ModelBinding = effective.ModelBinding is { } model
                    ? JsonSerializer.SerializeToElement(model, AscContract.JsonOptions) : null,
                DocumentSelection = JsonSerializer.SerializeToElement(effective.Selection, AscContract.JsonOptions)
            };
            using var http = transport.CreateConfigurationClient(extension, limits.DocumentOperationTimeout);
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(registration.Definition.Endpoint, mapping.BindingPath))
            { Content = JsonContent.Create(request, options: AepProtocol.JsonOptions) };
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            await EnsureDocumentBindingSuccessAsync(response, ct, limits.MaximumDocumentBindingReplyBytes);
            await response.Content.LoadIntoBufferAsync(limits.MaximumDocumentBindingReplyBytes, ct);
            var lease = await response.Content.ReadFromJsonAsync<AepStorageBindingLease>(AepProtocol.JsonOptions, ct)
                ?? throw new AscException("invalid_result", "No document binding lease was returned.");
            AscValidation.Require(lease.Token is { Length: >= 32 and <= 512 } && lease.Token.All(char.IsAsciiLetterOrDigit)
                && lease.ExpiresAt > clock.GetUtcNow() && lease.ExpiresAt <= request.ExpiresAt, "invalid_result", "Invalid document binding lease.");
            connection = await transport.ConnectAsync(extension, server, new Dictionary<string, string> { [AepStorageProtocol.BindingHeader] = lease.Token }, ct, limits.DocumentOperationTimeout);
            var client = await AscDocumentClient.ConnectAsync(connection, mapping.ToolPrefix, effective.Store, effective.Selection,
                limits, ct);
            AscValidation.Require(client.Description.ProviderId == mapping.ProviderId && client.Description.ProviderVersion == mapping.ProviderVersion
                && StorageDigests.Schema(client.Description.ConfigurationSchema) == version.SchemaDigest
                && (effective.ModelBinding is { } adopted
                    ? client.Description.Structured?.Target == adopted.Target
                    : client.Description.SchemaDigest == AscDocumentValidation.Digest(declarations.Single().Schema))
                && AscDocumentValidation.IsNarrower(client.Description.Policy, effective.Policy), "invalid_result", "The document provider changed identity/schema or widened policy.");
            return await execute(client, ct);
        }
        finally
        {
            foreach (var handle in handles) capabilities.Revoke(handle);
            if (connection is not null) await connection.DisposeAsync();
        }
    }

    internal static async Task EnsureDocumentBindingSuccessAsync(HttpResponseMessage response, CancellationToken ct,
        int maximumReplyBytes = AscStructuredIngestionLimits.DefaultMaximumDocumentBindingReplyBytes)
    {
        if (response.IsSuccessStatusCode) return;
        var code = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "forbidden",
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => "provider_timeout",
            _ when (int)response.StatusCode >= 500 => "provider_unavailable",
            _ => "binding_refused"
        };
        if (code != "forbidden" && (response.Content.Headers.ContentLength is null || response.Content.Headers.ContentLength <= maximumReplyBytes))
        {
            try
            {
                await response.Content.LoadIntoBufferAsync(maximumReplyBytes, ct);
                using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct),
                    new JsonDocumentOptions { MaxDepth = 8 }, ct);
                if (body.RootElement.ValueKind == JsonValueKind.Object
                    && body.RootElement.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                    && body.RootElement.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
                    && body.RootElement.TryGetProperty("providerFailure", out var category)
                    && category.Deserialize<AscProviderFailureKind?>(AscContract.JsonOptions) is { } failure
                    && AscValidation.IsProviderDiagnostic(failure, value.GetString(), title.GetString())
                    && (failure, response.StatusCode) is (AscProviderFailureKind.Rejected, HttpStatusCode.UnprocessableEntity)
                        or (AscProviderFailureKind.Unavailable, HttpStatusCode.ServiceUnavailable)
                        or (AscProviderFailureKind.Timeout, HttpStatusCode.GatewayTimeout))
                    throw new AscException(value.GetString()!, title.GetString()!) { ProviderFailure = failure };
            }
            catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException)
            { /* A malformed or oversized error body never replaces the bounded status classification. */ }
        }
        throw new AscException(code, "The document binding could not be established.");
    }
}
