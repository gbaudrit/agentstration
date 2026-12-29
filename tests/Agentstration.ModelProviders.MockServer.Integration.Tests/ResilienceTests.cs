using Agentstration.Aep.Client;
using Microsoft.Extensions.AI;
using MockServer.Client.Llm;
using MockServer.Client.Models;
using static Agentstration.ModelProviders.MockServerTests.MockServerFixture;
using Response = MockServer.Client.Models.HttpResponse;

namespace Agentstration.ModelProviders.MockServerTests;

public sealed partial class ProtocolTests
{
    [TestMethod]
    public async Task LocalAiReturns429WithoutRetryAndNextExplicitCallSucceeds()
    {
        var ct = TestContext.CancellationToken;
        var limited = JsonReply("POST", OpenAiChat, """{"error":{"message":"fixture quota"}}""");
        limited.HttpResponse!.StatusCode = 429;
        limited.Priority = 10;
        limited.Times = Times.Once();
        await Client.UpsertAsync(limited, Llm(OpenAiChat, Provider.OPENAI, Usage().WithText("after quota")));

        await using var extension = ExtensionHosts.LocalAiHost();
        using var http = extension.CreateClient();
        using var chat = ExtensionHosts.ChatClient(http, "localai");
        ChatMessage[] messages = [new(ChatRole.User, "quota request")];
        var error = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => chat.GetResponseAsync(messages, cancellationToken: ct));
        Assert.AreEqual("invalid_request", error.Code);
        await Client.VerifyAsync(Match("POST", OpenAiChat), VerificationTimes.ExactlyTimes(1));
        Assert.AreEqual("after quota", (await chat.GetResponseAsync(messages, cancellationToken: ct)).Text);
        await Client.VerifyAsync(Match("POST", OpenAiChat), VerificationTimes.ExactlyTimes(2));
    }

    [TestMethod]
    public async Task LocalAiReportsUnavailableForHttp500()
    {
        var ct = TestContext.CancellationToken;
        var broken = JsonReply("POST", OpenAiChat, """{"error":{"message":"fixture failure"}}""");
        broken.HttpResponse!.StatusCode = 500;
        await Client.UpsertAsync(broken);

        await using var extension = ExtensionHosts.LocalAiHost();
        using var http = extension.CreateClient();
        using var chat = ExtensionHosts.ChatClient(http, "localai");
        var error = await Assert.ThrowsExactlyAsync<AepProtocolException>(() =>
            chat.GetResponseAsync([new(ChatRole.User, "server failure")], cancellationToken: ct));
        Assert.AreEqual("provider_unavailable", error.Code);
        await Client.VerifyAsync(Match("POST", OpenAiChat), VerificationTimes.ExactlyTimes(1));
    }

    [TestMethod]
    [DataRow(true, "provider_timeout")]
    [DataRow(false, "request_failed")]
    public async Task OllamaRejectsTimeoutOrMalformedBody(bool timeout, string expectedCode)
    {
        var ct = TestContext.CancellationToken;
        var response = Response.Response().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("{");
        if (timeout) response.WithDelay(TimeUnit.MILLISECONDS, 3500);
        await Client.UpsertAsync(new Expectation { HttpRequest = Match("POST", OllamaChat), HttpResponse = response.Build() });

        await using var extension = ExtensionHosts.OllamaHost(timeout ? "00:00:02" : "00:00:15");
        using var http = extension.CreateClient();
        using var chat = ExtensionHosts.ChatClient(http, "ollama");
        var error = await Assert.ThrowsExactlyAsync<AepProtocolException>(() =>
            chat.GetResponseAsync([new(ChatRole.User, "failed Ollama request")], cancellationToken: ct));
        Assert.AreEqual(expectedCode, error.Code);
        await Client.VerifyAsync(Match("POST", OllamaChat), VerificationTimes.ExactlyTimes(1));
    }

    [TestMethod]
    public async Task TruncatedOpenAiStreamHasTextAndFailsAepTerminalValidation()
    {
        var ct = TestContext.CancellationToken;
        var truncated = Llm(OpenAiChat, Provider.OPENAI,
            Usage().Stream().WithText("one two three four five six seven eight nine ten")
                .WithStreamingPhysics(StreamingPhysics.Create().WithTokensPerSecond(80).WithSeed(41)));
        truncated.HttpLlmResponse!.Chaos = new { truncateMode = "MID_STREAM", truncateAtFraction = 0.6 };
        await Client.UpsertAsync(truncated);

        await using var extension = ExtensionHosts.LocalAiHost();
        using var http = extension.CreateClient();
        using var chat = ExtensionHosts.ChatClient(http, "localai");
        var text = new List<string>();
        var error = await Assert.ThrowsExactlyAsync<AepProtocolException>(async () =>
        {
            await foreach (var update in chat.GetStreamingResponseAsync([new(ChatRole.User, "truncated stream")], cancellationToken: ct))
                if (update.Text.Length > 0) text.Add(update.Text);
        });
        Assert.AreEqual("invalid_response", error.Code);
        Assert.IsNotEmpty(text);
        await Client.VerifyAsync(Match("POST", OpenAiChat), VerificationTimes.ExactlyTimes(1));
    }
}
