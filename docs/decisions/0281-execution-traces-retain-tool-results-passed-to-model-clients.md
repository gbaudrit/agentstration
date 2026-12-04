# ADR-0281 — Execution traces can retain Tool results passed to model clients

## Status

Accepted

## Context

The Tool lifecycle observes the raw result returned to the Worker. Execution inspection also needs to show which Tool results were actually present in a specific model round, including results repeated from earlier rounds.

## Decision

When response retention is opted in, record the Tool-result contents supplied to the model client after a successful governed model call. Store the capture with the Run and model call identity, under the same payload cap and access rules as retained Tool responses. Skip transient and secret-input executions. Model-call events contain only capture availability. The Console fetches the capture on demand and shows it alongside the model call.

The model client input contains Tool call identities and result data. Provider transports remain responsible for their native message encoding. Prompt text, model instructions and tool declarations are outside this capture. Arguments have a separate per-run retention choice, inherited by child Flows.

## Consequences

Operators can compare the raw Tool result and the results presented to a particular model call. Each capture follows the existing Run deletion lifecycle and is separate from application logs and raw event history.
