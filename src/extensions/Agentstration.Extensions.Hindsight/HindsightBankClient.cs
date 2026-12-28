using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Asc.Abstractions;
using Microsoft.Extensions.Options;

namespace Agentstration.Extensions.Hindsight;

public sealed class HindsightBankClient(IHttpClientFactory clients, IOptions<HindsightSettings> options, TimeProvider? clock = null)
{
    private const int MaximumResponseBytes = 128 * 1024;
    private static readonly JsonElement EmptyBank = JsonSerializer.SerializeToElement(new { });

    public async ValueTask<AscStoreLifecycleResult> EnsureAsync(AepStorageBindingRequest request, CancellationToken ct)
    {
        using var session = await ConnectAsync(request, ct);
        var target = Target(request);
        var id = BankId(target.InstallationUid, target.OwningScope, target.StoreUid);
        if (target.Locator is not null && !string.Equals(target.Locator, id, StringComparison.Ordinal))
            return new(AscStoreLifecycleStatus.Conflict);
        var existing = await ReadBankAsync(session, id, ct);
        if (existing == AscStoreLifecycleStatus.Ready)
            return new(AscStoreLifecycleStatus.Ready, id);
        if (existing != AscStoreLifecycleStatus.Missing)
            return new(existing);
        // A body without profile fields uses the server's create-if-missing path.
        // Hindsight 1.3.2 inserts the bank with ON CONFLICT DO NOTHING. No profile fields are updated.
        var creationProof = Sign("agentstration:ensure:" + id);
        var created = await SendAsync(session, HttpMethod.Put, BankPath(id), EmptyBank, ct, creationProof);
        if (created is not { } result || !HasId(result, id))
            return new(AscStoreLifecycleStatus.Uncertain);
        var observed = await ReadBankAsync(session, id, ct);
        return observed switch
        {
            AscStoreLifecycleStatus.Ready => new(AscStoreLifecycleStatus.Ready, id),
            AscStoreLifecycleStatus.Missing => new(AscStoreLifecycleStatus.Uncertain),
            _ => new(observed)
        };
    }

    public async ValueTask<AscStoreLifecycleResult> InspectAsync(AepStorageBindingRequest request, CancellationToken ct)
    {
        using var session = await ConnectAsync(request, ct);
        var target = Target(request);
        var id = BankId(target.InstallationUid, target.OwningScope, target.StoreUid);
        if (target.Locator is not null && !string.Equals(target.Locator, id, StringComparison.Ordinal))
            return new(AscStoreLifecycleStatus.Conflict);
        return new(await ReadBankAsync(session, id, ct));
    }

    public async ValueTask<JsonElement> ReadAsync(AepStorageBindingRequest request, JsonElement arguments, CancellationToken ct)
    {
        using var session = await ConnectAsync(request, ct);
        var target = Target(request);
        var id = BankId(target.InstallationUid, target.OwningScope, target.StoreUid);
        if (!string.Equals(target.Locator, id, StringComparison.Ordinal)
            || await ReadBankAsync(session, id, ct) != AscStoreLifecycleStatus.Ready)
            throw Unavailable();
        var recall = request.OperationSelection!.Operation == HindsightContracts.Recall;
        var path = BankPath(id) + (recall ? "/memories/recall" : "/reflect");
        var budget = target.Options.TryGetProperty(recall ? "recallBudget" : "reflectBudget", out var selected) ? selected.GetString() : "low";
        var result = await SendAsync(session, HttpMethod.Post, path,
            JsonSerializer.SerializeToElement(new { query = arguments.GetProperty("query").GetString(), budget }), ct)
            ?? throw Unavailable();
        var text = recall ? ReadRecall(result) : ReadText(result);
        if (Encoding.UTF8.GetByteCount(text) > 8192) throw Unavailable();
        return JsonSerializer.SerializeToElement(new { text });
    }

    public async ValueTask<JsonElement> RetainAsync(AepStorageBindingRequest request, JsonElement arguments, CancellationToken ct)
    {
        if (request.OperationSelection?.OperationUid is not { } operationUid || operationUid == Guid.Empty)
            throw new AscException("hindsight_retain_identity_required", "Retaining memory requires a protected operation identity.");
        var text = arguments.GetProperty("text").GetString();
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 16_384)
            throw new AscException("hindsight_retain_text_invalid", "Enter a nonempty memory within the size limit.");
        using var session = await ConnectAsync(request, ct);
        var target = Target(request);
        var id = BankId(target.InstallationUid, target.OwningScope, target.StoreUid);
        if (!string.Equals(target.Locator, id, StringComparison.Ordinal)
            || await ReadBankAsync(session, id, ct) != AscStoreLifecycleStatus.Ready)
            throw Unavailable();

        var operation = operationUid.ToString("D");
        var result = await SendAsync(session, HttpMethod.Post, BankPath(id) + "/memories",
            JsonSerializer.SerializeToElement(new
            {
                items = new[] { new { content = text, document_id = operation } },
                @async = true,
                operation_id = operation
            }), ct);
        if (result is not { } accepted || !HasId(accepted, id)
            || !accepted.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || !accepted.TryGetProperty("operation_id", out var acknowledged) || !acknowledged.TryGetGuid(out var received)
            || received != operationUid)
            throw Unavailable();

