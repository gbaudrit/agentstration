using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Server;
using Agentstration.Extensions.PostgreSql;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private sealed class NantesOfflineDocumentTransport(TimeProvider time)
    {
        internal static readonly Uri SecretCallback = new("http://127.0.0.1:1");
        private readonly ConcurrentDictionary<string, DocumentLease> leases = new(StringComparer.Ordinal);
        private int descriptions;

        internal int Bindings => leases.Count;
        internal int Descriptions => Volatile.Read(ref descriptions);

        internal async Task<HttpResponseMessage> BindAsync(HttpRequestMessage request, AepManifest manifest, CancellationToken token)
        {
            var input = await request.Content!.ReadFromJsonAsync<AepStorageBindingRequest>(AepProtocol.JsonOptions, token);
            Assert.IsNotNull(input);
            var contribution = manifest.Contributions.StorageTypes!.Single(type => type.Id == input.ContributionId);
            var version = contribution.Versions.Single(candidate => candidate.Version == input.Version);
            Assert.AreEqual(AepStorageProtocol.Digest(version), input.Digest);
            var secret = input.Connection.Single(value => value.RequirementId == "password");
            Assert.AreEqual(AepBoundValueKind.SecretGrant, secret.Kind);
            Assert.IsNull(secret.InlineValue);
            Assert.IsNotNull(secret.SecretGrant);
            Assert.AreEqual(new Uri(SecretCallback, AepProtocol.SecretAccessPath), secret.SecretGrant.Endpoint);
            Assert.AreEqual(manifest.Extension.Id, secret.SecretGrant.ExtensionId);
            Assert.AreEqual(secret.RequirementId, secret.SecretGrant.RequirementId);

            var store = AscValidation.Parse<AscStoreRef>(input.Store);
            var policy = AscValidation.Parse<AscDocumentPolicy>(input.DatasetRule);
            var selection = AscValidation.Parse<AscDocumentSelection>(input.DocumentSelection!.Value);
            var model = AscValidation.Parse<AscModelBinding>(input.ModelBinding!.Value);
            AscStructuredEvidence.ValidateBinding(model, selection);
            Assert.IsFalse(policy.Publish || policy.Put || policy.Delete);
            var context = new AscDocumentContext(store, selection, "nantes-offline", input.AuthorizationRevision, policy);
            // Metadata only. The provider has no connection string and the callback is never redeemed.
            var provider = new PostgreSqlDocumentProvider(string.Empty, model, time);
            var binding = new AscDocumentBinding(store, policy, provider, (_, _) => ValueTask.FromResult(context))
            { ModelBinding = model };
            var server = new AscDocumentServer((_, selectedStore, selectedModel, _) =>
            {
                Assert.AreEqual(store, selectedStore);
                Assert.AreEqual(selection, selectedModel);
                return ValueTask.FromResult(binding);
            }, time);
            var lease = new AepStorageBindingLease(Guid.NewGuid().ToString("N"), input.ExpiresAt);
            Assert.IsTrue(leases.TryAdd(lease.Token, new(lease.ExpiresAt, server)));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(lease, options: AepProtocol.JsonOptions) };
        }

        internal async Task<HttpResponseMessage> CallAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Post)
                return new(HttpStatusCode.MethodNotAllowed);
            if (!request.Headers.TryGetValues(AepStorageProtocol.BindingHeader, out var credentials)
                || !leases.TryGetValue(credentials.Single(), out var lease) || lease.ExpiresAt <= time.GetUtcNow())
                return new(HttpStatusCode.Forbidden);
            var message = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            var method = message.GetProperty("method").GetString()!;
            var id = message.GetProperty("id");
            await using var peer = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new());
            var rpc = new JsonRpcRequest { Method = method };
            object result = method switch
            {
                "server/discover" => new DiscoverResult
                {
                    SupportedVersions = [AscContract.McpProtocolVersion],
                    Capabilities = new() { Tools = new() }
                },
                "tools/list" => await lease.Server.ListToolsAsync(new(peer, rpc, new()), token),
                "tools/call" => await DescribeAsync(lease, peer, rpc, message.GetProperty("params"), token),
                _ => throw new AssertFailedException("Unexpected Nantes document protocol method.")
            };
            return Reply(new { jsonrpc = "2.0", id, result });
        }

        private async Task<CallToolResult> DescribeAsync(DocumentLease lease, McpServer peer, JsonRpcRequest rpc,
            JsonElement parameters, CancellationToken token)
        {
            var call = parameters.Deserialize<CallToolRequestParams>(ModelContextProtocol.McpJsonUtilities.DefaultOptions)!;
            Assert.AreEqual("ascdoc_describe", call.Name);
            var result = await lease.Server.CallToolAsync(new(peer, rpc, call), token);
            if (result.IsError != true) Interlocked.Increment(ref descriptions);
            return result;
        }

        private static HttpResponseMessage Reply<T>(T body) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(body, options: ModelContextProtocol.McpJsonUtilities.DefaultOptions)
        };

        private sealed record DocumentLease(DateTimeOffset ExpiresAt, AscDocumentServer Server);
    }
}
