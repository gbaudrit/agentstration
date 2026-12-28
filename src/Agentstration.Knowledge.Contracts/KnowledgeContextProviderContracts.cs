using System.Text.Json;
using Agentstration.Stores;

namespace Agentstration.Knowledge.Contracts;

public sealed record KnowledgeContextProviderDefinition(string Name, Guid UnitUid, StoreOperationRequirement Operation,
    JsonElement Arguments, string OutputPointer, int MaximumBytes);

public sealed record KnowledgeContextProviderPublication(string Digest, long BindingGeneration, KnowledgeVersionReference Version,
    KnowledgeContextProviderDefinition Definition, KnowledgeUnitToolContract Source, DateTimeOffset PublishedAt);
