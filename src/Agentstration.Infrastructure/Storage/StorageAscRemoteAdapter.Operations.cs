using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Tools.Mcp;
using Json.Schema;
using ModelContextProtocol.Client;

namespace Agentstration.Infrastructure.Storage;

public sealed partial class StorageAscRemoteAdapter
{
    internal Task<AscStoreLifecycleResult> InvokeLifecycleAsync(StorageRevisionReference storage,
        StorageResolutionContext consumer, AepStoreTypePin type, AepStoreOperationTarget target,
        string profileVersion, string operation, CancellationToken cancellationToken)
    {
        AscValidation.Require(current.AccessMode == ControlPlaneAccessMode.System
            && AscStoreLifecycle.IsOperation(operation), "forbidden", "Only the Core lifecycle authority can admit this operation.");
        return InvokeProtectedOperationAsync(storage, consumer, operation, type, target, AscStoreLifecycle.Profile, profileVersion,
            async (mcp, mapping, ct) =>
            {
                var client = new AscStoreLifecycleClient(mcp, new(target.InstallationUid, target.OwningScope, target.StoreUid),
                    target.ConfigurationDigest);
                var result = await client.InvokeAsync(operation, mapping.Mcp.Tool, new(Guid.NewGuid().ToString("N")), ct);
                if (operation == AscStoreLifecycle.Delete && result.Status == AscStoreLifecycleStatus.Deleted)
                    AscValidation.Require(mapping.DeletionGuarantee == AepStoreDeletionGuarantee.Logical
                        || result.Removal == AscStoreRemoval.ActiveData, "invalid_result",
                        "The removal does not satisfy the published deletion guarantee.");
                return result;
            }, cancellationToken);
    }

    internal Task<JsonElement> InvokeDirectNativeAsync(StorageRevisionReference storage, StorageResolutionContext consumer,
        string operation, JsonElement arguments, CancellationToken cancellationToken) =>
        InvokeProtectedOperationAsync(storage, consumer, operation, null, null, null, null,
            (mcp, mapping, ct) => CallNativeAsync(mcp, mapping, arguments, ct), cancellationToken);

    internal Task<JsonElement> InvokeStoreOperationAsync(StorageRevisionReference storage, StorageResolutionContext consumer,
        AepStoreTypePin type, AepStoreOperationTarget readyTarget, string operation, string? profile, string? profileVersion,
        string expectedMappingDigest, JsonElement arguments, CancellationToken cancellationToken, Guid? operationUid = null)
    {
        AscValidation.Require(!AscStoreLifecycle.IsOperation(operation) && profile != AscStoreLifecycle.Profile,
            "forbidden", "The operation requires Core lifecycle authority.");
        return InvokeProtectedOperationAsync(storage, consumer, operation, type, readyTarget, profile, profileVersion,
            (mcp, mapping, ct) =>
            {
                AscValidation.Require(AepStoreTypeDescriptorValidator.DigestOperation(profile, mapping) == expectedMappingDigest,
                    "provider_stale", "The admitted Store operation has changed.");
                return CallNativeAsync(mcp, mapping, arguments, ct);
            }, cancellationToken, operationUid);
    }

    private static async Task<JsonElement> CallNativeAsync(McpClient mcp, AepStorageOperationBinding mapping,
        JsonElement arguments, CancellationToken ct)
    {
        var list = await mcp.ListToolsAsync(cancellationToken: ct);
        var matches = list.Where(tool => tool.Name == mapping.Mcp.Tool).Take(2).ToArray();
        AscValidation.Require(matches.Length == 1
            && JsonElement.DeepEquals(matches[0].ProtocolTool.InputSchema, mapping.Input.Schema)
            && matches[0].ProtocolTool.OutputSchema is { } output && JsonElement.DeepEquals(output, mapping.Output.Schema)
            && mcp.NegotiatedProtocolVersion == mapping.McpProtocolVersion,
            "incompatible_schema", "The declared native Storage operation has changed.");
        ValidateNativePayload(arguments, mapping.Input.Schema, mapping.MaximumArgumentBytes, "invalid_request");
        var args = arguments.EnumerateObject().ToDictionary(property => property.Name,
            property => (object?)property.Value, StringComparer.Ordinal);
        var response = await mcp.CallToolAsync(mapping.Mcp.Tool, args, cancellationToken: ct);
        AscValidation.Require(response.IsError != true && response.StructuredContent is { ValueKind: JsonValueKind.Object },
            "provider_unavailable", "The protected Storage operation could not complete.");
        var result = response.StructuredContent.Value;
        ValidateNativePayload(result, mapping.Output.Schema, mapping.MaximumResultBytes, "invalid_result");
        return result;
    }

