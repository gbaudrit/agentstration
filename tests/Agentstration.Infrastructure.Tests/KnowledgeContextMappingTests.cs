using System.Text.Json;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class KnowledgeContextMappingTests
{
    [TestMethod]
    public void RequiredContextUsesOneBoundedDeclaredOutput()
    {
        var definition = new KnowledgeContextProviderDefinition("notes", Guid.NewGuid(), new("recall"), Json("""{"query":"important"}"""),
            "/match/text", 8);
        var input = Json("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"],"additionalProperties":false}""");
        var output = Json("""{"type":"object","properties":{"match":{"type":"object","properties":{"text":{"type":"string"}}}}}""");
        KnowledgeContextProviderService.ValidateMappings(definition, input, output);
        Assert.AreEqual("incident", KnowledgeContextProviderService.Project(definition, Json("""{"match":{"text":"incident"}}""")));
        Assert.ThrowsExactly<KnowledgeProjectionException>(() =>
            KnowledgeContextProviderService.Project(definition, Json("""{"match":{"text":"too much text"}}""")));
        Assert.ThrowsExactly<KnowledgeProjectionException>(() => KnowledgeContextProviderService.Project(definition, Json("{}")));
        Assert.ThrowsExactly<KnowledgeProjectionException>(() => KnowledgeContextProviderService.ValidateMappings(
            definition with { Arguments = Json("""{"query":"a","storeUid":"external"}""") }, input, output));
    }

    [TestMethod]
    public void ProtectedMaterialCannotEnterPreparedContext()
    {
        var definition = new KnowledgeContextProviderDefinition("notes", Guid.NewGuid(), new("recall"), Json("{}"), "/match", 250);
        Assert.ThrowsExactly<KnowledgeProjectionException>(() => KnowledgeContextProviderService.Project(definition,
            Json("""{"match":[{"text":"incident","locator":"provider reference"}]}""")));
        var output = Json("""{"type":"object","properties":{"match":{"type":"object","properties":{"locator":{"type":"string"}}}}}""");
        Assert.ThrowsExactly<KnowledgeProjectionException>(() => KnowledgeContextProviderService.ValidateMappings(
            definition with { OutputPointer = "/match/locator" }, Json("""{"type":"object"}"""), output));
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
