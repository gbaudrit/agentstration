# Embedding resource relationships

`ResourceRelations` is a read-only Console component using the System Explorer
LikeC4 island, authorized progressive stream, ToolSet access summaries and exact
provenance. The shared Console resource layout automatically offers it as a
**Relations** section on saved resources with independently inventoried graph roots,
including namespaced/governed details already using that layout. Resource screens
and canonical routes remain unchanged.

## Selected resource preview

The shared layout composes `ConsoleResourceRelations`, which connects two independent
components: the graph workspace and the common `ConsoleResourcePreview` host. The
graph exposes an optional `SelectedResourceContent` render fragment; its selection
contains the exact node and a metadata fallback. It has no family Preview dispatch.
The Console adapter translates the node into a `ScopedResourceAddress` and a neutral
`ResourcePreviewExpectation`. Neither the common preview host nor family Preview
components consume graph nodes or depend on the graph component.

```mermaid
flowchart LR
    Layout[Common Console layout] --> Adapter[ConsoleResourceRelations]
    Adapter --> Graph[ResourceRelations]
    Adapter --> Preview[ConsoleResourcePreview]
    Preview --> Family[Existing family Preview]
    Family --> Summary[Existing family Summary]
```

The host supports Agent, Flow, Extension registration, Connected Service/Operation,
Data Source/Profile/Query, Knowledge Source, model/runtime profiles, Model Provider,
Schema, Storage/Type, Tool/Definition/Provider/Set, Function Kind, Transformation
Function and Trigger. The resource-scope inventory reuses this same dispatch while
preserving its existing authorized quick-action destinations. Other list families
retain their current adapters. `ActorContext` supplies navigation context for list
consumers without an expectation; it never falls back to the resource owner.

Each family keeps its existing client, authorization, Summary and quick actions.
The optional expectation carries the consumer's actor context and observed UID,
generation/ETag. A changed identity or saved state is unavailable until refresh;
it never opens a recreated homonym or newer definition in place of selected evidence.
Context changes and lost read permission clear the preview and cancel pending reads.
No generic resource loader, reflection-based family resolver or graph-aware Preview
base class is introduced.

Canonical current definitions use saved previews. A grouped recorded generation
also qualifies when the already-authorized represented definition proves the same
UID, owner, namespace, kind, name and generation; its observed ETag is retained in
the preview expectation. Older/unproven generations, publications and unsupported
families render the supplied metadata fallback; no
current-definition read substitutes for historical evidence. Recentering, exact
link provenance and expandable technical details remain graph-owned. Previews mount
only on selection, inside the existing inline/fullscreen drawer. The list-specific
`ResourceCollectionPreview` and its `#preview/...` navigation are not embedded there.
Registration Preview offers no enrollment-management action from the graph.

To support another family, add its existing Preview to `ConsoleResourcePreview`
and honor the neutral optional expectation before showing its Summary. Neither the
graph component nor resource screens need changing. Preview support is independent
from automatic Relations-section activation and graph inventory coverage.

## Automatic resource section

`ConsoleResourceDetailsTemplate` owns the localized `#relations` entry and composes
`ConsoleResourceRelations` as its content. Its central condition checks a covered resource kind, a nonempty saved
UID, a known owner and the existing Console navigation actor context. Activation
belongs only in the layout, not individual resource screens. Screens using a
different layout must first adopt the common template.

Covered canonical roots are `Agent`, `AgentRevision`, `AgentDeployment`, `Flow`,
`ModelProfile`, `ModelProvider`, `RuntimeProfile`, `ToolProvider`, `ToolDefinition`,
`Tool`, `ToolSet`, `Schema`, `ConnectedServiceType`, `ConnectedServiceOperationType`,
`ConnectedService`, `ConnectedServiceOperation`, `StorageType`, `Storage`,
`DataSourceProfile`, `DataSource`, `DataSourceQuery`, `KnowledgeSource`,
`Knowledge`, `KnowledgeBinding`, `KnowledgeInstance`, `Store`, `StoreProfileDefinition`,
`Projection`, `FunctionKind`, `TransformationFunction`, `Trigger` and `System`.

The list follows resources independently inventoried as `resource:<uid>` roots
by the authorized family contributors. DataSpaces, materializations, observed
Models, Tool categories, Packs, Sources and Entries do not have this coverage yet.
Parameter/Secret identities and Extension registrations only encountered through
another resource do not establish independently inventoried roots. Native
publications addressed by parent/version (for example Schema versions and
Knowledge Snapshots) remain available inside their parent's graph rather than
being assigned an invented resource root. Preview support does not widen coverage.

