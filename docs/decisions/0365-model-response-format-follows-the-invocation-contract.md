# ADR-0365 — Model response format follows the invocation contract

## Status

Proposed

## Context

A shared Model Profile previously chose a response format, schema and strict mode. That configuration could conflict with a published Agent contract or the contract inherited by a particular Flow invocation. [Feature #3055](https://github.com/gbaudrit/agentstration/issues/3055) moves this decision to execution, building on [ADR-0017](0017-canonical-runtime-model-options-and-capabilities.md), [ADR-0136](0136-model-specifications-are-typed-and-resolved-deterministically.md) and [ADR-0214](0214-effective-data-contracts-follow-flow-invocations.md).

## Decision

Resolve the effective contract from the authorized Agent revision, Flow snapshot and invocation context. The authority associates the resolution with the participant and step, including when a routed Agent serves multiple steps. An unresolved explicit dynamic contract fails when the selected participant needs it. Formatting, instructions and validation follow the same text and JSON serialization rules.

The provider receives a native response format only when its advertised model capabilities and the concrete adapter support the exact mode. A compatible native schema takes precedence over JSON object mode. JSON object mode requires an object root. The initial allowlist uses Ollama JSON object mode, the bounded llama.cpp schema subset and the verified Foundry deployment formats. Foundry strict mode further requires a compatible closed-object schema and an explicit strict capability. Calls that expose Tools or may represent intermediate orchestration turns use portable generation. JSON syntax and schema validation remain mandatory for the final business response in every mode.

The authority uses the existing AEP response-format field and retains a bounded selection record on each model call. The record carries format, fallback reason, contract origin and digest. Final validation remains part of the Agent or Flow result and its diagnostics. Where prompt retention is authorized and enabled, the existing capture also contains the schema supplied in the model instructions.

The Model Profile input and output contracts omit the former output category. The compatibility reader recognizes the historical default text option and surfaces actionable errors for any other legacy declaration. An explicit scoped preview and ETag-guarded migration let operators review consumer contracts before removing the old declaration. Published revisions and earlier run evidence remain available with their original data.

## Consequences

One profile can serve text and several different JSON contracts. Schema subsets, partial capability and undeclared provider behavior fall back to portable validation, which can still fail if a model produces invalid output. A successful Tool call can have a durable side effect before the final response is validated. The notification fixture covers that distinction.
