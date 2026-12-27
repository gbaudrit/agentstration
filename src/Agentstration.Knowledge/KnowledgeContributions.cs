using Agentstration.Knowledge.Contracts;

namespace Agentstration.Knowledge;

/// <summary>Publication-owned attribution; business query arguments cannot create membership.</summary>
public static class KnowledgeContributions
{
    public static string? InputId(KnowledgeToolProposal tool)
    {
        var suffix = "." + KnowledgeAccessSchemas.Route(tool.Operation);
        return tool.Contribution is not null && tool.Route.Length > suffix.Length && tool.Route.EndsWith(suffix, StringComparison.Ordinal)
            ? tool.Route[..^suffix.Length] : null;
    }

    public static KnowledgeContributionSelection ForArtifact(Guid sourceUid,
        IReadOnlyList<KnowledgeProjectionInputEvidence> inputs, string artifactId)
    {
        var matches = inputs.Where(i => i.PreparedArtifacts.Any(a => a.ArtifactId == artifactId)).ToArray();
        return matches.Length == 1 ? new(matches[0].BindingName, matches[0].DataSourceUid) : new("derived", sourceUid);
    }

    // A Projection Flow can emit a derived inline document using an existing logical ID.
    // Only the unchanged prepared input (or its immutable durable identity) proves direct lineage.
    public static KnowledgeContributionSelection ForPublication(Guid sourceUid, KnowledgeProjectionResource projection,
        KnowledgeProjectionArtifact output)
    {
        if (projection.KnowledgeVersion is null) return ForArtifact(sourceUid, projection.Inputs, output.ArtifactId);
        var matches = projection.Inputs.SelectMany(input => input.PreparedArtifacts
            .Where(item => item.ArtifactId == output.ArtifactId).Select(item => (input, item))).Take(2).ToArray();
        if (matches is not [var prepared] || prepared.item.Kind != output.Kind
            || output.Kind == KnowledgeArtifactKind.Inline && (output.ContentBase64 is null
                || prepared.item.ContentBase64 != output.ContentBase64)) return new("derived", sourceUid);
        return new(prepared.input.BindingName, prepared.input.DataSourceUid);
    }

    public static KnowledgeContributionSelection? FromSnapshot(KnowledgeSnapshotResource snapshot, KnowledgeSnapshotArtifact artifact)
    {
        if (artifact.Contribution is not null) return artifact.Contribution;
        var id = artifact.Provenance.GetValueOrDefault("sourceArtifactId") ?? artifact.ArtifactId;
        var matches = snapshot.ProjectionInputs.Where(i => i.PreparedArtifacts.Any(a => a.ArtifactId == id)).ToArray();
        return matches.Length == 1 ? new(matches[0].BindingName, matches[0].DataSourceUid) : null;
    }
}
