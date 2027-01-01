using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Knowledge;

public sealed class ProjectionManagementService(IResourceStore resources, IResourceScopeOperations scopes,
    IResourceAccessPolicyService access, ProjectionCompositionService validation, IResourceLifecycleStore? lifecycle = null,
    IResourceGovernanceContext? governance = null)
{
    public Task<IReadOnlyList<StoredResource<ProjectionResource>>> ListAsync(int skip, int take, CancellationToken ct)
    {
        var target = scopes.DefaultScopeRef(ProjectionKinds.Projection);
        return lifecycle.ListPageAsync<ProjectionResource>((offset, limit, token) =>
            resources.ListVisibleAsync<ProjectionResource>(target, ProjectionKinds.Projection, offset, limit, token), skip, take, ct);
    }

    public async Task<StoredResource<ProjectionResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct) =>
        await resources.GetExactAsync<ProjectionResource>(address, ct)
        ?? throw new KnowledgeProjectionException("projection_definition_not_found", "The exact Projection is unavailable.");

    public Task DeleteAsync(ScopedResourceAddress address, string etag, CancellationToken ct) =>
        validation.DeleteExactAsync(address.ScopeRef, new(address.Name, address.Namespace), etag, ct);

    public Task<StoredResource<ProjectionResource>> CreateAsync(CreateProjectionRequest request, CancellationToken ct) =>
        CreateAsync(request, new ResourceMetadata(), ct);

    public async Task<StoredResource<ProjectionResource>> CreateAsync(CreateProjectionRequest request, ResourceMetadata metadata, CancellationToken ct)
    {
        var scope = request.ScopeRef ?? scopes.DefaultScopeRef(ProjectionKinds.Projection);
        var ns = request.Namespace ?? ResourceNamespace.Default;
        var resource = Candidate(new(scope, ns, ProjectionKinds.Projection, request.Name), request.Definition) with
        {
            Metadata = metadata with { Name = request.Name, Namespace = ns }
        };
        return await scopes.WriteAsync(resource, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var compiled = await CompileAsync(resource, token);
            return await resources.PutExactAsync(scope, compiled, null, true, token);
        }, ct);
    }

    public Task<ProjectionResource> PreviewAsync(ScopedResourceAddress address, ProjectionDefinition definition, CancellationToken ct) =>
        CompileAsync(Candidate(address, definition), ct);

    public static void ValidateStructure(ScopedResourceAddress address, ProjectionDefinition definition) =>
        ProjectionCompositionService.ValidateStructure(Candidate(address, definition));

    private static ProjectionResource Candidate(ScopedResourceAddress address, ProjectionDefinition definition)
    {
        var resource = new ProjectionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ProjectionKinds.Projection,
            Metadata = new() { Name = address.Name, Namespace = address.Namespace },
            ScopeRef = address.ScopeRef,
            Generation = 1,
            Definition = definition,
            Composition = null!,
            Digest = ""
        };
        ResourceScopePolicy.EnsureAllowed(resource, address.ScopeRef);
        return resource;
    }

    public async Task<StoredResource<ProjectionResource>> UpdateAsync(ScopedResourceAddress address,
        ProjectionDefinition definition, string? etag, CancellationToken ct)
    {
        var latest = await GetAsync(address, ct);
        if (etag is null || latest.ETag != etag)
            throw new ResourceConcurrencyException("Refresh the Projection before editing it.");
        if (KnowledgeDefinitionSemantics.ExecutionEquals(latest.Value.Definition, definition))
            return await validation.PutExactAsync(address.ScopeRef, new(address.Name, address.Namespace), definition, etag, ct);
        return await scopes.WriteAsync(latest.Value, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var compiled = await CompileAsync(latest.Value with
            { Definition = definition, Generation = checked(latest.Value.Generation + 1), PackVariantReceipt = null }, token);
            return await resources.PutExactAsync(address.ScopeRef, compiled, etag, false, token);
        }, ct);
    }

    public async Task<StoredResource<ProjectionResource>> RebindPackWorkflowAsync(ScopedResourceAddress address, Guid uid, long generation,
        FlowId expectedFlow, string expectedVersion, ProjectionPackVariantReceipt receipt, CancellationToken ct,
        ProjectionStoreProducerPin? storeProducer = null)
    {
        var stored = await GetAsync(address, ct);
        var authority = governance?.CurrentFor(address);
        if (address.ScopeRef.Kind != ResourceScopeKind.Workspace || stored.Value.Uid != uid || receipt.ApplicationId == Guid.Empty
            || string.IsNullOrWhiteSpace(receipt.ActionKey) || governance?.GetBootstrapApplication(address)?.ApplicationId != receipt.ApplicationId
            || authority?.ManagedBy is not { Kind: ResourceManagementAuthorityKind.PackInstallation } manager
            || stored.Value.Governance.ManagedBy != manager || authority.Origin != stored.Value.Governance.Origin)
            throw PackVariantChanged();
        if (stored.Value.Generation == generation + 1 && stored.Value.PackVariantReceipt is { } recorded
            && (recorded with { StoreProducer = null }) == receipt && recorded.StoreProducer?.Previous == storeProducer)
            return stored;
        if (stored.Value.Generation != generation || stored.ETag != receipt.PreviousETag
            || stored.Value.Definition.ProjectionFlow is not { UseActiveVersion: false } target || target.Version != expectedVersion
            || target.Name != expectedFlow.Value || (target.Namespace ?? address.Namespace) != expectedFlow.Namespace
            || stored.Value.Composition?.ProjectionFlow is not { } prior || prior.Name != expectedFlow.Value
            || prior.Namespace != expectedFlow.Namespace || prior.ScopeRef != address.ScopeRef
            || prior.Version != expectedVersion || receipt.FlowVersion == expectedVersion)
            throw PackVariantChanged();
        return await scopes.WriteAsync(stored.Value, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var compiled = await CompileAsync(stored.Value with
            {
                Definition = stored.Value.Definition with { ProjectionFlow = target with { Version = receipt.FlowVersion } },
                Generation = checked(generation + 1),
                PackVariantReceipt = receipt
            }, token);
            if (compiled.Composition?.ProjectionFlow is not { } successor || successor.ScopeRef != address.ScopeRef
                || successor.Name != expectedFlow.Value || successor.Namespace != expectedFlow.Namespace
                || successor.Version != receipt.FlowVersion || successor.DefinitionHash != receipt.FlowDefinitionHash)
                throw PackVariantChanged();
            if (storeProducer is { } pin)
            {
                if (resources is not IProjectionStoreProducerRebindStore atomic || pin.Address.ScopeRef != address.ScopeRef
                    || compiled.Definition.StructuredOutput?.Destination.Address != pin.Address)
                    throw PackVariantChanged();
                return await atomic.RebindProducerAsync(address, stored, compiled, pin, token);
            }
            if (compiled.Definition.StructuredOutput is not null) throw PackVariantChanged();
            return await resources.PutExactAsync(address.ScopeRef, compiled, receipt.PreviousETag, false, token);
        }, ct);
    }

    private static ResourceConcurrencyException PackVariantChanged() => new("The approved Projection Workflow evidence changed.");

    public async Task<ProjectionResource> ResolveAsync(ProjectionReference reference, ResourceScopeRef consumer, CancellationToken ct)
    {
        if (reference.Address.Kind != ProjectionKinds.Projection || reference.Uid == Guid.Empty || reference.Generation <= 0)
            throw new KnowledgeProjectionException("projection_reference_invalid", "An exact Projection identity is required.");
        var value = (await GetAsync(reference.Address, ct)).Value;
        if (Reference(value) != reference || Digest(value) != value.Digest || !value.Definition.Enabled)
            throw new KnowledgeProjectionException("projection_reference_changed", "The referenced Projection changed or is disabled.");
        var permission = await access.EvaluateAsync(new(value.Uid, reference.Address.ScopeRef, value.Namespace, value.Kind, value.Generation),
            consumer, ResourceAccessAction.Use, ct);
        if (!permission.Allowed)
            throw new KnowledgeProjectionException("projection_access_denied", "The Projection is unavailable to this scope.");
        return value;
    }

    private async Task<ProjectionResource> CompileAsync(ProjectionResource resource, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resource.Definition);
        var (readiness, composition) = await validation.ValidateAsync(resource, ct);
        if (composition is null)
            throw new KnowledgeProjectionException("projection_dependencies_unavailable", "The Projection requires exact executable dependencies.");
        var compiled = resource with
        {
            Definition = KnowledgeDefinitionSemantics.Normalize(resource.Definition),
            Composition = composition,
            Status = validation.Status(readiness)
        };
        return compiled with { Digest = Digest(compiled) };
    }

    public static ProjectionReference Reference(ProjectionResource resource) =>
        new(new(resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Name), resource.Uid, resource.Generation, resource.Digest);

    internal static string Digest(ProjectionResource resource) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            resource.ScopeRef,
            resource.Address,
            resource.Generation,
            Definition = KnowledgeDefinitionSemantics.ExecutionDefinition(resource.Definition),
            resource.Composition
        }, JsonSerializerOptions.Web)));
}