The layout composes family additional sections, preserving the standard
Overview/Definition/Access/YAML destinations. `relations` is reserved by the
layout when enabled; a competing family entry is rejected rather than silently
replacing either region. Creation, pending resources and absent actor context do
not establish a graph root, and the owner is never used as an actor fallback.

The shared template mounts the section on first visit and retains it while
hidden. Switching sections preserves the definition form and draft guard.
Accepted resource generation/ETag, exact identity or actor changes remount the
observation using saved metadata; typing in a form does not refresh the graph.
The component retains its own direction/expansion/refresh and stale-response
protections. Direct fragment navigation retains owner, namespace and actor query
coordinates. Display-only scope badges do not affect graph authorization.

## Knowledge and memory

A Knowledge definition shows its units and exact published versions. For a given
publication, the diagram uses one card for a unit and its visible local bindings.
The card links to the publication and the bindings and shows their recorded Data
Sources, borrowed Stores or provisioning profiles, and any active reviewed Tool
offer. The link inspector retains the binding that provides each target. A
structured Data Source leads to its configured destination Store through
**Writes to Store**. A Store leads to its configured Storage generation. A saved
Knowledge instance shows the targets of its ready units. Select **Usages** on a
Knowledge definition to trace its versions and bindings to the Agents that reference
them.

Agent definitions and revisions show the chosen binding and exact Knowledge
publication. **Uses through tools** identifies configured access through operations
selected from the exact reviewed offer. Open the link to see each callable alias
and its unit in that publication. The contributor derives these paths from the
Agent's selection and binding. A shared Data Source alone cannot establish one.
The relationship inspectors render the authorized paths supplied by the graph.
When no tool path can be inspected, the recorded publication reference remains.

Each configured private memory operation
appears under its callable alias with a link to the chosen Store or provisioning
profile. The graph derives these aliases from saved Agent requirements and the
exact Store profile publication. The provider Tool and the concrete invocation
target are resolved at admission.

On initial load, Knowledge displays six levels, Agents display five and Data
Sources display two so that Storage behind a structured acquisition is visible
when authorized. Other resource relationships open at one level.

## Overview relationship map

The shared Console details layout shows a compact relationship map in saved
Agent, Data Source and Knowledge overviews. The map uses the authorized
SystemGraph stream and the same diagram renderer as Relations. A published Flow
appears as a caller when a recorded call targets an Agent revision. Its link
retains the exact call evidence. The outgoing map follows the saved Knowledge
publication, its selected local binding, and the Data Source, Store and backing
Storage each unit uses.
Shared targets appear once. Select a Knowledge link to expand the authorized
Tool-to-unit cards. The accessible link list opens the same detail, and
**View all relationships** switches to the Relations section of the same resource.

On a Knowledge overview, the **Version** button in the map toolbar shows the
active publication. Open it to choose another publication from the menu over the
graph. The choice carries over to the full-screen map and the Relations section.

The projection defines the included kinds and transitions in one place. Flow
callers and the downstream neighborhood have separate selection bounds, and the
interface marks a limited observation.

## Relationship workspace

Use **Definition and versions** to select the definition and any combination of
authorized publications of the focused resource. Use **Definition only** to select
the definition in one action. With only the definition selected, the graph and list show definitions and their declared units. A
recorded generation contributes a link only when it matches the visible saved
definition. Each selected publication retains its own dependency and usage
paths. Choices combine with depth and resource type filters and are preserved
in fullscreen. Changes reuse the current observation.

The product labels this workspace **Relations**; renderer/architecture terminology
is not part of its heading. The compact toolbar switches dependencies/usages,
visual depth and Graph/List presentation. Visible-resource counts describe the
current authorized window, never global inventory. Type labels are localized for
known families; unknown protocol kinds retain their exact name.

The command band contains direction, depth, type filters, Graph/List selection,
visible-resource counts, refresh and fullscreen. The page already identifies the
resource and section, so the embedded widget does not repeat their visible titles;
it retains an accessible heading for the fullscreen dialogue.

