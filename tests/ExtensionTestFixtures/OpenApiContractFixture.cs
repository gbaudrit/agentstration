using System.Net;
using System.Text;
using Agentstration.Extensions.OpenApi;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Agentstration.Extensions.OpenApi.Tests;

public sealed partial class OpenApiExtensionTests
{
    private const string AcquisitionContract = """
        {"openapi":"3.1.0","info":{"title":"Items","version":"1"},"paths":{
          "/items":{"get":{"operationId":"getItems","parameters":[{"in":"query","name":"dataset","required":true,"schema":{"type":"string"}}],
            "responses":{"200":{"description":"OK","content":{"application/json":{"schema":{"type":"object"}}}}}},
            "post":{"operationId":"postItems","responses":{"200":{"description":"OK"}}}}
        }}
        """;

    private const string JsonContract = """
        {
          "openapi": "3.0.3",
          "info": { "title": "Orders", "version": "1.0" },
          "servers": [{ "url": "https://api.example.test" }],
          "paths": {
            "/orders/{id}": {
              "get": {
                "operationId": "getOrder",
                "summary": "Get one order",
                "parameters": [{ "name": "id", "in": "path", "required": true, "schema": { "type": "string" } }],
                "responses": { "200": { "description": "OK" } }
              }
            }
          }
        }
        """;

    private static OpenApiContractParser Parser(OpenApiOptions? options = null) => new(Options.Create(options ?? DefaultOptions()));

    private static OpenApiService Service(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        Dictionary<string, OpenApiCredentialOptions>? credentials = null,
        Action<OpenApiOptions>? configure = null)
    {
        var settings = DefaultOptions() with { Credentials = credentials ?? new(StringComparer.Ordinal) };
        configure?.Invoke(settings);
        var configured = Options.Create(settings);
        var policy = new OpenApiDestinationPolicy(configured, new Resolver(IPAddress.Parse("8.8.8.8")));
        return new(new HttpClient(new Handler(handler)), policy, new(configured), configured, NullLogger<OpenApiService>.Instance);
    }

    private static OpenApiOptions DefaultOptions() => new()
    {
        AllowedDomains = ["example.test"],
        AllowedPorts = [443],
        AllowPrivateAddresses = true
    };

    private static HttpResponseMessage Response(string value, string mediaType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, mediaType) };
        return response;
    }

    private static HttpRequestMessage Clone(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var header in request.Headers) clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return clone;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request, cancellationToken);
    }

    private sealed class Resolver(IPAddress address) : IOpenApiAddressResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>([address]);
    }
}
