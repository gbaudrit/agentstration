using System.Reflection;
using Agentstration.Aep.AspNetCore;
using Agentstration.Extensions.Ollama;
using Microsoft.Extensions.AI;
using OllamaSharp;

var builder = WebApplication.CreateBuilder(args);
var extensionVersion = typeof(OllamaAepModelProvider).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
    ?? throw new InvalidOperationException("The Ollama extension version is missing.");
var endpointText = builder.Configuration["Ollama:Endpoint"]
    ?? builder.Configuration.GetConnectionString("ollama")
    ?? "http://localhost:11434";
if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint))
    throw new InvalidOperationException("Ollama:Endpoint must be an absolute URL.");
var inferenceOptions = builder.Configuration.GetSection(OllamaInferenceOptions.SectionName).Get<OllamaInferenceOptions>() ?? new();
inferenceOptions.Validate();
builder.Services.AddSingleton(inferenceOptions);
var diagnostics = builder.Configuration.GetSection(OllamaToolLogOptions.Section).Get<OllamaToolLogOptions>() ?? new();
if (diagnostics.Enabled)
{
    builder.Services.AddSingleton(diagnostics);
    builder.Services.AddSingleton<OllamaToolLog>();
    builder.Services.AddHostedService(services => services.GetRequiredService<OllamaToolLog>());
}
builder.Services.AddSingleton(new OllamaExtensionOptions(endpoint));
builder.Services.AddHttpClient("ollama", client =>
{
    client.BaseAddress = endpoint;
    client.Timeout = TimeSpan.FromSeconds(90);
});
builder.Services.AddSingleton<OllamaApiClient>(services => new OllamaApiClient(services.GetRequiredService<IHttpClientFactory>().CreateClient("ollama")));
builder.Services.AddHttpClient(OllamaInferenceOptions.HttpClientName, client =>
{
    client.BaseAddress = endpoint;
    client.Timeout = inferenceOptions.Timeout;
});
builder.Services.AddSingleton<IChatClient>(services => new OllamaInferenceApiClient(
    services.GetRequiredService<IHttpClientFactory>().CreateClient(OllamaInferenceOptions.HttpClientName),
    services.GetService<OllamaToolLog>()));
builder.Services.AddAgentstrationAep(options =>
{
    options.Extension = new(
        "Agentstration.Extensions.Ollama",
        "Ollama",
        extensionVersion,
        "Agentstration AEP model-provider extension for Ollama.");
    options.OptionSets.Add(OllamaOptionContracts.ModelProfile);
})
    .AddModelProvider<OllamaAepModelProvider>();
builder.Services.AddAepEnrollmentAuthentication(builder.Configuration);

var app = builder.Build();
app.MapAgentstrationAep();
await app.RunAsync();

public partial class Program;
