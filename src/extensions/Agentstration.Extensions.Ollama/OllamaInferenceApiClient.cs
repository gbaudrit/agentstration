using Agentstration.Aep.Abstractions;
using OllamaSharp;
using OllamaSharp.Models;

namespace Agentstration.Extensions.Ollama;

internal sealed class OllamaInferenceApiClient(HttpClient client, OllamaToolLog? log) : OllamaApiClient(client)
{
    internal OllamaToolTrace? BeginTrace(AepChatRequest request, bool streaming) =>
        log is null ? null : new OllamaToolTrace(log, request, streaming);

    protected override async Task<HttpResponseMessage> SendToOllamaAsync(
        HttpRequestMessage requestMessage,
        OllamaRequest? ollamaRequest,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        var trace = log?.Current.Value;
        if (trace is not null) await trace.ReadRequestAsync(requestMessage.Content, cancellationToken);
        var response = await base.SendToOllamaAsync(requestMessage, ollamaRequest, completionOption, cancellationToken);
        // OllamaSharp 5.4.30 reads streamed lines without a CancellationToken.
        // Closing the response aborts those reads as well. The provider owns this
        // per-inference linked token source and disposes it when inference ends,
        // releasing the registration even after a successful response.
        cancellationToken.Register(static state => ((HttpResponseMessage)state!).Dispose(), response);
        if (trace is not null)
        {
            var owner = response.Content;
            var source = await owner.ReadAsStreamAsync(cancellationToken);
            response.Content = new StreamContent(new OllamaDiagnosticStream(source, owner, trace));
        }
        return response;
    }
}
