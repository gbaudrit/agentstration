# Runtime execution

Runtime execution resolves an immutable Agent revision, its model and runtime profiles, and its Tool set before creating an executable agent through the runtime adapter. The canonical behavioral scenarios are [Execute Agent](dynamic-views.md#execute-agent) and [Invoke AEP or MCP](dynamic-views.md#invoke-aep-or-mcp); the [interactive L3 view](../interactive.mdx) owns the structural relationships.

The Runtime owns technical execution, not the functional Work lifecycle. Model-provider resolution is behind application/runtime boundaries; Ollama is an optional adapter rather than a Runtime dependency.

The Runtime Run scope comes from the authenticated server context and is persisted with the Run before it is queued. It is immutable and is restored only after authorization has been revalidated. Instance-wide deployment reconciliation is different: its hosted worker opens an explicit, short-lived system scope for each iteration and never presents that authority as a user Workspace context.

## Deferred Tools in Graph Flows

For a published root Graph with a single active path, the server selects worker
material `1.9` when an Agent can use a Deferred Tool or an explicit Tool step
requires it. No Flow setting is required. The server pins Agent revisions and
Tool and provider publications. Conditions can select among declared paths.
Dynamic Tool routes, parallel or nested execution, transient Runs and secret
inputs require separate support. An unsupported graph reports the affected
step before dispatch.

The worker follows saved transitions and outputs up to the suspended step.
An Agent resumes its protected model session with the ordered Tool results.
A query failure returns to the Agent, which can still provide a valid answer.
An explicit Tool step uses its own invocation and attempt, including for an
Immediate Tool following an Agent. The authority records dispatch before
calling the provider and protects the result while the worker is absent.
A confirmed failure follows the step's error transition.

When the delivery outcome is unknown, the Run stops with
`deferred_tool_outcome_uncertain`. Neither outgoing transition runs. Check
the destination using the Run, step, invocation and attempt references in
Run details before considering a manual resend.
See [ADR-0365](../../decisions/0365-graph-flows-resume-at-the-suspended-step.md).

## Deferred Tool timing

A direct Run with pinned deferred Tools uses execution material `1.4`. When a Turn suspends, the server stores the protected session and ordered calls together. It releases the Worker and keeps the Run identity. A compatible Worker can resume the same Run once every call in the batch has a result.

| Budget | When time counts |
| --- | --- |
| Run | The execution timeout starts at persisted creation. Queueing, inference, ordinary dispatch delays, Tool execution and resumption consume it. Only time blocked on Tool approval pauses it. |
| Approval | Each request has its own expiry. [`Agentstration:Runtime:DeferredTools:ApprovalTimeout`](../../getting-started/configuration.md) defaults to seven days. Existing requests keep their recorded expiry. |
| Tool | A Deferred Tool starts its total budget at the first authorized dispatch, even if approval was granted earlier. Immediate Tool timing starts at governed invocation. |

The earliest of three deadlines bounds each Tool attempt — its published attempt limit, the Tool's total limit and the Run deadline. Only an approval blocking the first unsettled call pauses the Run. Overlapping waits count once. The server persists the wait across restarts and the Console shows total elapsed time and the portion spent waiting for approval.

For example, a ten-minute Run spends two minutes reaching an approval and then waits 24 hours for a decision. At approval, the Console shows 24 hours and two minutes elapsed, including 24 hours of approval wait. The Run has eight minutes left. If dispatch takes another minute, the Run has seven minutes left when the Tool budget starts.

Before executing an approved call, the server revalidates the Run initiator and the approver. Denial or expiry skips the Tool and returns `deferred_tool_approval_denied` or `deferred_tool_approval_expired` in the original call position. The Run can resume with its remaining budget after the batch settles. If the Run itself expires, the server rejects new effects and late results, clears the protected continuation and projects `TimedOut`. See [ADR-0307](../../decisions/0307-durable-tool-dispatch-preserves-run-authority.md).
