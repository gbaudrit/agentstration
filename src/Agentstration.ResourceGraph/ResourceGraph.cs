using System.Text.Json;
using Agentstration.DependencyGraph;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceGraph;

public sealed record ResourceApplicationPlan(IReadOnlyList<ResourceGraphNode> Order,
    ResourceGraphValidation Validation, DependencyPlan<string> Dependencies)
{
    public bool IsComplete => Validation.IsValid && Dependencies.IsComplete;
}

/// <summary>Mutable authoring graph over native definitions; calculations do not execute family commands.</summary>
public sealed partial class ResourceGraph
{
    private static readonly JsonSerializerOptions NativeJson = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, IResourceGraphFamily> families;
    private readonly SortedDictionary<string, ResourceGraphNode> nodes = new(StringComparer.Ordinal);
    private readonly List<ResourceGraphIssue> issues = [];
    private readonly Func<ResourceScopeRef, IReadOnlyList<ResourceScopeRef>> visibleScopes;
    private readonly IResourceGraphExternalResolver? external;

    public ResourceGraph(IEnumerable<IResourceGraphFamily> families,
        Func<ResourceScopeRef, IReadOnlyList<ResourceScopeRef>>? visibleScopes = null,
        IResourceGraphExternalResolver? external = null)
    {
        ArgumentNullException.ThrowIfNull(families);
        this.families = families.ToDictionary(family => family.Kind, StringComparer.Ordinal);
        this.visibleScopes = visibleScopes ?? (scope => [scope]);
        this.external = external;
    }

    public IReadOnlyList<ResourceGraphNode> Nodes => Array.AsReadOnly(nodes.Values.ToArray());

    public ResourceGraphNode Add<TDefinition>(ScopedResourceAddress address, TDefinition nativeDefinition, ResourceGraphEvidence? evidence = null) =>
        Add(address, JsonSerializer.SerializeToElement(nativeDefinition, NativeJson), evidence);

    public ResourceGraphNode Add(ScopedResourceAddress address, JsonElement nativeDefinition, ResourceGraphEvidence? evidence = null) =>
        AddNode(address, nativeDefinition, evidence, catalog: null);

    private ResourceGraphNode AddNode(ScopedResourceAddress address, JsonElement nativeDefinition, ResourceGraphEvidence? evidence,
        string? catalog)
    {
        if (nodes.Count >= 10_000) throw new InvalidOperationException("resource_graph_node_limit");
        var node = new ResourceGraphNode(this, address, nativeDefinition.Clone(),
            families.GetValueOrDefault(address.Kind), evidence, catalog);
        if (!nodes.TryAdd(node.Id, node))
            issues.Add(new(address, "", "", address.Kind, "", "duplicate-resource"));
        return node;
    }

    public Task<ResourceGraphValidation> ValidateAsync(CancellationToken cancellationToken = default) =>
        ValidateAsync(closure: null, cancellationToken);

