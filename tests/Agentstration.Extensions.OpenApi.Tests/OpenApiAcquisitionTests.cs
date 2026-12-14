using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Agentstration.Extensions.OpenApi;
using Agentstration.Schemas;

namespace Agentstration.Extensions.OpenApi.Tests;

public sealed partial class OpenApiExtensionTests
{
    [TestMethod]
    [TestCategory("Component")]
    [DataRow("{}")]
    [DataRow("{\"type\":\"any\"}")]
    public async Task DiscoveryProjectsUnconstrainedRecordFieldsWithoutLosingDeclaredStructureOrEvidence(string additionalProperties)
    {
        var contract = RecordContract(additionalProperties);
        var discovery = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "open-records", default);
        var operation = discovery.Operations.Single();
        Assert.IsFalse(discovery.Diagnostics.Any(d => d.Code == "openapi_acquisition_schema_unsupported"));
        Assert.AreEqual(additionalProperties.Contains("any", StringComparison.Ordinal),
            discovery.Diagnostics.Any(d => d.Code == "openapi_compatibility_type_any"));
        var input = operation.Definition.GetProperty("inputSchema");
        Assert.AreEqual("dataset_id", input.GetProperty("properties").GetProperty("path").GetProperty("required")[0].GetString());
        Assert.AreEqual(100, input.GetProperty("properties").GetProperty("query").GetProperty("properties").GetProperty("limit").GetProperty("maximum").GetInt32());
        var output = operation.Definition.GetProperty("outputSchema");
        Assert.AreEqual("integer", output.GetProperty("properties").GetProperty("total_count").GetProperty("type").GetString());
        var record = output.GetProperty("properties").GetProperty("results").GetProperty("items");
        Assert.AreEqual("object", record.GetProperty("type").GetString());
        Assert.AreEqual("string", record.GetProperty("properties").GetProperty("_id").GetProperty("type").GetString());
        Assert.AreEqual("date-time", record.GetProperty("properties").GetProperty("_timestamp").GetProperty("format").GetString());
        var size = record.GetProperty("properties").GetProperty("_size");
        Assert.IsFalse(size.TryGetProperty("format", out _));
        Assert.AreEqual((decimal)long.MinValue, size.GetProperty("minimum").GetDecimal());
        Assert.AreEqual((decimal)long.MaxValue, size.GetProperty("maximum").GetDecimal());
        Assert.AreEqual(JsonValueKind.True, record.GetProperty("additionalProperties").ValueKind);
        var outputContract = DataContracts.Declared(output, "records");
        DataContracts.Validate(outputContract, JsonSerializer.Deserialize<JsonElement>("""
            {"total_count":1,"results":[{"_id":"synthetic","_timestamp":"2026-11-16T12:00:00Z","_size":42,
              "title":"Alert","nested":{"flag":true},"tags":[1,null]}]}
            """), "records");
        foreach (var invalid in new[] { """{"total_count":"invalid","results":[]}""",
            """{"results":[{"_timestamp":"invalid"}]}""", """{"results":[{"_size":9223372036854775808}]}""" })
            Assert.Throws<DataContractException>(() => DataContracts.Validate(outputContract, JsonSerializer.Deserialize<JsonElement>(invalid), "records"));
        var evidence = operation.Definition.GetProperty("responseShape").GetProperty("x-agentstration-response");
        Assert.AreEqual("#/components/schemas/records", evidence.GetProperty("nativeDefinition").GetProperty("$ref").GetString());
        var parsed = Parser().Parse(contract, "application/json", new("https://origin.example.test/openapi.json"));
        Assert.AreEqual(parsed.Descriptor.Sha256, evidence.GetProperty("contractDigest").GetString());
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(additionalProperties),
            parsed.Document["components"]?["schemas"]?["record"]?["additionalProperties"]));
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("{\"type\":\"string\"}")]
    [DataRow("{\"type\":\"any\",\"maxLength\":3}")]
    [DataRow("{\"type\":\"any\",\"enum\":[\"fixed\"]}")]
    public async Task DiscoveryDoesNotDropConstraintsOnAdditionalRecordFields(string additionalProperties)
    {
        var contract = RecordContract(additionalProperties);
        var discovery = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "constrained-records", default);
        Assert.Contains("openapi_acquisition_schema_unsupported", discovery.Diagnostics.Select(d => d.Code));
        Assert.IsFalse(discovery.Operations.Single().Definition.TryGetProperty("outputSchema", out _));
    }

    // Synthetic contract reproducing Opendatasoft's referenced records and legacy open-field declaration.

    private static string RecordContract(string additionalProperties) => """
        {"openapi":"3.0.3","info":{"title":"Records","version":"1"},"paths":{
          "/datasets/{dataset_id}/records":{"get":{"operationId":"getRecords","parameters":[
            {"name":"dataset_id","in":"path","required":true,"schema":{"type":"string"}},
            {"name":"limit","in":"query","schema":{"type":"integer","minimum":-1,"maximum":100,"default":10}}],
            "responses":{"200":{"description":"Records","content":{"application/json; charset=utf-8":{
              "schema":{"$ref":"#/components/schemas/records"}}}}}}}},
          "components":{"schemas":{
            "records":{"type":"object","properties":{"total_count":{"type":"integer"},
              "results":{"type":"array","items":{"$ref":"#/components/schemas/record"}}}},
            "record":{"type":"object","properties":{"_id":{"type":"string"},"_timestamp":{"type":"string","format":"dateTime"},
              "_size":{"type":"integer","format":"int64"}},"additionalProperties":ADDITIONAL}}}}
        """.Replace("ADDITIONAL", additionalProperties, StringComparison.Ordinal);

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("int32", -2147483648L, 2147483647L)]
    [DataRow("int64", long.MinValue, long.MaxValue)]
    public async Task DiscoveryPreservesIntegerFormatBoundsAndStricterDeclaredLimits(string format, long minimum, long maximum)
    {
        var contract = AcquisitionContract.Replace("{\"type\":\"object\"}",
            "{\"type\":\"integer\",\"format\":\"" + format + "\"}", StringComparison.Ordinal);
        await VerifyAsync(contract, minimum, maximum);
        await VerifyAsync(contract.Replace("\"type\":\"integer\"", "\"minimum\":0,\"maximum\":10,\"type\":\"integer\"", StringComparison.Ordinal), 0, 10);

        async Task VerifyAsync(string source, long expectedMinimum, long expectedMaximum)
        {
            var discovery = await Service((_, _) => Task.FromResult(Response(source, "application/json")))
                .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "integer-width", default);
            var output = discovery.Operations.Single(o => o.Definition.GetProperty("operationId").GetString() == "getItems").Definition.GetProperty("outputSchema");
            Assert.AreEqual((decimal)expectedMinimum, output.GetProperty("minimum").GetDecimal());
            Assert.AreEqual((decimal)expectedMaximum, output.GetProperty("maximum").GetDecimal());
            var resolved = DataContracts.Declared(output, "integer-width");
            DataContracts.Validate(resolved, JsonSerializer.SerializeToElement(expectedMaximum), "integer-width");
            Assert.Throws<DataContractException>(() => DataContracts.Validate(resolved, JsonSerializer.SerializeToElement((decimal)expectedMaximum + 1), "integer-width"));
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("{\"type\":\"string\",\"format\":\"uuid\"}")]
    [DataRow("{\"type\":\"string\",\"format\":\"int64\"}")]
    [DataRow("{\"type\":[\"integer\",\"null\"],\"format\":\"int64\"}")]
    public async Task DiscoveryDoesNotPublishUnenforceableFormatConstraints(string schema)
    {
        var contract = AcquisitionContract.Replace("{\"type\":\"object\"}", schema, StringComparison.Ordinal);
        var discovery = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "unsupported-format", default);
        Assert.Contains("openapi_acquisition_schema_unsupported", discovery.Diagnostics.Select(d => d.Code));
        Assert.IsFalse(discovery.Operations.Single(o => o.Definition.GetProperty("operationId").GetString() == "getItems").Definition.TryGetProperty("outputSchema", out _));
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("application/json; charset=utf-8", "200")]
    [DataRow("Application/JSON; charset=UTF-8", "200")]
    [DataRow("application/json; charset=utf-8", "default")]
    public async Task DiscoveryResolvesReferencedJsonResponseSchemasWithMediaTypeParameters(string mediaType, string status)
    {
        var contract = """
            {"openapi":"3.1.0","info":{"title":"Records","version":"1"},"paths":{"/items":{"get":{"operationId":"getItems",
            "responses":{"STATUS":{"description":"Records","content":{"MEDIA":{"schema":{"$ref":"#/components/schemas/records"}}}}}}}},
            "components":{"schemas":{"records":{"type":"object","properties":{"results":{"type":"array","items":{"type":"object"}}},"required":["results"]}}}}
            """.Replace("STATUS", status, StringComparison.Ordinal).Replace("MEDIA", mediaType, StringComparison.Ordinal);
        var discovery = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "json-charset", default);
        var operation = discovery.Operations.Single();
        var output = operation.Definition.GetProperty("outputSchema");
        Assert.AreEqual(JsonValueKind.String, output.GetProperty("type").ValueKind, output.GetRawText());
        Assert.AreEqual("object", output.GetProperty("type").GetString());
        Assert.AreEqual("array", output.GetProperty("properties").GetProperty("results").GetProperty("type").GetString());
        Assert.AreEqual("results", output.GetProperty("required")[0].GetString());
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("application/json; charset=utf-8")]
    [DataRow("Application/JSON")]
    public async Task DiscoveryPinsConflictingJsonRepresentationsAsDistinctChoicesWithoutDroppingSchemas(string otherMedia)
    {
        var contract = AcquisitionContract.Replace("\"application/json\":{\"schema\":{\"type\":\"object\"}}",
            "\"application/json\":{\"schema\":{\"type\":\"object\"}},\"" + otherMedia + "\":{\"schema\":{\"type\":\"array\"}}", StringComparison.Ordinal);
        var discovery = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "ambiguous-json", default);
        var operations = discovery.Operations.Where(item => item.Definition.GetProperty("operationId").GetString() == "getItems").ToArray();
        Assert.HasCount(2, operations);
        Assert.AreEqual(2, operations.Select(item => item.ExternalId).Distinct(StringComparer.Ordinal).Count());
        foreach (var operation in operations)
        {
            var selected = operation.Definition.GetProperty("responseShape").GetProperty("x-agentstration-response");
            var media = selected.GetProperty("mediaType").GetString();
            Assert.AreEqual(media == "application/json" ? "object" : "array", operation.Definition.GetProperty("outputSchema").GetProperty("type").GetString());
            Assert.IsTrue(JsonElement.DeepEquals(selected.GetProperty("nativeDefinition"), operation.Definition.GetProperty("outputSchema")));
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ResponseCandidatesKeepDeclaredStructureAndExplicitStatusMediaChoicesWithoutInvocation()
    {
        const string contract = """
            {"openapi":"3.1.0","info":{"title":"Results","version":"1"},"paths":{"/items":{"get":{"operationId":"items",
            "responses":{"200":{"description":"OK","content":{"application/json":{"schema":{"type":"object",
            "properties":{"total_count":{"type":"integer"},"results":{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}}},"required":["total_count","results"]}}}},
            "206":{"description":"Partial","content":{"application/json":{"schema":{"type":"object"}}}},
            "default":{"description":"Other","content":{"application/problem+json":{"schema":{"type":"object"}}}}}}}}}
            """;
        var calls = 0;
        var service = Service((request, _) =>
        {
            Assert.AreEqual("/openapi.json", request.RequestUri!.AbsolutePath);
            calls++;
            return Task.FromResult(Response(contract, "application/json"));
        });
        var discovered = await service.DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "responses", default);
        Assert.AreEqual(1, calls);
        Assert.HasCount(3, discovered.Operations);
        Assert.AreEqual(3, discovered.Operations.Select(o => o.ExternalId).Distinct(StringComparer.Ordinal).Count());
        var full = discovered.Operations.Single(o => o.DisplayName.Contains("200", StringComparison.Ordinal));
        var evidence = full.Definition.GetProperty("responseShape").GetProperty("x-agentstration-response");
        Assert.AreEqual("200", evidence.GetProperty("status").GetString());
        Assert.AreEqual("application/json", evidence.GetProperty("mediaType").GetString());
        Assert.Contains("/responses/200/", evidence.GetProperty("schemaLocation").GetString()!);
        Assert.AreEqual(Parser().Parse(contract, "application/json", new("https://origin.example.test/openapi.json")).Descriptor.Sha256,
            evidence.GetProperty("contractDigest").GetString());
        Assert.IsTrue(evidence.GetProperty("nativeDefinition").GetProperty("properties").TryGetProperty("results", out _));
        Assert.AreEqual("name", full.Definition.GetProperty("outputSchema").GetProperty("properties")
            .GetProperty("results").GetProperty("items").GetProperty("required")[0].GetString());
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task IncompleteResponseSchemaRetainsAHonestDiagnostic()
    {
        var contract = AcquisitionContract.Replace("{\"type\":\"object\"}", "{}", StringComparison.Ordinal);
        var discovered = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "incomplete", default);
        Assert.Contains("openapi_response_schema_incomplete", discovered.Diagnostics.Select(d => d.Code));
        var operation = discovered.Operations.Single(o => o.Definition.GetProperty("operationId").GetString() == "getItems");
        Assert.AreEqual(JsonValueKind.Array, operation.Definition.GetProperty("outputSchema").GetProperty("type").ValueKind);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DiscoveryProjectsEffectiveSchemasAndReportsUnsupportedValidation(bool unsupported)
    {
        var contract = unsupported ? AcquisitionContract.Replace("{\"type\":\"object\"}", "{\"oneOf\":[{\"type\":\"object\"}]}", StringComparison.Ordinal) : AcquisitionContract;
        var discovery = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "schema", default);
        var operation = discovery.Operations.Single(item => item.Definition.GetProperty("operationId").GetString() == "getItems");
        if (unsupported)
        {
            Assert.IsFalse(operation.Definition.TryGetProperty("inputSchema", out _));
            Assert.Contains("openapi_acquisition_schema_unsupported", discovery.Diagnostics.Select(item => item.Code));
        }
        else
        {
            var input = operation.Definition.GetProperty("inputSchema");
            Assert.AreEqual("query", input.GetProperty("required")[0].GetString());
            var query = input.GetProperty("properties").GetProperty("query");
            Assert.AreEqual("dataset", query.GetProperty("required")[0].GetString());
            Assert.AreEqual("string", query.GetProperty("properties").GetProperty("dataset").GetProperty("type").GetString());
            Assert.AreEqual("object", operation.Definition.GetProperty("outputSchema").GetProperty("type").GetString());
        }
        var action = discovery.Operations.Single(item => item.Definition.GetProperty("operationId").GetString() == "postItems");
        Assert.IsFalse(action.Definition.TryGetProperty("inputSchema", out _));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DefaultResponseContractRemainsEffectiveForAcquisition()
    {
        var contract = AcquisitionContract.Replace("\"200\"", "\"default\"", StringComparison.Ordinal);
        var discovery = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "default-response", default);
        var selected = discovery.Operations.Single(item => item.Definition.GetProperty("operationId").GetString() == "getItems");
        Assert.AreEqual("object", selected.Definition.GetProperty("outputSchema").GetProperty("type").GetString());
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task InvocationPreservesDistinctCaseSensitiveQueryNames()
    {
        var contract = AcquisitionContract.Replace("\"parameters\":[", "\"parameters\":[{\"in\":\"query\",\"name\":\"Dataset\",\"schema\":{\"type\":\"string\"}},", StringComparison.Ordinal);
        var invoked = false;
        var service = Service((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/openapi.json") return Task.FromResult(Response(contract, "application/json"));
            Assert.Contains("dataset=alpha", request.RequestUri.Query);
            Assert.Contains("Dataset=beta", request.RequestUri.Query);
            invoked = true;
            return Task.FromResult(Response("{}", "application/json"));
        });
        var parsed = Parser().Parse(contract, "application/json", new("https://origin.example.test/openapi.json"));
        await service.InvokeAsync(new(parsed.Descriptor.Uri, parsed.Descriptor.Sha256, "https://origin.example.test", "getItems", "GET", "/items"),
            JsonSerializer.Deserialize<JsonElement>("""{"query":{"dataset":"alpha","Dataset":"beta"}}"""), null, null, 1, "query-case", default,
            connectionOrigin: new("https://origin.example.test"), requireReadOnly: true);
        Assert.IsTrue(invoked);
    }
}
