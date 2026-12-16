using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.TestFixtures.McpStdio;

public static class Program
{
    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<EchoTools>();
        using var host = builder.Build();
        await host.RunAsync();
    }
}

[McpServerToolType]
public sealed class EchoTools
{
    [McpServerTool(Name = "echo_message", UseStructuredContent = true)]
    public static EchoResult EchoMessage(string text, IProgress<ProgressNotificationValue> progress,
        RequestContext<CallToolRequestParams> request)
    {
        progress.Report(new() { Progress = 1, Total = 1, Message = "Echo ready" });
        return new(text, request.Params?.Meta?["progressToken"] is not null);
    }
}

public sealed record EchoResult(string Text, bool ProgressRequested);