    private async Task<ResourceGraphValidation> ValidateAsync(ClosureLookups? closure, CancellationToken cancellationToken)
    {
        var result = new List<ResourceGraphBinding>();
        var errors = new List<ResourceGraphIssue>(issues);
        foreach (var node in nodes.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            errors.AddRange(node.Issues);
            if (node.Family is null)
            {
                errors.Add(new(node.Address, "", "", node.Address.Kind, "", "unsupported-resource-kind"));
                continue;
            }
            foreach (var requirement in node.Description.Requirements)
            {
                if (requirement.References.Count == 0 && requirement.ExternalSelector is not null)
                {
                    result.Add(new(node.Address, requirement.Name, "", ResourceGraphBindingState.UnverifiedExternal, requirement.OrdersApplication));
                    AddIssue("external-reference-unverified");
                    continue;
                }
                if (requirement.References.Count < requirement.Minimum)
                    AddIssue("required-binding-missing");
                if (requirement.Maximum is { } maximum && requirement.References.Count > maximum)
                    AddIssue("requirement-cardinality");
                if (requirement.References.Distinct().Count() != requirement.References.Count) AddIssue("duplicate-binding");
                foreach (var reference in requirement.References)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var lookup = Lookup(node, requirement, reference, closure);
                    var scopes = lookup.VisibleScopes;
                    var targetKind = lookup.TargetKind;
                    var explicitScope = reference.Resource.ScopeRef;
                    if (explicitScope is { } owner && !scopes.Contains(owner)) { AddIssue("reference-outside-scope"); continue; }
                    if (closure?.IssueFor(lookup) is { } closureIssue)
                    {
                        var state = closureIssue switch
                        {
                            "catalog-reference-promised" => ResourceGraphBindingState.UnverifiedExternal,
                            "reference-unavailable" => ResourceGraphBindingState.Unavailable,
                            _ => ResourceGraphBindingState.Invalid
                        };
                        result.Add(new(node.Address, requirement.Name, "", state, requirement.OrdersApplication));
                        AddIssue(closureIssue);
                        continue;
                    }
                    var matches = FindNodes(lookup);
                    if (matches.Length > 1) { AddIssue("reference-ambiguous"); continue; }
                    if (matches.Length == 1)
                    {
                        var target = matches[0];
                        if (target.CatalogPublicationFingerprint is not null && closure?.HasObservedExisting(lookup) == true)
                        { AddIssue("catalog-reference-incompatible"); continue; }
                        if (target.Evidence is null && (reference.Uid is not null || reference.Generation is not null))
                        {
                            result.Add(new(node.Address, requirement.Name, target.Id, ResourceGraphBindingState.UnverifiedExternal, requirement.OrdersApplication));
                            AddIssue("physical-reference-unverified");
                            continue;
                        }
                        if (!MatchesEvidence(reference, target.Evidence)) { AddIssue("reference-pin-mismatch"); continue; }
                        if (DeclarationMismatch(target, requirement, reference) is { } mismatch) { AddIssue(mismatch); continue; }
                        if (reference.Output is { } output)
                            result.Add(new(node.Address, requirement.Name, OutputId(target.Id, output), ResourceGraphBindingState.DeferredOutput, requirement.OrdersApplication)
                            { TargetAddress = closure is null ? null : target.Address });
                        else result.Add(new(node.Address, requirement.Name, target.Id,
                            target.Evidence is null ? ResourceGraphBindingState.Declared : ResourceGraphBindingState.Persisted, requirement.OrdersApplication)
                        { Evidence = closure is null ? null : target.Evidence, TargetAddress = closure is null ? null : target.Address });
                        continue;
                    }
                    // Output promises always need their producer declaration, not a same-name resource join.
                    if (reference.Output is not null) { AddIssue("output-producer-missing"); continue; }
                    var found = closure is null
                        ? await ResolveExternalAsync(lookup, cancellationToken)
                        : await closure.GetExternalAsync(lookup, cancellationToken);
                    if (found is null)
                    {
                        var state = external is null ? ResourceGraphBindingState.UnverifiedExternal : ResourceGraphBindingState.Unavailable;
                        result.Add(new(node.Address, requirement.Name, "", state, requirement.OrdersApplication));
                        AddIssue(external is null ? "external-reference-unverified" : "reference-unavailable");
                    }
                    else if (!MatchesAddress(lookup, found.Address) || !MatchesEvidence(reference, found.Evidence)
                        || closure is not null && !HasVerifiedExternalEvidence(lookup, found))
                        AddIssue("reference-pin-mismatch");
                    else if (reference.Version is { } selected && found.Evidence.Version != selected && !found.Publications.Contains(selected, StringComparer.Ordinal))
                        AddIssue("publication-unavailable");
                    else
                    {
                        var target = found.PublicationAddress ?? found.Address;
                        result.Add(new(node.Address, requirement.Name, Id(target), ResourceGraphBindingState.Persisted, requirement.OrdersApplication)
                        { Evidence = closure is null ? null : found.Evidence, TargetAddress = closure is null ? null : target });
                    }
                }

                void AddIssue(string code) => errors.Add(new(node.Address, requirement.Name, requirement.Description,
                    requirement.TargetKind, requirement.SourceField, code));
            }
        }
        return new(result.AsReadOnly(), errors.OrderBy(error => Id(error.Resource), StringComparer.Ordinal)
            .ThenBy(error => error.Requirement, StringComparer.Ordinal).ThenBy(error => error.Code, StringComparer.Ordinal).ToList().AsReadOnly());
    }

    public Task<ResourceApplicationPlan> GetApplicationPlanAsync(CancellationToken cancellationToken = default) =>
        GetApplicationPlanAsync(closure: null, cancellationToken);

    private async Task<ResourceApplicationPlan> GetApplicationPlanAsync(ClosureLookups? closure, CancellationToken cancellationToken)
    {
        var validation = await ValidateAsync(closure, cancellationToken);
        var ids = nodes.Keys.ToList();
        var edges = new List<DependencyEdge<string>>();
        foreach (var node in nodes.Values)
            foreach (var output in node.Description.Outputs)
            {
                var id = OutputId(node.Id, output.Name);
                ids.Add(id);
                edges.Add(new(id, node.Id));
            }
        var declaredIds = ids.ToHashSet(StringComparer.Ordinal);
        foreach (var binding in validation.Bindings.Where(binding => binding.OrdersApplication))
            if (declaredIds.Contains(binding.TargetId)) edges.Add(new(Id(binding.Source), binding.TargetId));
        var dependencies = new DependencyGraph<string>(ids, edges, StringComparer.Ordinal, cancellationToken).GetApplicationPlan(cancellationToken);
        var cycleIssues = new List<ResourceGraphIssue>();
        foreach (var cycle in dependencies.Cycles)
            foreach (var binding in validation.Bindings.Where(binding => binding.OrdersApplication
                && cycle.Contains(Id(binding.Source), StringComparer.Ordinal) && cycle.Contains(binding.TargetId, StringComparer.Ordinal)))
            {
                var requirement = nodes[Id(binding.Source)].Description.Requirements.Single(item => item.Name == binding.Requirement);
                cycleIssues.Add(new(binding.Source, requirement.Name, requirement.Description, requirement.TargetKind, requirement.SourceField, "dependency-cycle"));
            }
        if (cycleIssues.Count != 0) validation = validation with { Issues = validation.Issues.Concat(cycleIssues).ToList().AsReadOnly() };
        return new(dependencies.Order.Where(nodes.ContainsKey).Select(id => nodes[id]).ToList().AsReadOnly(), validation, dependencies);
    }

    public static string Id(ScopedResourceAddress address) => string.Join(':',
        new[] { address.ScopeRef.Value, address.Namespace.Value, address.Kind, address.Name }.Select(Uri.EscapeDataString));

    private static string OutputId(string producer, string output) => producer + ":output:" + Uri.EscapeDataString(output);
    private static bool HasVerifiedExternalEvidence(ResourceGraphLookup lookup, ResourceGraphExternalTarget target) =>
        target.Evidence.Uid != Guid.Empty && (target.Evidence.Generation is >= 1
            || target.Evidence.Generation is null && lookup.TargetKind == "Flow"
                && lookup.Reference.Resource.ScopeRef == target.Address.ScopeRef
                && lookup.Reference.Version is { Length: > 0 } version && target.Evidence.Version == version
                && !string.IsNullOrWhiteSpace(target.Evidence.ETag));

    private static bool MatchesEvidence(ResourceGraphReference reference, ResourceGraphEvidence? evidence) =>
        (reference.Uid is null || evidence?.Uid == reference.Uid) && (reference.Generation is null || evidence?.Generation == reference.Generation);

    internal bool Owns(ResourceGraphNode node) => nodes.TryGetValue(node.Id, out var registered) && ReferenceEquals(node, registered);
}

