using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.DataSources;
using Agentstration.Knowledge;
using Agentstration.Models;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Storage;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Web.Hosting;

internal sealed class BootstrapCompositionDependencyPlanner(IResourceScopeResolver scopes, BootstrapExistingDependencyResolver existing)
{
    private static readonly IResourceGraphFamily[] Families =
    [
        new AgentResourceGraphFamily(), new ConnectedServiceResourceGraphFamily(), new DataSourceResourceGraphFamily(),
        new KnowledgeSourceResourceGraphFamily(), new ModelProfileResourceGraphFamily(), new ModelProviderResourceGraphFamily(),
        new SchemaResourceGraphFamily(), new StorageResourceGraphFamily(), new SecretDependencies(), new FlowDependencies(),
        new Leaf("Parameter"), new Leaf("Vault"), new Leaf(RuntimeProfileResourceKinds.RuntimeProfile)
    ];

    internal static ResourceGraphDescription? Describe(BootstrapResourceDocument document) =>
        Families.SingleOrDefault(family => family.Kind == document.Kind)?.Describe(document.Definition);

    public async Task<BootstrapCompositionDependencyEvidence> ResolveAsync(ResourceScopeRef target,
        IReadOnlyList<LoadedBootstrapProfile> profiles, BootstrapPinnedDependencyCatalog catalogue, CancellationToken cancellationToken)
    {
        var scope = await scopes.ResolveAsync(target, cancellationToken)
            ?? throw new DeclarativeBootstrapException("Dependency resolution requires an existing exact Bootstrap target.");
        var allowed = new[] { scope.Scope.Ref }.Concat(scope.Ancestors.Select(ancestor => ancestor.Ref)).ToArray();
        var graph = new NativeGraph(Families, _ => allowed, existing);
        foreach (var source in profiles.SelectMany(profile => profile.Resources))
        {
            var resource = source.Resource;
            graph.Add(new(target, resource.Metadata.Namespace, resource.Kind, resource.Metadata.Name), resource.Definition);
        }
        var plan = await graph.ResolveDependencyClosureAsync(catalogue, cancellationToken);
        return new(plan.IsComplete, plan.Order.Select(node => node.Address).ToArray(),
            plan.Order.Where(node => node.CatalogPublicationFingerprint is not null)
                .Select(node => catalogue.Resolved[node.Address].Evidence).ToArray(),
            plan.Validation.Bindings.Select(binding => new BootstrapCompositionDependencyEdge(binding.Source, binding.Requirement,
                binding.TargetId, binding.State.ToString(), binding.OrdersApplication,
                binding.Evidence is { } revision ? new(revision.Uid, revision.Generation, revision.ETag, revision.Version) : null)
            { TargetAddress = binding.TargetAddress }).ToArray(),
            plan.Validation.Issues.Select(issue => new BootstrapCompositionDependencyIssue(issue.Resource, issue.Requirement, issue.SourceField,
                issue.ExpectedKind, issue.Code)).ToArray(), plan.Dependencies.Cycles);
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

    private sealed class FlowDependencies : IResourceGraphFamily
    {
        public string Kind => "Flow";
        public ResourceGraphDescription Describe(JsonElement definition)
        {
            var target = ResourceGraphNativeReference.Field(definition, "spec", "target");
            var requirement = new ResourceGraphRequirement("target", "Published target used by the direct Flow.", "Agent", "definition.spec.target");
            if (ResourceGraphNativeReference.Text(target, "kind") == "agent"
                && ResourceGraphNativeReference.Text(target, "id") is { Length: > 0 } id)
            {
                var ns = ResourceGraphNativeReference.Text(target, "namespace");
                var scope = ResourceGraphNativeReference.Text(target, "scopeRef");
                requirement = requirement with
                {
                    References = [new(new(id, scope is null ? null : ResourceScopeRef.Parse(scope), ns is null ? null : ResourceNamespace.Parse(ns)),
                        ResourceGraphNativeReference.Text(target, "version"), Uid: Guid.TryParse(ResourceGraphNativeReference.Text(target, "resourceUid"), out var uid) ? uid : null)]
                };
            }
            return new([requirement]);
        }
        public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) =>
            throw new NotSupportedException();
    }
}
