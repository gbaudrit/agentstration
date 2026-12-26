using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Knowledge;

internal sealed class KnowledgeCollectionSourceReader(
    KnowledgeBindingService bindings,
    IKnowledgeUnitOperationTools operations,
    DataSourceQueryToolService publications,
    DataSourceQueryService queries,
    ToolDefinitionService definitions,
    IResourceAccessPolicyService access,
    IResourceStore resources,
    IFlowRepository flows,
    IRequestContextScopeFactory requestScopes,
    KnowledgeToolAcquisition acquisition) : IFlowCollectionSourceReader, IFlowCollectionSourceCatalog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string Kind => "knowledge";

    public async Task<IReadOnlyList<FlowCollectionSourceChoice>> ListAsync(ResourceScopeRef owner, CancellationToken ct)
    {
        var choices = new List<FlowCollectionSourceChoice>();
        const int pageSize = 100;
        for (var skip = 0; ; skip += pageSize)
        {
            var visible = await resources.ListVisibleAsync<KnowledgeBindingResource>(owner, KnowledgeKinds.Binding, skip, pageSize, ct);
            foreach (var stored in visible)
            {
                var binding = stored.Value;
                if (binding.ScopeRef is not { } scope) continue;
                foreach (var publication in binding.ToolOfferPublications.Where(publication => publication.BindingGeneration == binding.Generation))
                    foreach (var offer in publication.Operations.Where(IsAcquisitionQuery))
                    {
                        var source = new FlowCollectionSource
                        {
                            Kind = Kind,
                            Resource = new(binding.Name, scope, binding.Namespace),
                            Output = offer.UnitKey,
                            Operation = offer.Name,
                            OutputRevision = publication.Digest
                        };
                        if (await ResolveAsync(source, owner, ResourceNamespace.Default, ct) is { } choice)
                            choices.Add(choice);
                    }
            }
            if (visible.Count < pageSize) return choices;
        }
    }

    public async Task<FlowCollectionSourceChoice?> ResolveAsync(FlowCollectionSource source, ResourceScopeRef owner,
        ResourceNamespace ns, CancellationToken ct)
    {
        try
        {
            var selected = await GovernedAsync(() => ResolveOfferAsync(source, owner, ns, owner, ct));
            return selected.Offer.Contract.OutputSchema is { } result
                ? new(Kind, selected.Binding, selected.Offer.UnitKey, selected.Offer.Name, selected.Revision,
                    selected.Offer.Contract.Label, selected.Active, selected.Offer.Contract.CallerSchema, result)
                : null;
        }
        catch (RuntimeGovernedOperationException) { return null; }
    }

    public bool SupportsDurableContinuation(FlowCollectionSource binding) => true;

    public Task<FlowCollectionSourceLease> AdmitAsync(FlowCollectionSourceContext context, CancellationToken token) =>
        GovernedAsync(async () =>
    {
        if (context.Run.VerifiedOrigin is not { IsValid: true })
            throw Error("knowledge_collection_origin_required", "A Knowledge traversal requires a verified execution origin.");
        var selected = await ResolveAsync(context, token);
        var contract = DataContracts.Declared(selected.Offer.Contract.CallerSchema, "knowledge-collection-arguments");
        DataContracts.Validate(contract, context.Arguments, "knowledge-collection-arguments", context.Run.Id, context.StepName);
        var request = context.Arguments.TryGetProperty("request", out var value)
            ? value.Deserialize<DataSourceQueryExecutionRequest>(Json) ?? throw InvalidOffer()
            : new DataSourceQueryExecutionRequest();
        if (request.Cursor is not null)
            throw Error("knowledge_collection_cursor_refused", "Use the Flow traversal to continue the selected Query.");
        var admissionId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(context.Run.Id + "/" + context.StepName)).AsSpan(0, 16));
        var upstream = await ProjectionAcquisitionAsync(context.Run, selected.Source, request.AcquisitionId, token);
        if (upstream is not null && selected.Acquisition is not null && upstream != selected.Acquisition)
            throw Error("knowledge_collection_projection_input_mismatch", "The Query offer pins a different acquisition from the Projection input.");
        var admitted = await queries.AdmitTraversalAsync(selected.Query, request, selected.ExpectedContract, selected.FollowCompatible,
            upstream ?? selected.Acquisition, admissionId, PrepareLatestAsync, token);
        var identity = $"{admitted.Documents.Selection.AcquisitionUid:N}/{admitted.Documents.PublicationId}";
        return new FlowCollectionSourceLease(identity, JsonSerializer.SerializeToElement(new Receipt(selected.Fingerprint, admitted), Json), admitted.Documents.ExpiresAt);

        async Task<DataSourceQueryAcquisitionPin> PrepareLatestAsync(DataSourceResource source, DataSourceDocumentSelection selection,
            Guid tenantId, Guid workspaceId, CancellationToken ct)
        {
            var target = selected.Source;
            if (source.ScopeRef != target.Address.ScopeRef || source.Address != target.Address.Address || source.Uid != target.Uid || source.Generation != target.Generation)
                throw InvalidOffer();
            var fresh = await acquisition.PrepareLatestAsync(source, selection.AcquisitionScope, tenantId, workspaceId,
                $"knowledge-collection-{admissionId:N}", null, ct,
                selection.PreferCompatibleModel && selection.ReadModelRevisionUid is null ? selection.Contract.Profile.ModelDigest : null);
            return new(fresh.Name, fresh.Uid);
        }
    });

    public Task AuthorizeAsync(FlowCollectionSourceContext context, FlowCollectionSourceLease lease, CancellationToken token) =>
        GovernedAsync(async () =>
    {
        var recorded = GetReceipt(lease);
        var live = await ResolveAsync(context, token);
        if (recorded.Fingerprint != live.Fingerprint)
            throw Error("knowledge_collection_offer_changed", "The reviewed Knowledge Query offer changed.");
        await queries.AuthorizeTraversalAsync(recorded.Traversal, token);
        return true;
    });

    public Task<FlowCollectionSourcePage> ReadAsync(FlowCollectionSourceContext context, FlowCollectionSourceLease lease,
        string? position, CancellationToken token) => GovernedAsync(async () =>
    {
        var current = position is null ? new RetainedQueryPosition(0) : JsonSerializer.Deserialize<RetainedQueryPosition>(position, Json);
        if (current is null || current.Ordinal < 0 || current.Ordinal >= context.Binding.MaximumPages)
            throw Error("knowledge_collection_position_unavailable", "The Knowledge Query position is invalid.");
        var (result, next) = await queries.ReadTraversalAsync(GetReceipt(lease).Traversal, current, token);
        return new FlowCollectionSourcePage(JsonSerializer.SerializeToElement(result, Json),
            next is null ? null : JsonSerializer.Serialize(next, Json));
    });

    private Task<ResolvedOffer> ResolveAsync(FlowCollectionSourceContext context, CancellationToken ct) =>
        ResolveOfferAsync(context.Binding, context.Run.DefinitionSnapshot.ScopeRef, context.Run.FlowId.Namespace,
            context.Run.Scope.AccessScopeRef, ct);

    private static bool IsAcquisitionQuery(KnowledgeUnitToolOffer offer) =>
        offer.Operation is { Operation: "query", Profile: null } && offer.Contract.Snapshot is null;

    private async Task<ResolvedOffer> ResolveOfferAsync(FlowCollectionSource source, ResourceScopeRef owner,
        ResourceNamespace ownerNamespace, ResourceScopeRef consumer, CancellationToken ct)
    {
        var address = new ScopedResourceAddress(source.Resource.ScopeRef ?? owner,
            source.Resource.Namespace ?? ownerNamespace, KnowledgeKinds.Binding, source.Resource.Name);
        var binding = (await bindings.GetAsync(address, ct)).Value;
        await RequireUseAsync(address, binding.Uid, binding.Generation, consumer, ct);
        var (version, readiness) = await bindings.ValidateAsync(binding, ct);
        var reviewed = binding.ToolOfferPublications.SingleOrDefault(value => value.Digest == (source.OutputRevision ?? binding.ActiveToolOffer)
            && value.Version == binding.Definition.Version && value.BindingGeneration == binding.Generation)
            ?? throw InvalidOffer();
        if (reviewed.Operations.Where(value =>
            value.UnitKey == source.Output && IsAcquisitionQuery(value)
            && (source.Operation is null || source.Operation == value.Name)).Take(2).ToArray() is not [var offer])
            throw InvalidOffer();
        var unit = binding.Definition.Units.SingleOrDefault(value => value.UnitUid == offer.UnitUid);
        if (!readiness.CanInstantiate || unit?.DataSource is not { } target || unit.PublishedQueryTool is not { } toolRef
            || offer.Contract.RequiresApproval || !version.Units.Any(value => value.Uid == offer.UnitUid))
            throw InvalidOffer();
        var live = await operations.DescribeAsync(binding, unit, offer.Operation, ct);
        if (live is null || Fingerprint(live) != Fingerprint(offer.Contract)) throw InvalidOffer();
        var tool = offer.Contract.Source;
        await RequireUseAsync(tool.Address, tool.Uid, tool.Generation, consumer, ct);
        await RequireUseAsync(tool.Provider, tool.ProviderUid, tool.ProviderGeneration, consumer, ct);

        var available = await publications.ListAsync(target.Address.ScopeRef, target.Uid, ct);
        var published = available.SingleOrDefault(value => value.Tool == toolRef && value.Exposed
            && !value.Generic && !value.Legacy && value.Snapshot is null && value.Definition is not null);
        if (published?.Definition is not { ScopeRef: { } scope, Namespace: { } ns } definition)
            throw InvalidOffer();
        var invocation = await definitions.GetInvocationAsync(ToolDefinitionService.VersionName(definition.Name, published.ToolVersion), ns, ct, scope);
        if (invocation?.Value.Definition is not RelayToolDefinitionProperties relay || relay.RequiresApproval)
            throw InvalidOffer();
        var query = Literal(relay, "/query")?.Deserialize<DataSourceQueryReference>(Json) ?? throw InvalidOffer();
        var expected = Literal(relay, "/contract")?.GetString() ?? throw InvalidOffer();
        var follow = Literal(relay, "/followCompatible")?.ValueKind == JsonValueKind.True;
        var pin = Literal(relay, "/acquisition")?.Deserialize<DataSourceQueryAcquisitionPin>(Json);
        var signature = Fingerprint(new { binding.Uid, binding.Generation, reviewed.Digest, offer, target, query, expected, follow, pin });
        return new(signature, offer, query, expected, follow, pin, target,
            new ResourceReference(binding.Name, address.ScopeRef, address.Namespace), reviewed.Digest, binding.ActiveToolOffer == reviewed.Digest);
    }

    private async Task<DataSourceQueryAcquisitionPin?> ProjectionAcquisitionAsync(FlowRun run, KnowledgeDataSourceReference source,
        string? acquisitionId, CancellationToken ct)
    {
        var projectionRun = await FindProjectionAncestorAsync(run, ct);
        if (projectionRun is null) return null;
        if (projectionRun.Input.ValueKind != JsonValueKind.Object
            || !projectionRun.Input.TryGetProperty("projectionId", out var projectionId) || projectionId.ValueKind != JsonValueKind.String
            || !projectionRun.Input.TryGetProperty("knowledgeSourceId", out var sourceId) || sourceId.ValueKind != JsonValueKind.String)
            throw InvalidProjectionInput();

        var sourcePath = sourceId.GetString()!.Split('/');
        if (sourcePath.Length != 2 || string.IsNullOrWhiteSpace(projectionId.GetString()))
            throw InvalidProjectionInput();
        KnowledgeProjectionResource? projection;
        using (requestScopes.Push(RequestContext.Resume(run.Scope.PrincipalId, run.Scope.TenantId,
            run.Scope.WorkspaceId.Value, run.VerifiedOrigin)))
            projection = (await resources.GetExactAsync<KnowledgeProjectionResource>(new(run.Scope.ScopeRef, new(sourcePath[0]),
                KnowledgeResourceKinds.KnowledgeProjection, projectionId.GetString()!), ct))?.Value;
        if (projection is null || projection.ProjectionFlowRunId != projectionRun.Id || projection.OrchestrationFlowRunId != projectionRun.ParentFlowRunId
            || projection.CreatedBy != run.Scope.PrincipalId || projection.TenantId != run.Scope.TenantId
            || projection.WorkspaceId != run.Scope.WorkspaceId.Value)
            throw InvalidProjectionInput();

        var admitted = projection.Inputs.Where(input => input.DataSourceScopeRef == source.Address.ScopeRef
            && input.DataSourceNamespace == source.Address.Namespace && input.DataSourceName == source.Address.Name
            && input.DataSourceUid == source.Uid && input.DataSourceGeneration == source.Generation
            && (acquisitionId is null || input.AcquisitionId == acquisitionId))
            .Select(input => new DataSourceQueryAcquisitionPin(input.AcquisitionId, input.AcquisitionUid)).Distinct().ToArray();
        if (admitted.Length != 1)
            throw Error("knowledge_collection_projection_input_mismatch", "Select one acquisition admitted for this Data Source by the Projection.");
        return admitted[0];
    }

    private async Task<FlowRun?> FindProjectionAncestorAsync(FlowRun run, CancellationToken ct)
    {
        var candidate = run;
        while (candidate.ParentFlowRunId is { } parentId)
        {
            if (candidate.CausalParentStepName == "projection"
                && candidate.DefinitionSnapshot.Metadata.GetValueOrDefault("flow.contract") == "knowledge.projection/v1")
                return candidate;
            if (candidate.NestingDepth == 0) return null;
            var parent = (await flows.GetRunExactAsync(run.Scope.ScopeRef, parentId, ct))?.Value;
            if (parent is null || parent.Scope != run.Scope || parent.NestingDepth != candidate.NestingDepth - 1
                || (parent.RootFlowRunId ?? parent.Id) != candidate.RootFlowRunId)
                throw InvalidProjectionInput();
            candidate = parent;
        }
        return null;
    }

    private static RuntimeGovernedOperationException InvalidProjectionInput() =>
        Error("knowledge_collection_projection_input_mismatch", "The Projection's admitted input could not be verified.");

    private async Task RequireUseAsync(ScopedResourceAddress address, Guid uid, long generation, ResourceScopeRef consumer, CancellationToken ct)
    {
        var policy = await access.EvaluateAsync(new(uid, address.ScopeRef, address.Namespace, address.Kind, generation),
            consumer, ResourceAccessAction.Use, ct);
        if (!policy.Allowed)
            throw Error("knowledge_collection_access_denied", "The selected Knowledge Query is unavailable to this scope.");
    }

    private static async Task<T> GovernedAsync<T>(Func<Task<T>> execute)
    {
        try { return await execute(); }
        catch (DataSourceValidationException exception) { throw Error(exception.Code, exception.Message); }
        catch (KnowledgeProjectionException exception) { throw Error(exception.Code, exception.Message); }
        catch (ToolDefinitionInvocationException exception) { throw Error(exception.Code, exception.Message); }
        catch (Exception exception) when (exception is AuthorizationDeniedException or ResourceScopeAccessDeniedException)
        { throw Error("knowledge_collection_access_denied", "The selected Knowledge Query is unavailable to this scope."); }
        catch (JsonException) { throw Error("knowledge_collection_arguments_invalid", "The selected Query arguments are invalid."); }
    }

    private static JsonElement? Literal(RelayToolDefinitionProperties relay, string path) =>
        relay.Bindings.OfType<LiteralToolArgumentBinding>().SingleOrDefault(value => value.Path == path)?.Value;

    private static Receipt GetReceipt(FlowCollectionSourceLease lease) => lease.State?.Deserialize<Receipt>(Json)
        ?? throw Error("knowledge_collection_position_unavailable", "The Knowledge Query receipt is unavailable.");

    private static string Fingerprint<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
    private static RuntimeGovernedOperationException InvalidOffer() =>
        Error("knowledge_collection_offer_unavailable", "Select an authorized, reviewed, retained Knowledge Query offer.");
    private static RuntimeGovernedOperationException Error(string code, string message) => new(code, message);
    private sealed record ResolvedOffer(string Fingerprint, KnowledgeUnitToolOffer Offer, DataSourceQueryReference Query,
        string ExpectedContract, bool FollowCompatible, DataSourceQueryAcquisitionPin? Acquisition, KnowledgeDataSourceReference Source,
        ResourceReference Binding, string Revision, bool Active);
    private sealed record Receipt(string Fingerprint, RetainedQueryTraversal Traversal);
}