public sealed record ResourceGraphOutputHandle(ResourceGraphNode Producer, string Name);

public sealed class ResourceGraphNode
{
    private readonly ResourceGraph graph;
    private readonly Dictionary<string, ResourceGraphIssue> issues = new(StringComparer.Ordinal);
    internal ResourceGraphNode(ResourceGraph graph, ScopedResourceAddress address, JsonElement definition,
        IResourceGraphFamily? family, ResourceGraphEvidence? evidence, string? catalog)
    {
        this.graph = graph; Address = address; NativeDefinition = definition; Family = family; Evidence = evidence; CatalogPublicationFingerprint = catalog;
        Description = Describe();
    }

    public string Id => ResourceGraph.Id(Address);
    public ScopedResourceAddress Address { get; }
    public JsonElement NativeDefinition { get; private set; }
    public ResourceGraphEvidence? Evidence { get; }
    public string? CatalogPublicationFingerprint { get; }
    public ResourceGraphDescription Description { get; private set; }
    internal IResourceGraphFamily? Family { get; }
    internal IEnumerable<ResourceGraphIssue> Issues => issues.Values;

    internal void CopyIssuesTo(ResourceGraphNode copy)
    {
        foreach (var (key, issue) in issues) copy.issues.Add(key, issue);
    }