**Show technical resources** is off by default in Relations and every Explorer
perspective, including the resource/link inventories and fullscreen. The shared
presentation policy masks StorageType, ConnectedServiceType,
ConnectedServiceOperationType, FunctionKind, ModelProvider, ToolProvider and
ExtensionRegistration by kind, regardless of owner, namespace, name or version.
Profiles, schemas, selected versions/deployments and declared external services
remain visible. The exact focused root is always retained. The localized counter
reports masked nodes in the received observation, not a global count.

Changing this filter never reads metadata again or modifies the received graph or
JSON export. It preserves fullscreen, docking and search; a changed actor/resource
resets it. A newly masked selection closes its preview. Technical nodes do not
consume the visual window budget. Only witnessed directed paths through masked
technical nodes may be contracted, with a localized **Via technical resources**
label, bounded cycle-safe traversal and all original edge evidence in inspection.
No direct executable dependency is asserted. The separate details control restores
version/intermediate presentation independently of technical-resource visibility.

Type filters apply to the graph and accessible list without another stream read.
The focused root always stays visible. Depth is calculated before masking types,
so an Extension at level 3 remains available when its level-2 provider is hidden.
Individual type masks remove their resources and incident links; they do not
invent shortcuts. The technical-resource policy described above is separate. Hidden types do not consume the 80-resource display budget.
Counts with a denominator describe the received authorized neighborhood at the
selected depth, never global inventory. Filters survive refresh, direction/view
changes and fullscreen; a new actor or resource resets them. Hiding the selected
resource closes its preview. Exact received metadata remains unmodified.

Connected Service Operation definition nodes expose their governed `Definition.DisplayName`
with a technical-name fallback. Exact UID/name, generation pins and dependency edges
remain unchanged; the renderer never guesses labels from operation IDs.

Current Model Profile definitions expose their explicitly declared Model Provider
reference, and Model Provider definitions expose their referenced Extension
registration metadata. Three visual levels from an Agent can therefore show
Agent → Model Profile → Model Provider → Extension. The family resolver preserves
owner/namespace semantics and refuses ambiguous or out-of-scope references.
Ordinary graph authorization still applies to every endpoint and binding owner;
Discover alone cannot disclose a provider's extension binding. These live declared
relations do not assert a historical pin or execution availability. Provider
options, endpoints, credentials and Secret values are not exported or redeemed.

The canvas takes the whole content width. Large graphs open around the focused
resource at a readable scale; Fit shows the complete graph and Center view
returns the camera to the focused resource. Camera changes never alter the graph
or its canonical layout coordinates. Known resource kinds are localized in the
diagram as well as the list and inspector. Resource and link inspection opens in
an overlay drawer only on selection or an explicit Details action. Technical
identities and exact provenance remain available inside expandable details. A
renderer failure opens the same authorized resources in the styled accessible
list; failure never causes a broader data read.

**Full screen** maximizes this same workspace in the application's shared
`ModalFrame`, above global navigation. Native dialogue behavior supplies the
modal keyboard boundary and Escape; the maximize control regains focus after
restoring if the resource URL is unchanged. Navigation and resource-coordinate
changes close the surface. Direction, depth, selection, presentation and the
received observation remain in the owning component; moving between inline and
maximized presentation remounts/refits only the renderer, without another stream
request. The modal retains the host theme and safe-area/short-viewport scrolling.
No Resource/Graph contract, route, Agent screen or write command changes.

## Minimal integration

```razor
@using Agentstration.Resources
@using Agentstration.SystemGraph.Contracts
@using Agentstration.Web.Components.ResourceRelations

<ResourceRelations Context="actorContext"
                   Namespace="resource.Namespace"
                   Root="@SystemGraphIds.Definition(resource.Uid)" />
```

For manual embedding in a host outside the automatic Console layout, persisted resource screens follow the [resource-screen authoring guide](../ux/resource-screen-authoring.md)
and compose `ConsoleResourceDetailsTemplate`. Declare a primary `relations` entry
in its `AdditionalSections` and render the component from `AdditionalContent` for
that path. Preserve any existing family sections and fragments. Do not replace
`Sections`, `Content`, or the standard Overview/Definition/Access/YAML sections.

```razor
<ConsoleResourceDetailsTemplate ...
    AdditionalSections="resourceSections">
    @* Keep the screen's other named regions. *@
    <AdditionalContent Context="path">
        @if (path == "relations")
        {
            <ResourceRelations Context="actorContext"
                               Namespace="resource.Namespace"
                               Root="@SystemGraphIds.Definition(resource.Uid)" />
        }
    </AdditionalContent>
</ConsoleResourceDetailsTemplate>
```

