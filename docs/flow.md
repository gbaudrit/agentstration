# Flow definitions and execution

This legacy page is superseded by [Runtime — Flow execution](architecture/runtime/flow-execution.md), the [dynamic architecture views](architecture/runtime/dynamic-views.md), and [Flow modes](concepts/flow-modes.md).

## Transition target inputs

A transition names the source `event` and can declare a `targetInput`. Use
`input` to activate a step and `result` to return a process unit to its owning
`foreach` or `foreachArtifacts` step.

```yaml
transitions:
  - { id: start, fromStep: input, event: completed, toStep: iterate, targetInput: input }
  - { id: process, fromStep: iterate, event: process, toStep: map-item, targetInput: input }
  - { id: return, fromStep: map-item, event: completed, toStep: iterate, targetInput: result }
```

Without `targetInput`, a connection from inside the step's own process region
resolves to `result`. Other connections resolve to `input`. On either port,
`${transition.output}` is the output of the source step.

## Transform process regions

A Transform may optionally declare `processing`; the default remains an ordinary mapping:

```yaml
- type: transform
  name: fragments
  mapping: "${transition.output}"
  processing:
    partition: TextChunks
    unitSize: 2048
    maximumUnits: 32
    maximumConcurrency: 2
```

`Batches` partitions an array into batches of `unitSize` elements. `TextChunks`
partitions a string by UTF-16 characters without splitting surrogate pairs. The
executor rejects mismatched input types and more than `maximumUnits` (1–128).
`unitSize` is 1–65,536; `maximumConcurrency` is 1–16, default 1. The mapped value is
the partition input. Each unit becomes the process chain's `input`; connect the
step's `process` event to its first processor and return the final result to the
owning step's result port. `completed` continues with an array ordered by unit
ordinal, including an empty array for empty input. `error` handles a unit failure.
The Transform's output schema validates the aggregate, separately from individual
producer contracts. Worker and assignment limits can further restrict parallelism.

## Collection sources

A ForEach can iterate on a published resource output using its `source`.
The binding declares the resource, unit, offer, arguments, response array,
and read mode. For Knowledge, select a reviewed Data Source Query offer
backed by an acquisition. Snapshot Queries and discovery have separate
[selection and continuation rules](guides/knowledge-snapshot-queries.md).
Use their published Tools for those reads. The ForEach source picker only
lists compatible acquisition offers.

```yaml
source:
  kind: knowledge
  resource: { name: specimen-binding, scopeRef: /instance }
  output: specimens
  operation: list-specimens
  arguments:
    request: { pageSize: 10 }
  arrayPath: [result, page, documents]
  mode: paged
  maximumPages: 12
```

A root array uses an empty `arrayPath`. Each segment selects an object
property or a numeric index in an enclosing array. The Designer shows the
schema for items at the selected path. The arguments use the offer's caller
contract and can contain Flow expressions evaluated when the traversal starts.

On the canvas, drag the collection handle on a ForEach to a resource body
to browse its units. An existing unit port opens that unit directly. The
Input tab also offers the same controls for keyboard use. The Designer saves
the reviewed offer revision when selected. A declarative binding may use the
active offer by leaving `outputRevision` absent. Publication validates the
selection and arguments against the offer contract in both authoring paths.
If the offer declares no array, choose another offer. If a saved offer becomes
unavailable, select an authorized replacement or remove the binding to return
to `itemsMapping`. A step accepts either `source` or a materialized input.

Core freezes the arguments and records each page before the Worker receives
its items. Each read has a 30-second deadline. A page may contain up to
256 KiB and the admitted items together may occupy up to 1 MiB. The defaults
are 32 pages and 32 items across the traversal, each configurable up to 128.
A nonterminal page must advance the position even when it contains no items.
A final empty page closes the traversal. Results preserve input order across
pages and parallel child runs.

Resume an interrupted root Flow under the same initiator and scope. Core
checks current permissions and the lease before replaying a recorded page.
A retained Knowledge query holds its original acquisition and publication for
a 20-minute lease. If the ordinary four-minute cursor expires, Core can seek
the next page on that publication. Previously completed children keep their
results. Lease expiry or withdrawn access stops the traversal.

## Agent Tool call constraints

An Agent step can require a count of calls to one Tool exposure in its
pinned Agent revision. Each rule has an ID, a count operator, and a mode
that counts logical dispatches or successful outcomes.

```yaml
constraints:
  - type: toolCalls
    id: verify-evidence
    tool: verify-source
    operator: exactly
    countMode: successful
    count: 2
    retries: 1
    correction: Verify the two sources before answering.
```

Core enforces a maximum before dispatch. When a minimum is missing, Core
uses the configured correction or supplies a default. The retry budget and
recorded calls are durable for each step invocation. Tool access continues
to come from the Agent revision and its existing authorization.

Choose a synchronous Tool that does not require approval. The Designer,
validation and publication resolve one exposure on the selected Agent revision.
When several Tools share a display name, use the catalogue ID shown alongside
it. A saved UID or generation must still match. If the Tool has changed,
review the available choices and select the intended exposure again.
Publication records its ID, UID and generation.

Choose `exactly`, `atLeast` or `atMost` and a count from 0 to 128.
The `dispatched` mode counts a logical dispatch even if its execution fails.
The `successful` mode counts confirmed successes and reserves capacity while a
call is in flight. A denied call contributes to neither count. Each rule has
its own budget of 0 to 10 corrections. Exhausting it routes the step to
`error` with `agent_constraint_tool_count_unsatisfied`.
