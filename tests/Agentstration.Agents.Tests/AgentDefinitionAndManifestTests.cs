using System.Text.Json;
using Agentstration.Agents;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Agents.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class AgentDefinitionAndManifestTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public void AgentResourceSerializesWithCanonicalEnvelopeAndStructuredReferences()
    {
        var resource = Agent("assistant") with
        {
            Metadata = new ResourceMetadata
            {
                Name = "assistant",
                Tags = new Dictionary<string, string> { ["team"] = "platform" },
                Annotations = new Dictionary<string, string> { ["owner"] = "engineering" }
            }
        };

        var json = JsonSerializer.Serialize(resource, JsonOptions);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.AreEqual(ResourceApiVersions.CoreV1, root.GetProperty("apiVersion").GetString());
        Assert.AreEqual(AgentResourceKinds.Agent, root.GetProperty("kind").GetString());
        Assert.AreEqual("assistant", root.GetProperty("metadata").GetProperty("name").GetString());
        Assert.AreEqual("platform", root.GetProperty("metadata").GetProperty("tags").GetProperty("team").GetString());
        Assert.AreEqual("engineering", root.GetProperty("metadata").GetProperty("annotations").GetProperty("owner").GetString());
        Assert.AreEqual("reasoning-default", root.GetProperty("definition").GetProperty("modelProfile").GetProperty("name").GetString());
        Assert.AreEqual("maf-builtin", root.GetProperty("definition").GetProperty("runtimeProfile").GetProperty("name").GetString());
        Assert.AreEqual("default", root.GetProperty("definition").GetProperty("runtimeProfile").GetProperty("namespace").GetString());
        Assert.IsFalse(root.TryGetProperty("id", out _));
        Assert.IsFalse(root.TryGetProperty("type", out _));
        Assert.IsFalse(root.TryGetProperty("resourceGroup", out _));
        Assert.IsFalse(root.TryGetProperty("location", out _));
        Assert.IsFalse(root.TryGetProperty("properties", out _));
    }

    [TestMethod]
    public void AgentResourceRoundTripsThroughCanonicalYaml()
    {
        var expected = Agent("assistant") with
        {
            Uid = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Metadata = new ResourceMetadata
            {
                Name = "assistant",
                Tags = new Dictionary<string, string> { ["tier"] = "internal" },
                Annotations = new Dictionary<string, string> { ["description"] = "YAML test" }
            }
        };

        var yaml = ResourceManifestSerializer.ToYaml(expected);
        var actual = ResourceManifestSerializer.FromYaml<AgentResource>(yaml);

        StringAssert.Contains(yaml, "apiVersion: agentstration.io/v1");
        StringAssert.Contains(yaml, "definition:");
        Assert.AreEqual(expected.Uid, actual.Uid);
        Assert.AreEqual(expected.Metadata.Name, actual.Metadata.Name);
        Assert.AreEqual("reasoning-default", actual.Definition.ModelProfile.Name);
        Assert.AreEqual("maf-builtin", actual.Definition.RuntimeProfile.Name);
        Assert.AreEqual(ResourceNamespace.Default, actual.Definition.RuntimeProfile.Namespace);
        Assert.AreEqual("internal", actual.Metadata.Tags["tier"]);
    }

    [TestMethod]
    public void FieldPreferencesAreRevisionedAndScopedToOneBinding()
    {
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"rows":{"type":"array","items":{"type":"object","properties":{
                "customer/id~":{"type":["string","null"],"x-agentstration.presentation":"reference"},
                "count":{"type":"integer"}}}}}}
            """);
        var tool = new RuntimeExecutionToolMaterial("lookup", ResourceNamespace.Default, "lookup", null,
            schema, schema, false, null, null, null);
        const string field = "/rows/*/customer~1id~0";
        var compiler = new AgentDefinitionCompiler();
        var agent = Agent("assistant");
        var baseline = agent with { Definition = agent.Definition with { Tools = [new("lookup")] } };
        var original = compiler.Compile(baseline, LocalSpec());
        var changed = compiler.Compile(baseline with
        {
            Definition = baseline.Definition with { ToolPresentations = [new("lookup", field, "value")] }
        }, LocalSpec());
        Assert.AreNotEqual(original.DefinitionHash, changed.DefinitionHash);
        Assert.IsEmpty(original.ToolPresentations);
        var bound = tool with
        {
            ReferencePresentationPreference = changed.ToolPresentations.ToDictionary(
            item => item.Path, item => item.Preference, StringComparer.Ordinal)
        };
        const string jsonPath = "/rows/2/customer~1id~0";
        Assert.AreEqual(("reference", "auto"), ReferencePresentationSchema.Resolve(tool, jsonPath));
        Assert.AreEqual(("reference", "value"), ReferencePresentationSchema.Resolve(bound, jsonPath));
        Assert.AreEqual(("auto", "auto"), ReferencePresentationSchema.Resolve(bound, "/rows/2/count"));
        Assert.AreEqual(("auto", "auto"), ReferencePresentationSchema.Resolve(bound, "/rows/invalid/customer~1id~0"));
        Assert.DoesNotContain("ReferencePresentationPreference", JsonSerializer.Serialize(bound));
    }

    [TestMethod]
    public void OnlyAnAcceptingDestinationRelaxesItsIntermediateContract()
    {
        var business = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{
                "approved":{"type":"string","format":"uri","maxLength":5,"pattern":"https:","x-agentstration.acceptReference":true},
                "other":{"type":"string","format":"uri","x-agentstration.presentation":"reference"}}}
            """);
        var copy = ReferencePresentationSchema.Intermediate(business).GetProperty("properties");
        Assert.IsFalse(copy.GetProperty("approved").TryGetProperty("format", out _));
        Assert.IsFalse(copy.GetProperty("approved").TryGetProperty("maxLength", out _));
        Assert.IsFalse(copy.GetProperty("approved").TryGetProperty("pattern", out _));
        Assert.IsTrue(copy.GetProperty("other").TryGetProperty("format", out _));
        Assert.IsTrue(business.GetProperty("properties").GetProperty("approved").TryGetProperty("pattern", out _));
    }

    [TestMethod]
    public void CompilerIsDeterministicAndOrdersLogicalToolNames()
    {
        var compiler = new AgentDefinitionCompiler();
        var agent = Agent("assistant") with
        {
            Uid = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Generation = 3,
            Metadata = new ResourceMetadata
            {
                Name = "assistant",
                Namespace = new ResourceNamespace("agentstration.sample-pack")
            },
            Definition = Agent("assistant").Definition with
            {
                Instructions = "  Answer carefully.\r\nUse sources.  ",
                Tools = [new("zeta"), new("alpha"), new("alpha")]
            }
        };
        var spec = LocalSpec();

        var first = compiler.Compile(agent, spec);
        var second = compiler.Compile(agent, spec);

        Assert.AreEqual(first.DefinitionHash, second.DefinitionHash);
        Assert.AreEqual("Answer carefully.\nUse sources.", first.EffectiveInstructions);
        CollectionAssert.AreEqual(new[] { "agentstration.sample-pack/alpha", "agentstration.sample-pack/zeta" }, first.EffectiveToolNames.ToArray());
        Assert.AreEqual("reasoning-default", first.ModelProfileName);
        Assert.AreEqual(new ResourceNamespace("agentstration.sample-pack"), first.ModelProfileNamespace);
        Assert.AreEqual("maf-builtin", first.RuntimeProfileName);
        Assert.AreEqual(ResourceNamespace.Default, first.RuntimeProfileNamespace);
    }

    [TestMethod]
    public void CompilerIncludesEffectiveInvocationContractsInImmutableRevision()
    {
        var compiler = new AgentDefinitionCompiler();
        var input = JsonSerializer.SerializeToElement(new { type = "object", properties = new { prompt = new { type = "string" } } });
        var output = JsonSerializer.SerializeToElement(new { type = "object", properties = new { answer = new { type = "string" } } });
        var agent = Agent("contract-agent") with
        {
            Uid = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Generation = 2,
            Definition = Agent("contract-agent").Definition with
            {
                InputSchema = input,
                InputSchemaBinding = new SchemaBinding
                {
                    Reference = new() { Name = "agent-input", Version = "1.0.0" }
                },
                OutputSchema = output
            }
        };

        var resolved = compiler.Compile(agent, LocalSpec());
        var withoutContract = compiler.Compile(agent with
        {
            Definition = agent.Definition with
            {
                InputSchema = null,
                InputSchemaBinding = null,
                OutputSchema = null
            }
        }, LocalSpec());

        Assert.AreEqual("string", resolved.InputSchema?.GetProperty("properties").GetProperty("prompt").GetProperty("type").GetString());
        Assert.AreEqual("string", resolved.OutputSchema?.GetProperty("properties").GetProperty("answer").GetProperty("type").GetString());
        Assert.AreNotEqual(withoutContract.DefinitionHash, resolved.DefinitionHash);
    }

    [TestMethod]
    public void KnowledgeSelectionIsPinnedInTheAgentRevision()
    {
        var compiler = new AgentDefinitionCompiler();
        var agent = Agent("assistant");
        var binding = new RuntimeBoundResourceReference(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, "KnowledgeBinding", "support"), Guid.NewGuid());
        var requirement = new RuntimeKnowledgeRequirement("support", true, binding, ToolOfferDigest: "sha256:example",
            Operations: [new(Guid.NewGuid(), "recall")], ContextProviders: ["sha256:context"]);
        var configured = agent with { Definition = agent.Definition with { Knowledge = [requirement], Tools = [new("independent")] } };
        var revision = compiler.Compile(configured, LocalSpec());
        var changed = compiler.Compile(configured with
        { Definition = configured.Definition with { Knowledge = [requirement with { ContextProviders = [] }] } }, LocalSpec());
        Assert.AreEqual(requirement, revision.Knowledge.Single());
        Assert.AreNotEqual(revision.DefinitionHash, changed.DefinitionHash);
        Assert.AreEqual("independent", revision.EffectiveToolNames.Single());
        Assert.AreEqual(requirement, RuntimeAgentDefinitionMapper.ToExecutable(revision).KnowledgeRequirements.Single());
    }

    private static AgentResource Agent(string name) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = AgentResourceKinds.Agent,
        Metadata = new ResourceMetadata { Name = name },
        Definition = new AgentProperties
        {
            DisplayName = name,
            Description = "A test agent",
            Instructions = "Answer carefully.",
            ModelProfile = new ResourceReference("reasoning-default")
        }
    };

    private static AgentDeploymentSpec LocalSpec() => new()
    {
        Environment = "local",
        RuntimeProfileName = "maf-builtin",
        HostingMode = AgentHostingMode.InProcess
    };
}
