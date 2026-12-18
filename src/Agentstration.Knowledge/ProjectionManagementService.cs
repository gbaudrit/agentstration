using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Knowledge;

public sealed class ProjectionManagementService(IResourceStore resources, IResourceScopeOperations scopes,
    IResourceAccessPolicyService access, KnowledgeSourceManagementService validation)
{
    private static readonly JsonElement EmptyParameters = JsonSerializer.SerializeToElement(new { });

    public Task<IReadOnlyList<StoredResource<ProjectionResource>>> ListAsync(int skip, int take, CancellationToken ct) =>
        resources.ListVisibleAsync<ProjectionResource>(scopes.DefaultScopeRef(ProjectionKinds.Projection),
            ProjectionKinds.Projection, skip, take, ct);

    public async Task<StoredResource<ProjectionResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct) =>
        await resources.GetExactAsync<ProjectionResource>(address, ct)
        ?? throw new KnowledgeProjectionException("projection_definition_not_found", "The exact Projection is unavailable.");

    public async Task<StoredResource<ProjectionResource>> CreateAsync(CreateProjectionRequest request, CancellationToken ct)
    {
        var scope = request.ScopeRef ?? scopes.DefaultScopeRef(ProjectionKinds.Projection);
        var ns = request.Namespace ?? ResourceNamespace.Default;
        var resource = Candidate(new(scope, ns, ProjectionKinds.Projection, request.Name), request.Definition);
        return await scopes.WriteAsync(resource, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var compiled = await CompileAsync(resource, token);
            return await resources.PutExactAsync(scope, compiled, null, true, token);
        }, ct);
    }

    public Task<ProjectionResource> PreviewAsync(ScopedResourceAddress address, ProjectionDefinition definition, CancellationToken ct) =>
        CompileAsync(Candidate(address, definition), ct);

    public static void ValidateStructure(ScopedResourceAddress address, ProjectionDefinition definition) =>
        KnowledgeSourceManagementService.ValidateStructure(ExecutionSource(Candidate(address, definition)));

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
        return await scopes.WriteAsync(latest.Value, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var compiled = await CompileAsync(latest.Value with
            { Definition = definition, Generation = checked(latest.Value.Generation + 1) }, token);
            return await resources.PutExactAsync(address.ScopeRef, compiled, etag, false, token);
        }, ct);
    }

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
        if (resource.Definition.Output is not null || resource.Definition.StructuredOutput is { Materialization: null })
            throw new KnowledgeProjectionException("projection_destination_invalid",
                "A Projection destination requires an exact Store and a published producer mapping.");
        var (readiness, composition) = await validation.ValidateAsync(ExecutionSource(resource), allowDirectResult: true, ct);
        if (composition is null)
            throw new KnowledgeProjectionException("projection_dependencies_unavailable", "The Projection requires exact executable dependencies.");
        var compiled = resource with
        {
            Definition = resource.Definition with
            {
                DataSources = resource.Definition.DataSources.Select(binding => binding with
                {
                    AcquisitionParameters = binding.AcquisitionParameters ?? EmptyParameters
                }).ToArray()
            },
            Composition = composition,
            Status = resource.Status with
            { ProvisioningState = readiness.Ready ? ProvisioningState.Succeeded : ProvisioningState.Accepted }
        };
        return compiled with { Digest = Digest(compiled) };
    }

    public static ProjectionReference Reference(ProjectionResource resource) =>
        new(new(resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Name), resource.Uid, resource.Generation, resource.Digest);

    internal static KnowledgeSourceResource ExecutionSource(ProjectionResource resource) => new()
    {
        ApiVersion = resource.ApiVersion,
        Kind = KnowledgeResourceKinds.KnowledgeSource,
        Metadata = resource.Metadata,
        ScopeRef = resource.ScopeRef,
        Uid = resource.Uid,
        Generation = resource.Generation,
        Composition = resource.Composition,
        Definition = new()
        {
            DisplayName = resource.Definition.DisplayName,
            Description = resource.Definition.Description,
            Enabled = resource.Definition.Enabled,
            ProjectionParameters = resource.Definition.ProjectionParameters,
            DataSources = resource.Definition.DataSources,
            ProjectionFlow = resource.Definition.ProjectionFlow,
            Output = resource.Definition.Output,
            StructuredOutput = resource.Definition.StructuredOutput,
            Orchestration = resource.Definition.Orchestration,
            Lifecycle = resource.Definition.Lifecycle,
            Transformations = resource.Definition.Transformations,
            Compositions = resource.Definition.Compositions
        }
    };

    private static string Digest(ProjectionResource resource) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { resource.ScopeRef, resource.Address, resource.Generation, resource.Definition, resource.Composition },
            JsonSerializerOptions.Web)));
}
