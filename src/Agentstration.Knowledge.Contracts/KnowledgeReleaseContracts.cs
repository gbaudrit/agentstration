using System.Text.Json.Serialization;
using Agentstration.DataSources.Contracts;

namespace Agentstration.Knowledge.Contracts;

/// <summary>A portable release describes logical operations. It never contains a local Store or Snapshot locator.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record KnowledgeReleaseManifest(IReadOnlyList<KnowledgeReleaseOperation> Operations);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record KnowledgeReleaseOperation(string Unit, string Query, string QueryVersion, string DefinitionDigest,
    string ContractDigest, string ModelDigest, IReadOnlyList<DataSourceQueryField> Fields, IReadOnlyList<string> Members,
    bool Current, bool Exact, IReadOnlyList<KnowledgeReleaseTool> Tools)
{
    public bool Discovery { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record KnowledgeReleaseTool(string Name, string Version, string ContractDigest, bool Current, bool Exact, bool Fixed = false)
{
    public bool Discovery { get; init; }
}

/// <summary>Local component evidence retained exclusively in the immutable publication.</summary>
public sealed record KnowledgeReleaseComponent(string Unit, string Query, Guid QueryUid, Guid QueryVersionUid, string DefaultsDigest)
{
    public Guid ProjectionUid { get; init; }
    public Guid SourceUid { get; init; }
}

/// <summary>Omitting ExactVersion follows this major at a new admission only. No selection is implicit.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record KnowledgeReleasePolicy(int Major, string? ExactVersion = null)
{
    public IReadOnlyList<KnowledgeReleaseGrant> Grants { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record KnowledgeReleaseGrant(string Unit, string Query, IReadOnlyList<DataSourceQueryField> Fields,
    IReadOnlyList<string> Members, bool Current, bool Exact, IReadOnlyList<string> Tools)
{
    public bool Discovery { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<KnowledgeMajorState>))]
public enum KnowledgeMajorState { Active, Historical, Retired }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetKnowledgeMajorStateRequest([property: JsonRequired] KnowledgeMajorState State);
