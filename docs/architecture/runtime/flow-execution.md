# Flow execution

A submitted Entry is resolved to an exact immutable Flow version. Work creates functional state; the Flow engine creates a durable FlowRun; Agent steps invoke Runtime; results and events are projected back into Work and Workplace. The canonical behavioral scenarios are [Submit Work](dynamic-views.md#submit-work), [Execute Flow](dynamic-views.md#execute-flow), and [Execute Tool](dynamic-views.md#execute-tool); the [interactive L3 view](../interactive.mdx) owns the structural relationships.

Draft Runs retain the exact draft revision, definition hash, and immutable snapshot. Published Runs resolve an immutable semantic Flow version. Continuations create a new FlowRun and link it to the terminal predecessor.

## Resuming a sequential Flow after a Tool call

A published, standalone root Flow opts in with the metadata entry `flow.deferredTools: "true"`. Execution material `1.5` requires a sequential orchestration with `includeFullHistory: false`, exact published Agent revisions and at least one deferred Tool or bound Tool approval. Each subsequent participant receives only its predecessor's validated output. The last participant supplies the Flow output.

When a participant suspends, the whole assignment releases its Worker slot. The protected checkpoint records the participant position, ordered revision identities, predecessor output and suspended session. A compatible Worker verifies the revisions and restores the same Flow Run at that participant with the ordered Tool results. Completed participants stay complete. Cancelling the Run revokes the assignment and discards the protected continuation.

The orchestration timeout starts at persisted Flow Run creation. The [approval and dispatch timing rules](agent-execution.md#deferred-tool-timing) apply across participants and attempts. A restart or a new Worker does not reset the budget. This path supports approvals bound to Tool calls. Full history, concurrent and routed execution, nested re-suspension, standalone input or approval checkpoints, protected inputs and transient Runs are outside this contract.

## Flows launched by Tools

A deferred Tool can launch a separately scheduled Flow with its own Worker slot. The server binds the child to the parent assignment scope and ID, logical call ID and effect attempt. The child keeps a stable identity for that call and cannot outlive the owning attempt's deadline. Cancellation or expiry of the owning attempt stops an active child. A child that already completed retains its terminal state, and its result cannot resume a cancelled parent.

An Immediate Tool passes its absolute deadline to the Flow it launches. Tool-launched Flows cannot request external input. Independently submitted root Flows keep their own lifecycle. See [ADR-0307](../../decisions/0307-durable-tool-dispatch-preserves-run-authority.md).

## Execution context in expressions

Flow mappings and conditions can read a bounded execution context in addition to `input`, `steps.*`, and `transition.output`:

| Expression | Value |
| --- | --- |
| `${execution.flowRunId}` | Current persisted FlowRun identity. |
| `${execution.rootFlowRunId}` | Root identity for the current FlowRun tree; equal to `flowRunId` for a root Run. |
| `${execution.parentFlowRunId}` | Direct parent identity, or JSON `null` for a root Run. |
| `${execution.stepName}` | Name of the step currently evaluating the expression. |
| `${execution.correlationId}` | Durable correlation identity of the FlowRun, or JSON `null` when absent. |

These values are server-owned and cannot be supplied through the Flow input. For example, a producer can preserve Artifact lineage when calling a Storage Flow:

```yaml
inputMapping:
  stagedArtifactId: "${steps.seal.output.artifactId}"
  producerFlowRunId: "${execution.flowRunId}"
  producerFlowStepId: persist
```

The same values are reconstructed from durable FlowRun state after a restart. See ADR-0160.