The screen supplies `resourceSections`, including
`new ResourceNavigationItem("relations", localizedRelationsLabel, "hierarchy")`;
use its existing bilingual catalog for the label. Only offer the section for a
saved resource with a known nonempty UID, never an unsaved creation draft. The
template mounts additional sections on first visit and retains their hidden panes;
therefore ordinary Overview visits do not start a graph request. Its existing
fragment navigation owns `#relations`, keyboard/mobile navigation and draft leave
protection. This component does not parse or rewrite the resource page URL.

Do not declare this manual section on covered resources using the Console layout:
their adapter already owns it. The Console adapter owns physical resource identity,
while `PresentationScopeRef` is display-only and must not be passed as the actor
context. Use the screen's current authorized actor context.

The host supplies the current authorized **actor context**, independently of the
resource owner. A Workspace actor inspecting an Instance resource retains its
Workspace permissions. Namespace selects the root; authorized neighbors can cross
namespaces. Root uses an exact UID-derived graph ID, never a name alone.

For a generation/publication, use `SystemGraphIds.Generation(uid, generation)` or
`SystemGraphIds.Publication(uid, version)`. Native AgentRevision resources use
their own definition node IDs. No latest-version selection, homonym rebinding or
pin rewriting occurs. A definition root can have consumers of several recorded
generations; exact generation/publication roots preserve that distinction.

The Console registers `ISystemGraphStreamClient` through the existing
`SystemExplorerApiClient`. Other hosts must supply the authorized port and
localization services. Loading starts after the first interactive render.

## Host callbacks

- `SelectedResourceContent` accepts a `ResourceRelationsSelection` (node plus metadata
  fallback). Bare `ResourceRelations` defaults to metadata inspection and requires no
  family Preview clients. Console hosts use `ConsoleResourceRelations` for standard
  preview composition; custom hosts can provide their own fragment.

- `SelectedChanged` receives the visible `SystemGraphNode` selected in the diagram
  or accessible list.
- `OpenResource` receives that exact node. Resolve a supported detail URL using
  its owner, namespace and version; do not silently open a current homonym.
- `OpenExplorer` receives a `ResourceRelationsFocus` with actor context, current
  root ID/namespace, direction and displayed depth, including local recentering.
- `InitialDirection` accepts `Dependencies` (default) or `Usages`.

After a successful resource edit, a host can call `RefreshAsync()` through its
component reference, or remount with a key based on the resource ETag. Refresh
keeps the current focus/direction/depth and obtains a new authorized observation.

Navigation buttons are offered only when their callback is supplied. Recentering
retains the actor context and uses the selected node's exact ID and namespace. A
return action restores the screen's original root. Context/root/namespace changes
clear old data and cancel its request; late results cannot restore it. Authoring,
adoption, publication and execution remain family-owned commands outside this UI.

## Exploration and rendering

The stream accepts `direction=dependencies` or `direction=usages`, requiring a
root. These follow outgoing or incoming references while retaining the original
consumer-to-dependency arrows. Focused traversal excludes lifecycle publication,
logical membership and deployment-configuration edges by default. Relations opts
in to the focused resource's own publication edges with
`includeRootPublications=true`. These edges lead from the definition to its
versions in both directions. An exact publication remains an independent root.
Default `context` preserves existing Explorer behavior. Authorization, binding/provenance checks, bounded working sets,
cancellation, heartbeats and fail-closed invalidation are shared by all modes.

The component reads one finite directional observation within existing bounds:
10,000 authorized nodes, 20,000 relations and 32 technical traversal steps. It
initially shows one **visual** level after generation grouping and ToolDefinition
contraction. Depth changes reuse received metadata, up to eight visual levels and
80 displayed nodes. Window and source truncation are reported explicitly. Family
enumeration still costs work; this is not an indexed or constant-time lookup.

ToolSets remain versioned Agent-to-Tool link provenance, never inferred C4
containers. Unselected membership cannot create a summary access grant. Selecting
a link exposes its original paths and ToolDefinition evidence. Native LikeC4
rectangles retain kind labels and gain local Tabler icons extracted from the
product sprite. Unknown kinds receive a generic icon. No authored icon URL,
external icon request or graphical field enters the semantic graph. Focused
layout is left-to-right, highlights the root and follows the application's theme.
Localized zoom/fit controls change only the viewport. A changed focused diagram
fits its new bounds after layout; theme-only changes preserve the viewport.

