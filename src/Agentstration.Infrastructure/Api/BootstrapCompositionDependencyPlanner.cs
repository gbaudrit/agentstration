using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.Models;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage;
using Agentstration.Stores;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Web.Hosting;

internal sealed class BootstrapCompositionDependencyPlanner(IResourceScopeResolver scopes, BootstrapExistingDependencyResolver existing,
    IBootstrapExtensionReferenceResolver? extensionReferences = null)
{
    private static readonly IResourceGraphFamily[] Families =
    [
        .. BootstrapResourceDependencyFamilies.All, new ConnectedServiceResourceGraphFamily(), new ConnectedServiceTypeResourceGraphFamily(),
        new ConnectedServiceOperationTypeResourceGraphFamily(), new ModelProfileResourceGraphFamily(), new ModelProviderResourceGraphFamily(),
        new StorageResourceGraphFamily(), new StorageTypeResourceGraphFamily(), new SecretDependencies(), new Leaf("Parameter"), new Leaf("Vault"),
        new Leaf(RuntimeProfileResourceKinds.RuntimeProfile)
    ];

    internal static ResourceGraphDescription? Describe(BootstrapResourceDocument document) =>
        Families.SingleOrDefault(family => family.Kind == document.Kind)?.Describe(GraphDefinition(document));

    internal static async Task<BootstrapResourceDocument> PrepareAsync(BootstrapResourceDocument resource, ResourceScopeRef consumer,
        IBootstrapExtensionReferenceResolver? references, CancellationToken cancellationToken,
        IResourceGraphExternalResolver? existing = null)
    {
        if (existing is BootstrapExistingDependencyResolver native)
            resource = await native.BindLegacyBuiltInTypeAsync(resource, consumer, cancellationToken);
        if (references is null) return resource;
        try
        {
            return await new BootstrapExtensionReferencePreparation(references).ResolveDocumentAsync(resource,
                resource.Kind == ModelResourceKinds.ModelProvider ? ["extension"] : [], consumer, [], cancellationToken);
        }
        catch (BootstrapDependencyException)
        {
            return resource;
        }
    }

    private static JsonElement GraphDefinition(BootstrapResourceDocument document) => document.Kind == "DataSourceQueryExposure"
        ? JsonSerializer.SerializeToElement(new
        {
            dataSource = new { name = document.Metadata.Name, @namespace = document.Metadata.Namespace.Value }
        }) : document.Definition;

    public async Task<BootstrapCompositionDependencyEvidence> ResolveAsync(ResourceScopeRef target,
        IReadOnlyList<LoadedBootstrapProfile> profiles, BootstrapPinnedDependencyCatalog catalogue, CancellationToken cancellationToken,
        IReadOnlyList<BootstrapBindingSelection>? profileBindings = null)
    {
        var scope = await scopes.ResolveAsync(target, cancellationToken)
            ?? throw new DeclarativeBootstrapException("Dependency resolution requires an existing exact Bootstrap target.");
        var allowed = new[] { scope.Scope.Ref }.Concat(scope.Ancestors.Select(ancestor => ancestor.Ref)).ToArray();
        var graph = new NativeGraph(Families, _ => allowed, existing);
        foreach (var profile in profiles)
            foreach (var source in profile.Resources)
            {
                var bound = DeclarativeBootstrapService.ResolveModelProviderBinding(source.Resource, profile.Summary, profileBindings);
                var resource = await PrepareAsync(bound, target, extensionReferences, cancellationToken, existing);
                graph.Add(new(target, resource.Metadata.Namespace, resource.Kind, resource.Metadata.Name), GraphDefinition(resource));
            }
        var plan = await graph.ResolveDependencyClosureAsync(catalogue, cancellationToken);
        var issues = plan.Validation.Issues.Select(issue => new BootstrapCompositionDependencyIssue(issue.Resource, issue.Requirement, issue.SourceField,
            issue.ExpectedKind, issue.Code)).ToList();
        var combinedPublications = plan.Order.Where(node => BootstrapResourceDependencyFamilies.RequestsCombinedStoreProfilePublication(
            node.Address.Kind, node.NativeDefinition)).ToArray();
        foreach (var node in combinedPublications)
            issues.Add(new(node.Address, "publication", "definition.publish", StoreProfileKinds.Version,
                BootstrapResourceDependencyFamilies.CombinedStoreProfilePublication));
        return new(plan.IsComplete && combinedPublications.Length == 0, plan.Order.Select(node => node.Address).ToArray(),
            plan.Order.Where(node => node.CatalogPublicationFingerprint is not null)
                .Select(node => catalogue.Resolved[node.Address].Evidence).ToArray(),
            plan.Validation.Bindings.Select(binding => new BootstrapCompositionDependencyEdge(binding.Source, binding.Requirement,
                binding.TargetId, binding.State.ToString(), binding.OrdersApplication,
                binding.Evidence is { } revision ? new(revision.Uid, revision.Generation, revision.ETag, revision.Version) : null)
            { TargetAddress = binding.TargetAddress }).ToArray(),
            issues, plan.Dependencies.Cycles);
    }

    private sealed class Leaf(string kind) : IResourceGraphFamily
    {
        public string Kind => kind;
        public ResourceGraphDescription Describe(JsonElement definition) => new([]);
        public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) =>
            throw new NotSupportedException();
    }

    private sealed class SecretDependencies : IResourceGraphFamily
    {
        public string Kind => "Secret";
        public ResourceGraphDescription Describe(JsonElement definition) => new([
            ResourceGraphNativeReference.Requirement("vault", "Vault storing the protected value.", "Vault", "definition.vault",
                ResourceGraphNativeReference.Field(definition, "vault"))]);
        public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) =>
            throw new NotSupportedException();
    }
}
