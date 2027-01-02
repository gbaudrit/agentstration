using System.Text.Json;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Runtime;

/// <summary>Verifies replay safety from authority-owned evidence for a specific Tool and effective request.</summary>
public interface IDeferredToolReplayVerifier
{
    ValueTask<bool> CanReplayAsync(RuntimeExecutionToolMaterial tool, JsonElement arguments, bool resolvedContinuation, CancellationToken cancellationToken);
}

internal sealed class KnowledgeSnapshotReplayVerifier(ToolDefinitionService toolDefinitions) : IDeferredToolReplayVerifier
{
    public async ValueTask<bool> CanReplayAsync(RuntimeExecutionToolMaterial tool, JsonElement arguments,
        bool resolvedContinuation, CancellationToken cancellationToken)
    {
        if (resolvedContinuation)
        {
            // The admitted release bypasses acquisition preparation. The exact Query reopens its
            // protected selection, checks current grants and reads the retained snapshot again.
            return RuntimeToolContinuations.IsKnowledgeQuery(tool)
                && tool is
                {
                    ProviderId: AgentstrationToolProvider.Name, Uid: not null, Generation: not null,
                    KnowledgeDataSource: { Operation: "query", SnapshotRelease: not null }
                };
        }

        if (tool.ProviderId != AgentstrationToolProvider.Name
            || tool is not { ExternalId: { } externalId, ScopeRef: { } owner }
            || arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("snapshotId", out var snapshot) || snapshot.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(snapshot.GetString()) || arguments.TryGetProperty("cursor", out _)
            || arguments.TryGetProperty("preparationId", out _))
            return false;

        var publication = (await toolDefinitions.GetPublicationAsync(externalId, tool.Namespace, owner, cancellationToken))?.Value;
        return publication is
        {
            Definition: RelayToolDefinitionProperties { InputEnvelope: "request" } relay,
            Source:
            {
                Tool: { ScopeRef: { Kind: ResourceScopeKind.Instance }, Definition.ExternalId: { } target },
                Provider.Definition.Mcp.Internal: true
            }
        }
            && target == KnowledgeAccessSchemas.ToolName(KnowledgeSourceOperation.StructuredQuery)
            && relay.Bindings.All(binding => binding is LiteralToolArgumentBinding
                && binding.Path is "/source" or "/request/profile" or "/request/contribution");
    }
}