The accessible list works when selected explicitly or after a renderer failure. Inspection exposes
received identity, ownership and generation/publication evidence. Missing and
inaccessible roots remain indistinguishable. An empty view states only that no
relation is visible in the observed scope; global completeness is never claimed.
A stream error, sequence gap or incomplete body clears all provisional data.

## Validation and later adoption

Application tests cover direction, cycles, depth, hidden roots, revocation and
exact publication boundaries. Client/component tests cover selected ToolSet
evidence, visual limits, localization, expansion without refetching, cancellation,
context changes, callbacks and fallback. Native renderer tests cover local icons,
rectangles, layout and unchanged graph input. Temporary local browser hosts
validate the executable component.

The automatic resource section adds resource-screen UX journeys. Deferred scenario
[#1201](https://github.com/gbaudrit/agentstration/issues/1201) records its exact
routes, prerequisites and success/failure assertions alongside the existing
Explorer coverage. Its maintainer UX-validation and merged-PR gates remain in
force. Component/client regressions and temporary executable desktop/mobile smoke
are required in the implementation; no reusable Playwright journey starts here.

Focused traversal does not expand through a non-root ToolSet. Selected-member
`toolset-access` evidence connects Agents to Tools; ordinary membership cannot
create access to an unselected Tool or an unrelated ToolSet consumer.

## System Explorer inventory and selection

`/system-explorer` uses the common collection template with Resources and Links
tabs, local search, declared type filters and pagination over the received
observation. These totals describe local authorized metadata, not a complete
server inventory. The diagram retains its independent bounded window. Exact
resources/generations remain in the inventory and JSON export; the default
visual summary groups only presentation.

The inventories open in a collapsible left navigator by default. A dock control
in the inventory header places the full tables below the diagram, across the complete workspace width.
The navigator retains search, filters, pagination and the Resources/Links tabs.
Panels can close independently to maximize the canvas. The centered designer-style
toolbar only toggles the two panes, switches Graph/List presentation, and exposes
one fullscreen control. Moving the inventory remains a separate action in its
own header, with the destination indicated by its icon and accessible label.

Drag the visible separators to resize either side pane or the lower inventory.
Arrow keys adjust a focused separator by 10 pixels; Home/End reach its bounds.
Side-pane bounds reserve room for the canvas; compact workspaces use overlay
panes instead. Sizes remain local to the workspace across docking and fullscreen.
The right header contains a compact Center control and Close action; shared family
previews and operational sections scroll within the stage height.

Selecting a diagram node or inventory row opens the adjacent inspector. Selecting
a link shows its readable endpoints, source fields and exact evidence; endpoint
buttons switch to the corresponding resource preview. `ConsoleGraphResourcePreview`
adapts the selection into the same neutral `ConsoleResourcePreview` host used by
resource Relations and inventory previews. Family previews remain independent of
the graph. Current definitions and proven same-generation groups can load their
saved Summary; other versions retain received metadata. Fullscreen preserves the
selection, tab, docking and independent list queries without rereading the stream.
The native modal fills the complete viewport, with no inherited modal width,
padding or outer scrolling. Diagram and inspector share the same bounded stage;
the preview scrolls internally. Centering is a local camera action, preserves the
URL/fullscreen state and moves the graph window when needed. It does not navigate
or fetch a different neighborhood. **Explore dependencies** is a distinct inventory
action: it streams the exact selected root and its namespace inside the same
workspace, using the existing actor context. It preserves fullscreen, panel sizes
and local list state without URL navigation. Failed exploration clears previous
metadata while keeping the modal and its error visible. **All resources** returns
to the namespace inventory through the same internal loading path.

Connected Services may expose explicitly typed Standard literal HTTP(S) origins
as auxiliary external-service nodes. They use a cloud icon, neutral browser shape
and dashed border, separate from managed resources. Exact type publication and
both service/type binding-inspection permissions are required. No opaque option,
Parameter or Secret is resolved. Paths, queries and fragments are stripped and
userinfo is rejected before any graph, list or export output. The edge describes
a **current declaration**, not a historical pin, run, reachable endpoint or
provisioned deployment. External nodes have metadata inspection and a link back
to the declaring service; they have no managed-resource commands. See
[ADR-0326](../decisions/0326-system-explorer-projects-declared-external-service-origins.md).
