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
