# Resource graphs and dependency calculation

Resource graphs describe a system before or after its resources exist. They
reuse native definitions and keep logical references separate from physical
identity. Consumers can reuse the family descriptions through explicit adapters.
Bootstrap and SystemGraph integration are outside this library increment. The
calculation engine has no dependency on either consumer or a renderer.

## Projects

| Project | Responsibility |
| --- | --- |
| `Agentstration.DependencyGraph` | Generic directed dependencies, cycles, traversal, order and layers |
| `Agentstration.ResourceGraph.Contracts` | Family contributions, named requirements, references and diagnostics |
| `Agentstration.ResourceGraph` | Native authoring graph, binding validation and application projection |

Families implement `IResourceGraphFamily` beside their native definitions. A
contribution describes requirements and writes supported bindings into those
definitions. The structural engine has no resource-kind switch.

## Named requirements and bindings

An Agent's `model` requirement explains why a ModelProfile is needed. It exists
when the Agent is added, even if its native `modelProfile` reference is absent.
`Uses("model", target)` names the slot it satisfies:

```csharp
using Agentstration.Agents;
using Agentstration.Models;
using Agentstration.Resources;

var graph = new Agentstration.ResourceGraph.ResourceGraph(
    [new AgentResourceGraphFamily(), new ModelProfileResourceGraphFamily()]);

var agent = graph.Add(
    new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default,
        "Agent", "assistant"),
    new { displayName = "Assistant", instructions = "Help the user." });

var model = graph.Add(
    new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default,
        "ModelProfile", "model"),
    new { provider = new { name = "existing-provider" } });

agent.Uses("model", model);
var validation = await graph.ValidateAsync(cancellationToken);
var application = await graph.GetApplicationPlanAsync(cancellationToken);
```

This example intentionally leaves the provider and default RuntimeProfile
external. Without an authorized external resolver, their status is unverified
and `application.IsComplete` is false. Naming a target is not evidence that it is
available or authorized. Inspect `validation.Issues`, which carries the resource,
requirement name, description, expected kind, source field and stable code.

The native definition now contains the `modelProfile` reference. There is no
second editable dependency declaration. Existing conflicting native references
are diagnosed; saved snapshots with physical evidence are read-only. For
versioned selections, supply an explicit version, for example
`agent.Uses("toolSets", toolSet, version: "1.0.0")`. Collection bindings supported
by a family append native entries; domain-specific edits still belong to that
family.

Add all nodes and bindings before calculating. The mutable authoring graph is
caller-confined and must not be changed concurrently with asynchronous validation.

## States and application order

- **Declared:** the target exists logically in this graph, without a physical UID.
- **Persisted:** matching physical metadata is provided or an authorized resolver
  verifies an external target.
- **Deferred output:** a declared instruction promises a compatible named output.
- **Unverified external:** an authored reference remains unchecked.
- **Unavailable/invalid:** a required target cannot be used or the binding is invalid.

A logically resolved dependency can precede physical creation. The application
projection uses only requirements with `OrdersApplication`; it does not infer a
lifecycle policy from display labels. Publication selectors and physical
UID/generation pins are checked separately. Missing historical evidence never
falls back to a newly created same-name resource.

The default visible scope set contains the owner only. Supply the consumer's
existing scope hierarchy and authorized external resolution port for inherited
references. Neither a name match nor an external resolver callback grants
permission. Do not expose native definitions or diagnostics across an HTTP/UI
boundary without the consumer's normal authorization.

## Family coverage and consumer integration

The initial family descriptions cover Agent, ModelProfile, ModelProvider,
Schema, Storage, ConnectedService, DataSource and KnowledgeSource. This does not
claim every possible reference inside those definitions or opaque options is
modeled. Add coverage with the family, not a kind catalogue in the algorithm layer.

Consumers instantiate the family contributions they need. Bootstrap and
SystemGraph adapters are deferred: this increment changes no application service,
composition registration, preview, preparation, execution, transport or rendering.
A persisted consumer must retain immutable historical publication pins rather
than reconstructing them from mutable authoring descriptions.

The library supports named output promises through
`consumer.Uses("source", producer.Output("records"))`. A producer's family declares
its outputs and a consumer's family writes the corresponding native selector.
No physical UID is invented and calculation performs no discovery or acquisition.
Native extension-ID and contribution selectors remain unverified external
requirements until an authorized consumer boundary verifies them.

The earlier SystemGraph adaptations are retained on
`codex/resource-graph-integration-base`; the Bootstrap adapter, discovery-instruction
description and Nantes integration tests are retained separately in
[PR #1477](https://github.com/gbaudrit/agentstration/pull/1477), based on that integration
branch. They are not prerequisites for using these libraries from `main`. Bootstrap
must supply its actual scope hierarchy, profile-binding substitution and native
validation/execution boundaries when that integration is resumed.

## Reuse for task dependencies

Task planning can reference only `Agentstration.DependencyGraph`:

```csharp
var graph = new Agentstration.DependencyGraph.DependencyGraph<string>(
    ["A", "B", "C"],
    [new("C", "A"), new("C", "B")],
    StringComparer.Ordinal);

var plan = graph.GetApplicationPlan(cancellationToken);
// Layers: [A, B], then [C]. Order: A, B, C.
```

The comparer defines both identity and stable order. Duplicate nodes and missing
edge endpoints invalidate the plan; repeated edges are idempotent. Cycles are
reported as strongly connected components, separately from downstream blocked
nodes. An incomplete result may contain an orderable prefix, never an arbitrary
executable tail. Always check `IsComplete` before treating it as a complete plan.

`DependenciesOf`, `ConsumersOf` and `Subgraph` provide directed traversal and an
induced subgraph. Traversal excludes the root, including on cycles. Operations
support cancellation. The current safety ceilings are 100,000 input node entries
and 500,000 input edges; the resource authoring graph additionally limits itself
to 10,000 nodes.

Layers identify structural independence. Worker assignment, prior task results,
retries, failure propagation, quotas and actual parallel execution remain with
the task system.

See [ADR-0294](../decisions/0294-resource-graphs-project-named-requirements-onto-pure-dependency-algorithms.md),
[feature #1473](https://github.com/gbaudrit/agentstration/issues/1473) and
[algorithm task #1474](https://github.com/gbaudrit/agentstration/issues/1474).