    private async Task<T> InvokeProtectedOperationAsync<T>(StorageRevisionReference storage, StorageResolutionContext consumer,
        string operation, AepStoreTypePin? storeType, AepStoreOperationTarget? target, string? profile, string? profileVersion,
        Func<McpClient, AepStorageOperationBinding, CancellationToken, Task<T>> invoke, CancellationToken cancellationToken,
        Guid? operationUid = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var ct = call.Token;
        var context = await storages.ResolveAsync(storage, consumer, ct);
        var reference = context.Type.Type;
        var type = (await resources.GetExactAsync<StorageTypeResource>(new(reference.ScopeRef!.Value,
            reference.Namespace ?? ResourceNamespace.Default, StorageResourceKinds.StorageType, reference.Name), ct))?.Value;
        var version = type?.Definition.Versions.SingleOrDefault(version => version.Version == context.Type.Version);
        AscValidation.Require(type is not null && type.Uid == context.Type.TypeUid && type.Definition.Enabled
            && version is { Deprecated: false, Contribution: not null } && version.ContractDigest == context.Type.ContractDigest,
            "provider_unavailable", "The exact Storage implementation is unavailable.");
        var proof = version.Contribution;
        ExtensionRegistrationResource? registration;
        using (requestScopes.PushSystem())
            registration = (await resources.GetExactAsync<ExtensionRegistrationResource>(proof.Provider, ct))?.Value;
        AscValidation.Require(registration is not null && registration.Uid == proof.ProviderUid
            && registration.Generation == proof.ProviderGeneration && registration.Definition.Enabled
            && registration.Definition.ExpectedExtensionId == type.Governance.Origin.Reference,
            "provider_unavailable", "The exact extension registration is stale or unavailable.");
        var extension = new ResolvedAepExtension(registration, AepExtensionCredentials.Create(registration, secrets));
        var manifest = await transport.DiscoverAsync(extension, registration.Definition.ExpectedExtensionId, ct);
        var declared = manifest.Contributions.StorageTypes?.SingleOrDefault(item => item.Id == proof.ContributionId)?
            .Versions.SingleOrDefault(item => item.Version == proof.Version);
        AscValidation.Require(declared is not null && AepStorageProtocol.Digest(declared) == proof.Digest,
            "provider_stale", "The pinned Storage type contribution has changed.");
        AepStorageOperationBinding? mapping;
        if (storeType is null)
            mapping = declared.NativeOperations?.SingleOrDefault(item => item.Operation == operation);
        else
        {
            var selected = manifest.Contributions.StoreTypes?.SingleOrDefault(item => item.Id == storeType.Id)?
                .Versions.SingleOrDefault(item => item.Version == storeType.Version);
            AscValidation.Require(selected is not null && !selected.Deprecated && AepStoreTypeProtocol.Digest(selected) == storeType.Digest
                && selected.Supports(new(proof.ContributionId, proof.Version, proof.Digest)),
                "provider_stale", "The pinned Store type selection has changed.");
            mapping = profile is null
                ? selected.NativeOperations.SingleOrDefault(item => item.Operation == operation)
                : selected.FindOperation(profile, profileVersion!, operation);
            if (profile is not null)
                AscValidation.Require(mapping is not null
                    && AscSchemas.MatchesOperation(profile, operation, mapping.Input.Schema, mapping.Output.Schema),
                    "incompatible_schema", "The exact Store profile operation is unavailable.");
        }
        AscValidation.Require(mapping is not null, "unsupported_operation", "The exact Storage operation is unavailable.");
        var server = manifest.Mcp?.Servers.SingleOrDefault(item => item.Id == mapping.Mcp.Server)
            ?? throw new AscException("provider_unavailable", "The declared MCP server is unavailable.");
        var use = storeType is null ? AepStorageOperationUse.DirectStorage
            : profile == AscStoreLifecycle.Profile ? AepStorageOperationUse.StoreLifecycle : AepStorageOperationUse.StoreUse;
        var selection = new AepStorageOperationSelection(use,
            new(storage.Storage.ScopeRef.Value, storage.StorageUid, storage.Generation, storage.BindingDigest),
            operation, mapping.Mcp.Server, mapping.Mcp.Tool, storeType, target,
            profile, profileVersion)
        { OperationUid = operationUid };
        var handles = new List<SecretCapabilityHandle>();
        AepStorageBindingLease? lease = null;
        using var http = transport.CreateConfigurationClient(extension);
        var endpoint = new Uri(registration.Definition.Endpoint, AepStorageProtocol.BindingPath);
        try
        {
            _ = await storages.ResolveAsync(storage, consumer, ct);
            if (current.AccessMode != ControlPlaneAccessMode.System)
                await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.RunsExecute, ct);
            var connection = await BindAsync(context, proof, manifest, handles, ct);
            var empty = JsonSerializer.SerializeToElement(new { });
            var revision = AscValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(
                new { consumer.ConsumerScopeRef, Caller = current.ActorPrincipalId, Selection = selection }, AepProtocol.JsonOptions));
            var request = new AepStorageBindingRequest(proof.ContributionId, proof.Version, proof.Digest, empty, connection,
                context.Configuration, context.Envelope, empty, revision, clock.GetUtcNow().AddSeconds(30))
            { OperationSelection = selection };
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = JsonContent.Create(request, options: AepProtocol.JsonOptions) };
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            AscValidation.Require(response.IsSuccessStatusCode, "binding_refused", "The extension refused the protected Storage operation.");
            await response.Content.LoadIntoBufferAsync(4096, ct);
            var issued = await response.Content.ReadFromJsonAsync<AepStorageBindingLease>(AepProtocol.JsonOptions, ct);
            AscValidation.Require(issued is not null && issued.Token is { Length: 64 } && issued.Token.All(char.IsAsciiHexDigit)
                && issued.ExpiresAt > clock.GetUtcNow() && issued.ExpiresAt <= request.ExpiresAt,
                "invalid_result", "The extension returned an invalid Storage operation lease.");
            lease = issued;
            await using var mcp = await transport.ConnectAsync(extension, server,
                new Dictionary<string, string>(StringComparer.Ordinal) { [AepStorageProtocol.BindingHeader] = lease.Token }, ct);
            return await invoke(mcp, mapping, ct);
        }
        finally
        {
            foreach (var handle in handles) capabilities.Revoke(handle);
            if (lease is not null)
                await RevokeOperationLeaseAsync(http, endpoint, lease.Token);
        }
    }

    private async Task RevokeOperationLeaseAsync(HttpClient client, Uri endpoint, string token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), clock);
        using var request = new HttpRequestMessage(HttpMethod.Delete, endpoint);
        request.Headers.Add(AepStorageProtocol.BindingHeader, token);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // An unreachable extension still enforces the original lease expiry.
        }
    }

    internal static void ValidateNativePayload(JsonElement payload, JsonElement schema, int maximumBytes, string error)
    {
        AscValidation.Require(payload.ValueKind == JsonValueKind.Object
            && Encoding.UTF8.GetByteCount(payload.GetRawText()) <= maximumBytes, error,
            "The native Storage operation payload exceeds the declared contract.");
        AscDocumentValidation.ValidateJson(payload);
        try
        {
            var compiled = JsonSchema.Build(schema, new BuildOptions
            {
                SchemaRegistry = new SchemaRegistry
                { Fetch = (_, _) => throw new AscException("unsupported_schema", "Remote schema resolution is forbidden.") }
            });
            AscValidation.Require(compiled.Evaluate(payload, new EvaluationOptions { RequireFormatValidation = true }).IsValid,
                error, "The protected Storage operation payload does not satisfy its declared schema.");
        }
        catch (JsonException)
        {
            throw new AscException("unsupported_schema", "The protected Storage operation schema is invalid.");
        }
    }
}
