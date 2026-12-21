using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Runtime.Worker.MicrosoftAgentFramework;

namespace Agentstration.Runtime.Tests;

public sealed partial class AwpWorkerClientTests
{
    private sealed class RecordingHandler(byte[] secret, AwpClientCredential credential) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var envelope = JsonSerializer.Deserialize<AwpEnvelope<JsonElement>>(body, AwpProtocol.JsonOptions)!;
            var nonce = Header(request, AwpWorkerAuthentication.NonceHeader);
            var timestamp = long.Parse(Header(request, AwpWorkerAuthentication.TimestampHeader),
                System.Globalization.CultureInfo.InvariantCulture);
            var hash = Header(request, AwpWorkerAuthentication.ContentHashHeader);
            var canonical = AwpWorkerAuthentication.Canonicalize(request.Method.Method,
                request.RequestUri!.PathAndQuery, credential.InstanceId, credential.WorkerId,
                Guid.Parse(Header(request, AwpWorkerAuthentication.SessionHeader)), timestamp, nonce, hash);
            Requests.Add(new(envelope.MessageId, nonce,
                AwpWorkerAuthentication.Verify(secret, canonical, Header(request, AwpWorkerAuthentication.SignatureHeader))));
            if (Requests.Count == 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var response = new AwpEnvelope<AwpWorkerRegistrationResponse>(AwpProtocol.Version, envelope.MessageId,
                DateTimeOffset.UtcNow, new(AwpProtocol.Version, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(response, options: AwpProtocol.JsonOptions)
            };
        }

        private static string Header(HttpRequestMessage request, string name) =>
            request.Headers.GetValues(name).Single();
    }

    private sealed record RecordedRequest(Guid MessageId, string Nonce, bool SignatureValid);
}
