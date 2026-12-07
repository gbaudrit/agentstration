using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.Asc.Server;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;

namespace Asc.Samples.StructuredDocuments;

public sealed class StructuredSampleAccess
{
    public string Token { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public string Revision { get; set; } = "initial";
    public bool Enabled { get; set; } = true;
    public static AscStoreRef Store { get; } = new("sample", "documents", "1");
    public static JsonElement Schema => JsonSerializer.SerializeToElement(new { type = "object" });
    public static AscModelBinding ModelBinding { get; } = CreateModelBinding();

    private static AscModelBinding CreateModelBinding()
    {
        static AscModelDefinition Definition(string format, string dialect, JsonElement content) =>
            new(format, dialect, "1", AscStructuredEvidence.Digest(content), content);
        var model = Definition("json-schema", "2020-12", Schema);
        var source = Definition("json-schema", "2020-12", JsonSerializer.SerializeToElement(new
        {
            type = "object",
            required = new[] { "items" },
            properties = new { items = new { type = "array", items = new { type = "object" } } }
        }));
        var mapping = Definition("property-selection", "1", JsonSerializer.SerializeToElement(new
        {
            collection = "items",
            properties = new[] { "title" }
        }));
        return new(new("reference-space", "sample", "revision-a", model.Digest), "SampleRecords", model, source, mapping,
            MemoryDocumentProvider.ReferenceIngestion);
    }
    public AscDocumentPolicy Policy { get; set; } = new("sample", Put: true, Delete: true, Publish: true, QueryProfiles: [ODataDocumentProfile.Id]);
}

public static class StructuredProgram
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 100000);
        builder.Services.AddSingleton(TimeProvider.System); builder.Services.AddSingleton<StructuredSampleAccess>();
        builder.Services.AddSingleton<IAscDocumentProvider>(sp => new MemoryDocumentProvider(StructuredSampleAccess.Schema, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new AscDocumentServer((call, store, selection, ct) =>
        {
            ct.ThrowIfCancellationRequested(); var access = sp.GetRequiredService<StructuredSampleAccess>();
            AscValidation.Require(store == StructuredSampleAccess.Store && selection.Collection == access.Policy.Collection,
                "forbidden", "The sample target is not authorized.");
            AscValidation.Require(selection.Target is null || selection.Target == StructuredSampleAccess.ModelBinding.Target,
                "forbidden", "The adopted model or space is outside the sample target.");
            return ValueTask.FromResult(new AscDocumentBinding(store, access.Policy, sp.GetRequiredService<IAscDocumentProvider>(), (request, token) =>
            {
                token.ThrowIfCancellationRequested(); AscValidation.Require(access.Enabled, "forbidden", "Access was revoked.");
                return ValueTask.FromResult(new AscDocumentContext(store, selection, "sample-client", access.Revision, access.Policy));
            })
            {
                ModelBinding = selection.Target is null ? null : StructuredSampleAccess.ModelBinding
            });
        }, sp.GetRequiredService<TimeProvider>(), ingestionLimits: sp.GetService<AscStructuredIngestionLimits>()));
        builder.Services.AddMcpServer().WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .WithListToolsHandler((r, ct) => r.Services!.GetRequiredService<AscDocumentServer>().ListToolsAsync(r, ct))
            .WithCallToolHandler((r, ct) => r.Services!.GetRequiredService<AscDocumentServer>().CallToolAsync(r, ct));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.Authorization.ToString() != "Bearer " + app.Services.GetRequiredService<StructuredSampleAccess>().Token)
            { context.Response.StatusCode = 401; return; }
            await next(context);
        });
        app.MapMcp("/mcp"); await app.RunAsync();
    }
}
