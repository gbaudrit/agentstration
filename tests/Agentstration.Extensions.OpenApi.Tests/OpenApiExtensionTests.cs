using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.OpenApi;
using Microsoft.Extensions.Options;

namespace Agentstration.Extensions.OpenApi.Tests;

[TestClass]
public sealed partial class OpenApiExtensionTests
{
    private const string YamlContract = """
        openapi: 3.1.0
        info:
          title: Catalog
          version: '1.0'
        paths:
          /items:
            post:
              operationId: createItem
              summary: Create item
              requestBody:
                required: true
                content:
                  application/json:
                    schema: { type: object }
              responses:
                '201': { description: Created }
        """;

    [TestMethod]
    [TestCategory("Unit")]
    public void ParserAcceptsOpenApi30JsonAnd31Yaml()
    {
        var parser = Parser();
        var json = parser.Parse(JsonContract, "application/json", new("https://origin.example.test/openapi.json"));
        var yaml = parser.Parse(YamlContract, "application/yaml", new("https://origin.example.test/openapi.yaml"));

        Assert.AreEqual("3.0.3", json.Descriptor.OpenApiVersion);
        Assert.IsTrue(json.Descriptor.Operations.Single().Eligible);
        Assert.IsTrue(json.Descriptor.Operations.Single().ReadOnly);
        Assert.AreEqual("3.1.0", yaml.Descriptor.OpenApiVersion);
        Assert.IsFalse(yaml.Descriptor.Operations.Single().ReadOnly);
        Assert.AreEqual("createItem", yaml.Descriptor.Operations.Single().OperationId);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ParserRetainsMissingAndDuplicateOperationIdsAsIneligible()
    {
        const string contract = """
            {"openapi":"3.1.0","info":{"title":"x","version":"1"},"paths":{
              "/a":{"get":{"operationId":"same","responses":{"200":{"description":"ok"}}}},
              "/b":{"get":{"operationId":"same","responses":{"200":{"description":"ok"}}}},
              "/c":{"get":{"responses":{"200":{"description":"ok"}}}}
            }}
            """;
        var operations = Parser().Parse(contract, "application/json", new("https://origin.example.test/openapi.json")).Descriptor.Operations;

        Assert.IsTrue(operations.All(value => !value.Eligible));
        Assert.HasCount(2, operations.Where(value => value.Diagnostics.Any(issue => issue.Code == "openapi_operation_id_duplicate")));
        Assert.HasCount(1, operations.Where(value => value.Diagnostics.Any(issue => issue.Code == "openapi_operation_id_required")));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ParserNormalizesLegacyAnyTypeOnlyForValidationAndReportsCompatibilityDiagnostic()
    {
        const string contract = """
            {"openapi":"3.0.3","info":{"title":"Legacy","version":"1"},"paths":{
              "/records":{"get":{"operationId":"getRecords","responses":{"200":{"description":"ok","content":{
                "application/json":{"schema":{"type":"object","additionalProperties":{"type":"any"}}}
              }}}}}
            }}
            """;

        var parsed = Parser().Parse(contract, "application/json", new("https://origin.example.test/openapi.json"));

        Assert.AreEqual(contract, parsed.Descriptor.Content);
        Assert.AreEqual("any", parsed.Document["paths"]?["/records"]?["get"]?["responses"]?["200"]?
            ["content"]?["application/json"]?["schema"]?["additionalProperties"]?["type"]?.GetValue<string>());
        Assert.IsTrue(parsed.Descriptor.Operations.Single().Eligible);
        Assert.HasCount(1, parsed.Descriptor.Diagnostics);
        Assert.AreEqual("openapi_compatibility_type_any", parsed.Descriptor.Diagnostics[0].Code);

        var discovery = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverAsync("https://origin.example.test", ["/openapi.json"], null, default);
        Assert.IsNotEmpty(discovery.Choices);
        Assert.IsTrue(discovery.Diagnostics.Any(value => value.Code == "openapi_compatibility_type_any"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ParserDoesNotNormalizeOtherInvalidSchemaTypes()
    {
        const string contract = """
            {"openapi":"3.0.3","info":{"title":"Invalid","version":"1"},"paths":{},
             "components":{"schemas":{"Value":{"type":"something-else"}}}}
            """;

        AssertCode("openapi_contract_invalid", contract);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ParserEnforcesReferencePolicyAndVersion()
    {
        AssertCode("openapi_version_unsupported", """{"openapi":"2.0","info":{"title":"x","version":"1"},"paths":{}}""");
        AssertCode("openapi_reference_unresolved", ContractWithSchema("#/components/schemas/Missing"));
        AssertCode("openapi_external_reference_denied", ContractWithSchema("other.yaml#/Thing"));
        AssertCode("openapi_reference_scheme_unsupported", ContractWithSchema("file:///tmp/schema.json"));
        AssertCode("openapi_reference_cycle", """
            {"openapi":"3.1.0","info":{"title":"x","version":"1"},"paths":{},"components":{"schemas":{
              "A":{"$ref":"#/components/schemas/B"},"B":{"$ref":"#/components/schemas/A"}
            }}}
            """);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DiscoveryChecksOnlyExplicitCandidatesAndReturnsExactContentAndHierarchicalChoices()
    {
        var requests = new List<Uri>();
        var service = Service((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return Task.FromResult(request.RequestUri!.AbsolutePath == "/openapi.json"
                ? Response(JsonContract, "application/json")
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var result = await service.DiscoverAsync("https://origin.example.test/", ["/missing", "/openapi.json"], "corr-1", default);

        Assert.HasCount(2, requests);
        Assert.HasCount(1, result.Contracts);
        Assert.AreEqual(JsonContract, result.Contracts[0].Content);
        Assert.AreEqual("corr-1", result.CorrelationId);
        var contract = result.Choices.Single(value => value.Metadata["kind"] == "contract");
        var operation = result.Choices.Single(value => value.Metadata["kind"] == "operation");
        Assert.IsFalse(contract.Eligible);
        Assert.IsTrue(operation.Eligible);
        Assert.AreEqual(contract.Id, operation.ParentId);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DiscoveryCanOmitContractDescriptorsForBoundedFlowEvents()
    {
        var service = Service((_, _) => Task.FromResult(Response(JsonContract, "application/json")));

        var result = await service.DiscoverAsync("https://origin.example.test", ["/openapi.json"],
            includeContracts: false, "corr-compact", default);

        Assert.IsEmpty(result.Contracts);
        Assert.IsNotEmpty(result.Choices);
        Assert.AreEqual("corr-compact", result.CorrelationId);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DiscoveryRejectsCrossOriginAndExcessCandidates()
    {
        var service = Service((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        var crossOrigin = await Assert.ThrowsAsync<OpenApiExtensionException>(() =>
            service.DiscoverAsync("https://origin.example.test/", ["https://outside.test/openapi.json"], null, default));
        Assert.AreEqual("openapi_candidate_invalid", crossOrigin.Code);
        var excessive = await Assert.ThrowsAsync<OpenApiExtensionException>(() =>
            service.DiscoverAsync("https://origin.example.test/", Enumerable.Range(0, 9).Select(value => $"/{value}.json").ToArray(), null, default));
        Assert.AreEqual("openapi_candidate_limit", excessive.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task InvocationRequiresExactDigestSelectorAndAppliesFixedBindingsAndCredential()
    {
        HttpRequestMessage? invoked = null;
        var service = Service((request, _) =>
        {
            if (request.RequestUri!.Host == "origin.example.test") return Task.FromResult(Response(JsonContract, "application/json"));
            invoked = Clone(request);
            return Task.FromResult(Response("{\"id\":\"42\"}", "application/json"));
        }, credentials: new Dictionary<string, OpenApiCredentialOptions>
        {
            ["orders"] = new() { Scheme = "Bearer", Name = "Authorization", Value = "secret-token", Location = "header" }
        });
        var parsed = Parser().Parse(JsonContract, "application/json", new("https://origin.example.test/openapi.json"));
        var selector = new OpenApiOperationSelector(parsed.Descriptor.Uri, parsed.Descriptor.Sha256,
            parsed.Descriptor.Servers.Single(), "getOrder", "GET", "/orders/{id}");
        var arguments = JsonSerializer.SerializeToElement(new { query = new { view = "full" } });
        var fixedBindings = new OpenApiFixedBindings(Path: new Dictionary<string, string> { ["id"] = "42" });

        var result = await service.InvokeAsync(selector, arguments, fixedBindings, "orders", 1, "corr-2", default);

        Assert.AreEqual(200, result.StatusCode);
        Assert.AreEqual("https://api.example.test/orders/42?view=full", invoked!.RequestUri!.AbsoluteUri);
        Assert.AreEqual("Bearer", invoked.Headers.Authorization!.Scheme);
        Assert.AreEqual("secret-token", invoked.Headers.Authorization.Parameter);
        Assert.AreEqual("corr-2", result.CorrelationId);
        Assert.IsFalse(JsonSerializer.Serialize(result).Contains("secret-token", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task InvocationRejectsDigestChangesAndFixedBindingOverrides()
    {
        var service = Service((request, _) => Task.FromResult(request.RequestUri!.Host == "origin.example.test"
            ? Response(JsonContract, "application/json") : Response("{}", "application/json")));
        var parsed = Parser().Parse(JsonContract, "application/json", new("https://origin.example.test/openapi.json"));
        var selector = new OpenApiOperationSelector(parsed.Descriptor.Uri, new string('0', 64),
            parsed.Descriptor.Servers.Single(), "getOrder", "GET", "/orders/{id}");
        var digest = await Assert.ThrowsAsync<OpenApiExtensionException>(() =>
            service.InvokeAsync(selector, JsonSerializer.SerializeToElement(new { }), null, null, 1, null, default));
        Assert.AreEqual("openapi_contract_digest_mismatch", digest.Code);

        selector = selector with { ContractDigest = parsed.Descriptor.Sha256 };
        var collision = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.InvokeAsync(selector,
            JsonSerializer.SerializeToElement(new { path = new { id = "caller" } }),
            new(Path: new Dictionary<string, string> { ["id"] = "fixed" }), null, 1, null, default));
        Assert.AreEqual("openapi_fixed_binding_override", collision.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task InvocationMapsRemoteFailuresAndBoundsPagination()
    {
        var contract = Parser().Parse(JsonContract, "application/json", new("https://origin.example.test/openapi.json"));
        var selector = new OpenApiOperationSelector(contract.Descriptor.Uri, contract.Descriptor.Sha256,
            contract.Descriptor.Servers.Single(), "getOrder", "GET", "/orders/{id}");
        var service = Service((request, _) =>
        {
            if (request.RequestUri!.Host == "origin.example.test") return Task.FromResult(Response(JsonContract, "application/json"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        });
        var failure = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.InvokeAsync(selector,
            JsonSerializer.SerializeToElement(new { path = new { id = "42" } }), null, null, 1, null, default));
        Assert.AreEqual("openapi_rate_limited", failure.Code);

        var page = 0;
        service = Service((request, _) =>
        {
            if (request.RequestUri!.Host == "origin.example.test") return Task.FromResult(Response(JsonContract, "application/json"));
            var response = Response("[]", "application/json");
            if (++page < 3) response.Headers.TryAddWithoutValidation("Link", $"</orders/42?page={page + 1}>; rel=\"next\"");
            return Task.FromResult(response);
        });
        var pagination = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.InvokeAsync(selector,
            JsonSerializer.SerializeToElement(new { path = new { id = "42" } }), null, null, 2, null, default));
        Assert.AreEqual("openapi_pagination_limit", pagination.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task InvocationEnforcesArgumentsResponseMediaSizeAndCancellation()
    {
        var contract = Parser().Parse(JsonContract, "application/json", new("https://origin.example.test/openapi.json"));
        var selector = new OpenApiOperationSelector(contract.Descriptor.Uri, contract.Descriptor.Sha256,
            contract.Descriptor.Servers.Single(), "getOrder", "GET", "/orders/{id}");
        var service = Service((request, _) => Task.FromResult(request.RequestUri!.Host == "origin.example.test"
            ? Response(JsonContract, "application/json") : Response("{}", "application/json")));
        var required = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.InvokeAsync(selector,
            JsonSerializer.SerializeToElement(new { }), null, null, 1, null, default));
        Assert.AreEqual("openapi_argument_required", required.Code);

        var writeContract = Parser().Parse(YamlContract, "application/yaml", new("https://origin.example.test/openapi.yaml"));
        var writeSelector = new OpenApiOperationSelector(writeContract.Descriptor.Uri, writeContract.Descriptor.Sha256,
            writeContract.Descriptor.Servers.Single(), "createItem", "POST", "/items");
        service = Service((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/openapi.yaml"
            ? Response(YamlContract, "application/yaml") : Response("{}", "application/json")));
        var body = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.InvokeAsync(writeSelector,
            JsonSerializer.SerializeToElement(new { }), null, null, 1, null, default));
        Assert.AreEqual("openapi_request_body_required", body.Code);

        service = Service((request, _) => Task.FromResult(request.RequestUri!.Host == "origin.example.test"
            ? Response(JsonContract, "application/json") : Response("html", "text/html")));
        var mediaType = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.InvokeAsync(selector,
            JsonSerializer.SerializeToElement(new { path = new { id = "42" } }), null, null, 1, null, default));
        Assert.AreEqual("openapi_response_content_type_denied", mediaType.Code);

        service = Service((request, _) => Task.FromResult(request.RequestUri!.Host == "origin.example.test"
            ? Response(JsonContract, "application/json") : Response(new string('x', 1_025), "text/plain")),
            configure: options => options.MaximumResponseBytes = 1_024);
        var size = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.InvokeAsync(selector,
            JsonSerializer.SerializeToElement(new { path = new { id = "42" } }), null, null, 1, null, default));
        Assert.AreEqual("openapi_response_too_large", size.Code);

        service = Service(async (request, token) =>
        {
            if (request.RequestUri!.Host == "origin.example.test") return Response(JsonContract, "application/json");
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Response("{}", "application/json");
        });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => service.InvokeAsync(selector,
            JsonSerializer.SerializeToElement(new { path = new { id = "42" } }), null, null, 1, null, cancellation.Token));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task InvocationMapsAuthenticationAuthorizationInvalidAndUnavailableFailures()
    {
        var contract = Parser().Parse(JsonContract, "application/json", new("https://origin.example.test/openapi.json"));
        var selector = new OpenApiOperationSelector(contract.Descriptor.Uri, contract.Descriptor.Sha256,
            contract.Descriptor.Servers.Single(), "getOrder", "GET", "/orders/{id}");
        var arguments = JsonSerializer.SerializeToElement(new { path = new { id = "42" } });
        foreach (var testCase in new[]
        {
            (HttpStatusCode.Unauthorized, "openapi_authentication_failed"),
            (HttpStatusCode.Forbidden, "openapi_authorization_failed"),
            (HttpStatusCode.BadRequest, "openapi_remote_response_invalid"),
            (HttpStatusCode.ServiceUnavailable, "openapi_remote_unavailable")
        })
        {
            var service = Service((request, _) => Task.FromResult(request.RequestUri!.Host == "origin.example.test"
                ? Response(JsonContract, "application/json") : new HttpResponseMessage(testCase.Item1)));
            var failure = await Assert.ThrowsAsync<OpenApiExtensionException>(() =>
                service.InvokeAsync(selector, arguments, null, null, 1, null, default));
            Assert.AreEqual(testCase.Item2, failure.Code);
        }

        var unavailable = Service((request, _) => request.RequestUri!.Host == "origin.example.test"
            ? Task.FromResult(Response(JsonContract, "application/json"))
            : Task.FromException<HttpResponseMessage>(new HttpRequestException("sensitive transport detail")));
        var exception = await Assert.ThrowsAsync<OpenApiExtensionException>(() =>
            unavailable.InvokeAsync(selector, arguments, null, null, 1, null, default));
        Assert.AreEqual("openapi_remote_unavailable", exception.Code);
        Assert.IsFalse(exception.Message.Contains("sensitive transport detail", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task DestinationPolicyRejectsPrivateAddresses()
    {
        var options = Options.Create(DefaultOptions() with { AllowPrivateAddresses = false });
        var policy = new OpenApiDestinationPolicy(options, new Resolver(IPAddress.Loopback));
        var exception = await Assert.ThrowsAsync<OpenApiExtensionException>(() => policy.ValidateAsync("https://origin.example.test", default));
        Assert.AreEqual("openapi_destination_denied", exception.Code);
    }

    private static string ContractWithSchema(string reference) => """
        {"openapi":"3.1.0","info":{"title":"x","version":"1"},"paths":{},"components":{"schemas":{"A":{"$ref":"__REFERENCE__"}}}}
        """.Replace("__REFERENCE__", reference, StringComparison.Ordinal);

    private static void AssertCode(string code, string contract)
    {
        var exception = Assert.Throws<OpenApiExtensionException>(() =>
            Parser().Parse(contract, "application/json", new("https://origin.example.test/openapi.json")));
        Assert.AreEqual(code, exception.Code);
    }
}