        var time = clock ?? TimeProvider.System;
        var expires = time.GetUtcNow().AddSeconds(8);
        do
        {
            var observed = await SendAsync(session, HttpMethod.Get, BankPath(id) + "/operations/" + operation, null, ct);
            if (observed is not { } status || !status.TryGetProperty("status", out var state)
                || state.ValueKind != JsonValueKind.String)
                throw Unavailable();
            switch (state.GetString())
            {
                case "completed": return JsonSerializer.SerializeToElement(new { status = "stored" });
                case "pending" or "processing": break;
                default: throw new AscException("hindsight_retain_failed", "Hindsight did not complete the memory write.");
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), time, ct);
        } while (time.GetUtcNow() < expires);
        return JsonSerializer.SerializeToElement(new { status = "queued" });
    }

    public string BankId(Guid installationUid, string scope, Guid storeUid)
    {
        var coordinates = JsonSerializer.SerializeToUtf8Bytes(new { installationUid, scope, storeUid });
        return "agentstration-" + Sign(coordinates)[..40];
    }

    private string Sign(string value) => Sign(Encoding.UTF8.GetBytes(value));

    private string Sign(byte[] value)
    {
        var key = Convert.FromBase64String(options.Value.BankIdentityKey);
        try { return Convert.ToHexStringLower(HMACSHA256.HashData(key, value)); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private async Task<Session> ConnectAsync(AepStorageBindingRequest request, CancellationToken ct)
    {
        using var resolution = clients.CreateClient("hindsight-secret");
        var values = new AepValueResolver(request.Connection, resolution);
        try
        {
            using var endpoint = await values.ResolveAsync("endpoint", ct);
            using var authorization = await values.ResolveAsync("token", ct);
            var token = authorization.ReadString();
            if (!Uri.TryCreate(endpoint.ReadString(), UriKind.Absolute, out var address) || !options.Value.Allows(address)
                || token is not { Length: > 0 and <= 4096 } || token.Any(char.IsControl))
                throw Unavailable();
            var session = new Session(clients.CreateClient("hindsight"), new Uri(address.GetLeftPart(UriPartial.Authority) + "/"), token);
            try
            {
                var server = await SendAsync(session, HttpMethod.Get, "v1/version", null, ct);
                if (server is not { } metadata || !metadata.TryGetProperty("api_version", out var version)
                    || version.ValueKind != JsonValueKind.String || version.GetString() != HindsightContracts.SupportedApiVersion)
                    throw Unavailable();
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
        catch (Exception exception) when (exception is AepProtocolException or HttpRequestException or JsonException)
        {
            throw Unavailable();
        }
    }

    private static async Task<AscStoreLifecycleStatus> ReadBankAsync(Session session, string id, CancellationToken ct)
    {
        var read = await SendAsync(session, HttpMethod.Get, BankPath(id) + "/config", null, ct);
        if (read is null) return AscStoreLifecycleStatus.Missing;
        return HasId(read.Value, id) && read.Value.TryGetProperty("overrides", out var overrides)
            && overrides.ValueKind == JsonValueKind.Object && !overrides.EnumerateObject().Any()
            ? AscStoreLifecycleStatus.Ready : AscStoreLifecycleStatus.Conflict;
    }

    private static bool HasId(JsonElement response, string id) => response.TryGetProperty("bank_id", out var bank)
        && bank.ValueKind == JsonValueKind.String && string.Equals(bank.GetString(), id, StringComparison.Ordinal);

    private static string ReadRecall(JsonElement response) => response.TryGetProperty("results", out var results)
        && results.ValueKind == JsonValueKind.Array ? string.Join("\n", results.EnumerateArray().Select(ReadText)) : throw Unavailable();

    private static string ReadText(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
        ? text.GetString()! : throw Unavailable();

    private static async Task<JsonElement?> SendAsync(Session session, HttpMethod method, string path, JsonElement? body, CancellationToken ct, string? creationProof = null)
    {
        try
        {
            using var message = new HttpRequestMessage(method, new Uri(session.Endpoint, path));
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            if (creationProof is not null) message.Headers.Add(HindsightContracts.BankCreationHeader, creationProof);
            if (body is { } content) message.Content = JsonContent.Create(content);
            using var response = await session.Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumResponseBytes) throw Unavailable();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new byte[MaximumResponseBytes + 1];
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
            if (length == bytes.Length) throw Unavailable();
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length), new() { MaxDepth = 32 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw Unavailable();
            return json.RootElement.Clone();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            throw Unavailable();
        }
    }

    private static string BankPath(string id) => "v1/default/banks/" + id;
    private static AepStoreOperationTarget Target(AepStorageBindingRequest request) =>
        request.OperationSelection?.Target ?? throw Unavailable();
    private static AscException Unavailable() => new("hindsight_unavailable", "The protected Hindsight bank is unavailable.");

    private sealed class Session(HttpClient http, Uri endpoint, string token) : IDisposable
    {
        public HttpClient Http { get; } = http;
        public Uri Endpoint { get; } = endpoint;
        public string Token { get; } = token;
        public void Dispose() => Http.Dispose();
    }
}
