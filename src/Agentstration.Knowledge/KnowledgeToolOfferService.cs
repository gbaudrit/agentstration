using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge;

public interface IKnowledgeUnitOperationTools
{
    Task<KnowledgeUnitToolContract?> DescribeAsync(KnowledgeBindingResource binding, KnowledgeUnitBinding unit,
        StoreOperationRequirement operation, CancellationToken cancellationToken);
}

public sealed class KnowledgeToolOfferService(KnowledgeBindingService bindings, IKnowledgeUnitOperationTools tools,
    IResourceScopeOperations scopes, IResourceStore resources, TimeProvider clock)
{
    public async Task<KnowledgeToolOfferProposal> PreviewAsync(ScopedResourceAddress address, CancellationToken ct) =>
        await CompileAsync((await bindings.GetAsync(address, ct)).Value, ct);

    public Task<KnowledgeToolOfferProposal> PreviewAsync(KnowledgeBindingResource binding, CancellationToken ct) =>
        CompileAsync(binding, ct);

    public Task<KnowledgeToolOfferProposal> PreviewAsync(KnowledgeBindingResource binding,
        IReadOnlyDictionary<Guid, KnowledgeUnitToolContract> plannedQueries, CancellationToken ct) =>
        CompileAsync(binding, ct, plannedQueries);

    public async Task<KnowledgeToolOfferPublication> PublishAsync(ScopedResourceAddress address, KnowledgeToolOfferReview review,
        string? etag, CancellationToken ct)
    {
        var stored = await bindings.GetAsync(address, ct);
        if (etag is null || stored.ETag != etag)
            throw new ResourceConcurrencyException("Refresh the Knowledge binding before publishing an offer.");
        var binding = stored.Value;
        return await scopes.WriteAsync(binding, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var proposal = await CompileAsync(binding, token);
            if (review is null || proposal.Digest != review.ProposalDigest || review.Operations is not { Count: <= 64 }
                || review.Operations.Any(item => item is null || item.Description?.Length > 2000)
                || review.Operations.Select(item => (item.UnitUid, item.Operation)).Distinct().Count() != review.Operations.Count)
                throw new ResourceConcurrencyException("Review the current Knowledge Tool proposal before publication.");
            var selected = review.Operations.Select(choice =>
            {
                var previous = proposal.Operations.SingleOrDefault(operation => operation.UnitUid == choice.UnitUid && operation.Operation == choice.Operation)
                    ?? throw Invalid("The selected operation does not belong to the current proposal.");
                var name = choice.Name ?? previous.Name;
                return previous with { Name = name, Description = choice.Description ?? previous.Description, QualifiedName = null };
            }).OrderBy(item => item.UnitUid).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
            if (!KnowledgeToolNames.ValidSelection(selected.Select(item => (item.UnitKey, item.Name))))
                throw Invalid("Selected operations must have valid and distinct unit-qualified names.");
            var digest = Digest(new { proposal.BindingUid, proposal.BindingGeneration, proposal.Version, selected });
            var retained = binding.ToolOfferPublications.SingleOrDefault(item => item.Digest == digest);
            if (retained is null && binding.ToolOfferPublications.Count >= 128)
                throw Invalid("The binding reached its retained Tool publication limit.");
            var published = retained ?? new(digest, binding.Generation, proposal.Version, clock.GetUtcNow(), selected);
            if (binding.ActiveToolOffer != digest)
                await resources.PutExactAsync(address.ScopeRef, binding with
                {
                    ActiveToolOffer = digest,
                    ToolOfferPublications = retained is null ? [.. binding.ToolOfferPublications, published] : binding.ToolOfferPublications
                }, etag, false, token);
            return published;
        }, ct);
    }

    private async Task<KnowledgeToolOfferProposal> CompileAsync(KnowledgeBindingResource binding, CancellationToken ct,
        IReadOnlyDictionary<Guid, KnowledgeUnitToolContract>? plannedQueries = null)
    {
        var (version, _) = await bindings.ValidateAsync(binding, ct);
        var exact = KnowledgeDefinitionService.Reference(version);
        var declared = version.Units.ToDictionary(unit => unit.Uid, unit => unit.Definition.Key);
        var operations = new List<KnowledgeUnitToolOffer>();
        var unavailable = new List<string>();
        foreach (var unit in binding.Definition.Units)
            foreach (var operation in unit.Operations)
            {
                if (operations.Count + unavailable.Count >= 64)
                    throw Invalid("The binding has too many Tool operations to review.");
                var key = declared[unit.UnitUid];
                var contract = unit.DataSource is not null && operation is { Operation: "query", Profile: null }
                    && plannedQueries is not null && plannedQueries.TryGetValue(unit.UnitUid, out var planned)
                    ? planned : await tools.DescribeAsync(binding, unit, operation, ct);
                var name = KnowledgeToolNames.Normalize(operation.Operation);
                if (contract is null || !KnowledgeToolNames.ValidName(name))
                {
                    unavailable.Add($"{key}/{operation.Operation}");
                    continue;
                }
                operations.Add(new(unit.UnitUid, key, operation, name, contract.Description, contract)
                {
                    QualifiedName = KnowledgeToolNames.Qualify(key, name)
                });
            }
        return new(binding.Uid, binding.Generation, exact,
            Digest(new { binding.Uid, binding.Generation, exact, operations, unavailable }), operations, unavailable);
    }

    private static string Digest<T>(T value) => "sha256:" + Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web)));

    private static KnowledgeProjectionException Invalid(string message) => new("knowledge_tool_offer_invalid", message);
}
