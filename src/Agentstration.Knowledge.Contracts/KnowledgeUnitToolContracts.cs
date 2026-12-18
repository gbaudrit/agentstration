using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge.Contracts;

public sealed record KnowledgeOperationToolReference(ScopedResourceAddress Address, Guid Uid, long Generation,
    ScopedResourceAddress Provider, Guid ProviderUid, long ProviderGeneration, string ExternalId);

public sealed record KnowledgeToolExecution(bool Deferred, TimeSpan AttemptTimeout, TimeSpan TotalTimeout);

public sealed record KnowledgeUnitToolContract(KnowledgeOperationToolReference Source, string MappingDigest, JsonElement CallerSchema,
    JsonElement? OutputSchema, string Label, string? Description, bool RequiresApproval, StoreProfileVersionReference? StoreProfile,
    KnowledgeToolExecution Execution);

public sealed record KnowledgeUnitToolOffer(Guid UnitUid, string UnitKey, StoreOperationRequirement Operation,
    string Name, string? Description, KnowledgeUnitToolContract Contract);

public sealed record KnowledgeToolOfferReview(string ProposalDigest, IReadOnlyList<KnowledgeToolOfferChoice> Operations);
public sealed record KnowledgeToolOfferChoice(Guid UnitUid, StoreOperationRequirement Operation, string? Name = null, string? Description = null);

public sealed record KnowledgeToolOfferProposal(Guid BindingUid, long BindingGeneration, KnowledgeVersionReference Version,
    string Digest, IReadOnlyList<KnowledgeUnitToolOffer> Operations, IReadOnlyList<string> Unavailable);

public sealed record KnowledgeToolOfferPublication(string Digest, long BindingGeneration, KnowledgeVersionReference Version,
    DateTimeOffset PublishedAt, IReadOnlyList<KnowledgeUnitToolOffer> Operations);
