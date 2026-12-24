using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Knowledge;

// One Core identity for all direct bindings. Only protected admission can supply the source.
internal sealed class KnowledgeAcquireTool : IInternalMcpToolHandler
{
    internal static readonly InternalMcpToolDefinition Acquire = new("knowledge.acquire", "Acquire Knowledge",
        "Run the bound Data Source acquisition and report the number of artifacts produced.",
        JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{},"additionalProperties":false}"""),
        JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","additionalProperties":false,"required":["status","artifactCount"],
              "properties":{"status":{"type":"string","enum":["succeeded"]},"artifactCount":{"type":"integer","minimum":0}}}
            """), ExposeThroughMcp: false);

    public InternalMcpToolDefinition Definition => Acquire;

    public Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken cancellationToken) =>
        throw new ToolDefinitionInvocationException("knowledge_binding_required", "This acquisition requires an admitted Knowledge binding.");

    internal static bool Matches(ToolResource tool) =>
        tool.Governance.ManagedBy is { Kind: ResourceManagementAuthorityKind.Core, Reference: "tools.internal-mcp" }
        && tool.Name == AgentstrationToolProvider.ToolResourceName(Acquire.Name) && tool.Namespace == ResourceNamespace.Default
        && tool.Definition is { Enabled: true, Discovery.Available: true, Schema: { Output: { } output } schema }
        && tool.Definition.ExternalId == Acquire.Name
        && tool.Definition.Provider == new ResourceReference(AgentstrationToolProvider.Name, tool.ScopeRef, ResourceNamespace.Default)
        && JsonElement.DeepEquals(schema.Input, Acquire.InputSchema) && JsonElement.DeepEquals(output, Acquire.OutputSchema!.Value);
}