    public ResourceGraphNode Uses(string requirementName, ResourceGraphNode target, string? version = null)
    {
        ArgumentNullException.ThrowIfNull(requirementName);
        ArgumentNullException.ThrowIfNull(target);
        return Bind(requirementName, target, target.Address.Kind,
            new(new(target.Address.Name, target.Address.ScopeRef, target.Address.Namespace), version));
    }

    public ResourceGraphOutputHandle Output(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new(this, name);
    }

    public ResourceGraphNode Uses(string requirementName, ResourceGraphOutputHandle target)
    {
        ArgumentNullException.ThrowIfNull(requirementName);
        ArgumentNullException.ThrowIfNull(target);
        var produced = target.Producer.Description.Outputs.SingleOrDefault(output => output.Name == target.Name);
        if (produced is null)
        {
            var requirement = Description.Requirements.SingleOrDefault(item => item.Name == requirementName);
            issues[requirementName] = new(Address, requirementName, requirement?.Description ?? "", requirement?.TargetKind ?? "",
                requirement?.SourceField ?? "", "output-not-declared");
            return this;
        }
        return Bind(requirementName, target.Producer, produced.Kind,
            new(new(target.Producer.Address.Name, target.Producer.Address.ScopeRef, target.Producer.Address.Namespace),
                Output: target.Name, ProducerKind: target.Producer.Address.Kind));
    }

    private ResourceGraphNode Bind(string requirementName, ResourceGraphNode target, string targetKind, ResourceGraphReference reference)
    {
        var requirement = Description.Requirements.SingleOrDefault(item => item.Name == requirementName);
        string? code = requirement is null ? "unknown-requirement" : targetKind != requirement.TargetKind ? "target-kind-mismatch"
            : !graph.Owns(this) || !graph.Owns(target) ? "target-outside-graph" : Evidence is not null ? "persisted-definition-read-only" : null;
        if (code is null && requirement!.References.Count > 0 && requirement.Maximum == 1
            && requirement.References.Any(existing => existing.Resource.Name != reference.Resource.Name
                || (existing.Resource.Namespace ?? Address.Namespace) != target.Address.Namespace
                || existing.Resource.ScopeRef is { } scope && scope != target.Address.ScopeRef || existing.Uid is not null
                || existing.Version != reference.Version || existing.Output != reference.Output || existing.ProducerKind != reference.ProducerKind))
            code = "conflicting-native-reference";
        if (code is not null)
            issues[requirementName] = new(Address, requirementName, requirement?.Description ?? "", requirement?.TargetKind ?? "",
                requirement?.SourceField ?? "", code);
        else
        {
            try
            {
                NativeDefinition = Family!.Bind(NativeDefinition, requirementName, reference).Clone();
                issues.Remove(requirementName);
                Description = Describe();
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or FormatException)
            { issues[requirementName] = new(Address, requirementName, requirement!.Description, requirement.TargetKind, requirement.SourceField, "native-binding-invalid"); }
        }
        return this;
    }

    private ResourceGraphDescription Describe()
    {
        try { return Family?.Describe(NativeDefinition) ?? new([]); }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            issues[""] = new(Address, "", "", Address.Kind, "", "invalid-native-definition");
            return new([]);
        }
    }
}
