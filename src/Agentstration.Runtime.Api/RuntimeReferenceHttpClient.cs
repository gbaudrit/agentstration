using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Runtime.Contracts;
using Microsoft.Extensions.Options;

namespace Agentstration.Runtime.Api;

public delegate ValueTask RuntimeReferenceHttpAuthentication(HttpRequestMessage message,
    ReadOnlyMemory<byte> body, CancellationToken cancellationToken);

/// <summary>Internal Runtime transport. The caller supplies technical authentication for the requested operation.</summary>
public sealed class RuntimeReferenceHttpClient(HttpClient http,
    IOptionsMonitor<RuntimeReferenceTransportOptions> options, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private static readonly IReadOnlySet<string> KnownErrors = new HashSet<string>(StringComparer.Ordinal)
    {
        "reference_authentication_required", "reference_assignment_mismatch", "reference_assignment_unavailable",
        "reference_request_invalid", "reference_limit", "reference_issuance_disabled", "reference_registry_busy",
        "reference_unavailable", "reference_deadline_exceeded", "assignment_cancelled", "assignment_fencing_rejected",
        "assignment_lease_expired", "assignment_lease_too_short", "run_deadline_expired"
    };

    public Task<RuntimeReferenceRegistrationResponse> RegisterAsync(RuntimeReferenceRegistrationRequest request,
        RuntimeReferenceHttpAuthentication authenticate, CancellationToken cancellationToken) =>
        PostAsync<RuntimeReferenceRegistrationRequest, RuntimeReferenceRegistrationResponse>(
            RuntimeReferenceTransport.RegisterPath, request, authenticate, cancellationToken);

    public Task<RuntimeReferenceResolutionResponse> ResolveAsync(RuntimeReferenceResolutionRequest request,
        RuntimeReferenceHttpAuthentication authenticate, CancellationToken cancellationToken) =>
        PostAsync<RuntimeReferenceResolutionRequest, RuntimeReferenceResolutionResponse>(
            RuntimeReferenceTransport.ResolvePath, request, authenticate, cancellationToken);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest value,
        RuntimeReferenceHttpAuthentication authenticate, CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        var origin = settings.ParseOrigin() ?? throw new InvalidOperationException("Configure the internal Runtime reference origin.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.TimeoutSeconds), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        var body = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (body.Length > RuntimeReferenceTransport.MaximumBodyBytes)
            throw new RuntimeReferenceHttpException("reference_limit", HttpStatusCode.RequestEntityTooLarge);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, path)) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            await authenticate(request, body, token);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, token);
            if (!response.IsSuccessStatusCode)
                throw await ReadProblemAsync(response, token);
            return await response.Content.ReadFromJsonAsync<TResponse>(Json, token)
                ?? throw new RuntimeReferenceHttpException("reference_response_invalid", response.StatusCode);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new RuntimeReferenceHttpException("reference_deadline_exceeded", HttpStatusCode.GatewayTimeout);
        }
        catch (JsonException)
        {
            throw new RuntimeReferenceHttpException("reference_response_invalid", HttpStatusCode.BadGateway);
        }
    }

    private static async Task<RuntimeReferenceHttpException> ReadProblemAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Json, token);
            if (problem.ValueKind == JsonValueKind.Object && problem.TryGetProperty("code", out var value)
                && value.ValueKind == JsonValueKind.String && value.GetString() is { } code && KnownErrors.Contains(code))
                return new(code, response.StatusCode);
        }
        catch (JsonException) { }
        return new("reference_transport_error", response.StatusCode);
    }
}

public sealed class RuntimeReferenceHttpException(string code, HttpStatusCode statusCode) : Exception(code)
{
    public string Code { get; } = code;
    public HttpStatusCode StatusCode { get; } = statusCode;
}

/// <summary>Signs registration with an already enrolled, active Runtime Worker session.</summary>
public static class RuntimeReferenceAwpRegistrationAuthentication
{
    public static RuntimeReferenceHttpAuthentication Create(Guid workerId, Guid sessionId, Guid credentialId,
        string instanceId, ReadOnlyMemory<byte> credential, TimeProvider time) => (message, body, token) =>
    {
        token.ThrowIfCancellationRequested();
        if (message.RequestUri?.AbsolutePath != RuntimeReferenceTransport.RegisterPath)
            throw new InvalidOperationException("Worker authentication is scoped to reference registration.");
        var timestamp = time.GetUtcNow().ToUnixTimeSeconds();
        var nonce = AwpWorkerAuthentication.CreateNonce();
        var hash = AwpWorkerAuthentication.HashContent(body.Span);
        var canonical = AwpWorkerAuthentication.Canonicalize(message.Method.Method, message.RequestUri.PathAndQuery,
            instanceId, workerId, sessionId, timestamp, nonce, hash);
        message.Headers.Add(AwpWorkerAuthentication.WorkerHeader, workerId.ToString("D"));
        message.Headers.Add(AwpWorkerAuthentication.SessionHeader, sessionId.ToString("D"));
        message.Headers.Add(AwpWorkerAuthentication.CredentialHeader, credentialId.ToString("D"));
        message.Headers.Add(AwpWorkerAuthentication.InstanceHeader, instanceId);
        message.Headers.Add(AwpWorkerAuthentication.TimestampHeader, timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        message.Headers.Add(AwpWorkerAuthentication.NonceHeader, nonce);
        message.Headers.Add(AwpWorkerAuthentication.ContentHashHeader, hash);
        message.Headers.Add(AwpWorkerAuthentication.SignatureHeader, AwpWorkerAuthentication.Sign(credential.Span, canonical));
        return ValueTask.CompletedTask;
    };
}
