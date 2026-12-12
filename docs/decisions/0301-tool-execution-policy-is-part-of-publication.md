# ADR-0301 — Tool execution policy is part of publication

## Status

Accepted

## Context

A Run needs an exact invocation policy for each exposed Tool. ToolDefinition publications and their consumers already carry exact dependency identities. Changing invocation policy follows the same adoption path. Related work is tracked in [#1557](https://github.com/gbaudrit/agentstration/issues/1557).

## Decision

- A governed Tool carries `execution.mode`, `execution.attemptTimeout` and `execution.totalTimeout`. A Tool generated from a ToolDefinition receives the values from the immutable publication. Direct Tools default to the same policy.
- Agents and ToolSets adopt policy through their exact Tool references. The authority reads the policy with the pinned Tool material. A changed publication affects executions that adopt that publication. Provider and worker eligibility are checked at admission before a deferred invocation is scheduled.
- The default mode is `immediate`. The default attempt timeout is 90 seconds and the default total timeout is 15 minutes. An attempt can run for one second through 15 minutes. The total budget covers an attempt and is capped at one hour.
- The attempt clock starts at physical invocation. The total clock starts at authorized admission and includes time queued for execution and any retries. Approval, suspension and the logical Run have separate lifetimes. Replay safety is independent of invocation mode.

## Consequences

Changing the policy of a ToolDefinition requires a new publication. Republish affected dependencies in order and prepare the consuming Agent revision using the ordinary publication and activation procedures. Retain the old Tool publication and its pinned material for already admitted Runs.

ToolDefinition manifests now use the nested execution policy in place of the old invocation timeout field. Update authored manifests or reseed disposable test data.

## Follow-up

[ADR-0307](0307-durable-tool-dispatch-preserves-run-authority.md) records the corrective dispatch, deadline, Tool policy and ownership decisions.
