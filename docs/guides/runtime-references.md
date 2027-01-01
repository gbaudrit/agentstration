# Operate Runtime references

[Version française](runtime-references-fr.md)

Use **Settings → Runtime processors** to inspect what the model can see on its
next call. The Runtime can substitute an ordinary value with a Run-local
reference. An authorized recipient can receive the original on delivery.
A reference grants no access. Keep Secrets in their protected bindings.

This guide covers the implementation tracked by
[#2427](https://github.com/gbaudrit/agentstration/issues/2427).
[ADR-0361](../decisions/0361-runtime-references-and-selective-streaming.md)
records the broader design.

## Decide where a rule applies

A new Instance starts with substitution, HTTP(S) URL detection and UUID/GUID
detection enabled. Before-replacement retention starts off. There is one
initialization path and no policy migration or historical backfill.

1. Select the administrative context for the execution. A Workspace Run
   still uses its Workspace policy when its Agent belongs to the Instance.
2. Check the effective processor, rule, origin and owner. Explicit decisions
   apply from Instance to Tenant to Workspace. A default permits an override.
   An explicit activation or deactivation locks that dimension below its owner.
3. Leave an origin inherited to cover it by default. Require or exclude it
   to lock it. A required origin prevents a blanket disable. An excluded
   origin stays excluded below the owner. Change a lock at its owning scope.
4. Test with synthetic text or JSON. An isolated test can exercise a draft
   or disabled rule. An effective test uses saved policy, the selected origin
   and presentation preferences. Neither calls a model or creates a Run.
5. Save the reviewed revision. Reload after a conflict. The Instance live
   switch suspends new substitutions at the next model call, including in an
   active Run. Existing aliases still require authorization. Other processors,
   masks and saved rules stay in force.

A custom rule has an immutable ID. Change its display name to rename it.
An explicit disable of one detector leaves other eligible rules independent.
The [policy API](../reference/api/overview.md#runtime-reference-policies)
documents routes, limits and permissions.

Open a rule from the list to configure and test it. Use **Test effective rules**
on the list to simulate all saved rules or a selection. Use **Processor settings**
for the scoped policy and the live Instance switch.

## Configure an opaque ID

Duplicate a generated Data Source Query to edit it. Select **By reference**
for a returned string field. A direct Query needs no Projection. On a
transformation or Projection, edit the source output schema. A Tool backed
by a Flow inherits its published contract.

```json
{
  "type": "object",
  "properties": {
    "customerId": { "type": "string", "x-agentstration.presentation": "reference" }
  }
}
```

A specific Agent can request **Inline value** or **By reference** under its
assigned Tool. **Inherit** uses the schema hint, then automatic matching.
Required rules and protected fields take precedence. Publish the revised Agent
to use the new binding. A Tool input can accept a whole ordinary reference only
when explicitly declared. The server validates the resolved value against its
business schema. See [field presentation](../reference/api/overview.md#field-presentation-in-model-input).

## Provision and change a catalog

An Instance startup profile can choose built-in defaults during initial
provisioning. Place this descriptor in `profile.yaml` in the profile directory.

```yaml
apiVersion: agentstration.io/v1
kind: BootstrapProfile
metadata: { name: initial }
definition:
  displayName: initial
  version: 1.0.0
  targetScope: instance
```

Place the following resources in `10-runtime.yaml` in the same directory.
The URL detector remains available for opt-in. The UUID detector is explicitly
disabled. Tool results must apply the custom client ID rule when they match.

```yaml
apiVersion: agentstration.io/v1
kind: RuntimeReferenceDefaults
metadata: { name: initial }
definition:
  builtins: { defaultEnabled: false }
---
apiVersion: agentstration.io/v1
kind: RuntimeReferencePolicy
metadata: { name: disable-uuid }
definition:
  ruleId: builtin.uuid
  enabled: false
---
apiVersion: agentstration.io/v1
kind: RuntimeReferenceRule
metadata: { name: client-id }
definition:
  displayName: Client IDs
  detector: { type: regex, pattern: '\bCLI-[0-9]{10}\b' }
---
apiVersion: agentstration.io/v1
kind: RuntimeReferencePolicy
metadata: { name: client-id-policy }
definition:
  ruleId: client-id
  contexts: { toolResults: enforce, history: inherit }
```

For an imposed ban on present and future built-ins, use
`builtins: { enabled: false }` instead of the default setting. Supplying
both keys is invalid. The initialization lease records completion even with
no defaults profile. Retry interrupted provisioning with the same directive.
A restart, version change or manual application cannot reopen initialization.
A manual preview containing `RuntimeReferenceDefaults` reports
`bootstrap_reference_initial_only`.

For an on-demand change use a separate profile with `targetScope: workspace`.
Select the owning Tenant and Workspace in Bootstrap. The example below can
exclude user messages while an ancestor requires URL replacement for Tool
results, provided user messages remain adjustable.

```yaml
apiVersion: agentstration.io/v1
kind: RuntimeReferencePolicy
metadata: { name: exclude-user-url }
definition:
  ruleId: builtin.url
  contexts: { userMessages: exclude }
```

Preview with current access and apply the reviewed plan. A blanket
`enabled: false` for this rule conflicts with the required Tool origin.
If the Tenant requires URL replacement in user messages after preview, the
old plan becomes stale. Refresh the preview, inspect the owner of the
conflicting decision and remove the incompatible directive. Review individual
resource outcomes before retrying. Reapplying an identical entry can be skipped.

## Inspect one call

Use **Processors for this run** when launching an Agent, a published Flow or
a draft Flow to disable a selection or all optional entries for a comparative
run. The action requires write access in the execution scope and applies to
that run and its children. Imposed settings remain in force at each model call.

Choose retention in the same form. Only retain synthetic data when testing.

| Choice | Evidence |
| --- | --- |
| Tool arguments | Authorized invocation arguments |
| Tool responses | Raw Tool output and eligible results sent to the model on successful calls |
| Model prompt | Eligible text passed to the model client, excluding prepared context |
| Retain input before reference replacement | The preceding input for eligible selected categories |

The fourth choice enables no other category. With neither prompt nor Tool
response retention, there is no comparison payload. Transient executions and
protected Flow inputs can prevent capture. The additional snapshots increase
storage and can contain original values.

Find the exact call from **Activity**, **Causality**, the correlated execution
logs or **Tokens**. Flow steps can link to several attempts. Compare the call
ID, attempt and policy revision before interpreting the evidence. Open the
comparison explicitly to trigger a fresh authorized read.

| Before replacement | Sent to model | Changes |
| --- | --- | --- |
| `https://nantes.example.test/rss/article` | `[[v:0123456789abcdef0123456789abcdef]]` | One match for `builtin.url` |

This synthetic handle is illustrative. The sent side is measured at the model
client. Provider encoding, raw Tool responses and the Agent reply are separate.
Repeated occurrences stay visible. A later processor can also change the text.
A count of zero alone does not establish equality. Check for suspended rules,
partial or truncated evidence and interrupted calls. A failure before dispatch
cannot create a sent snapshot. Historical, unretained, deleted or unauthorized
evidence can be unavailable. Never regenerate a missing side from current policy.
See the [comparison API](../reference/api/overview.md#compare-one-model-call).

## Understand delivery and recovery

| Capability | When content becomes visible |
| --- | --- |
| `Streaming` | Immediately when no processor needs lookahead |
| `BufferedStreaming` | A safe text or Markdown prefix can appear while a possible marker suffix waits for more deltas |
| `FullResponse` | The complete structured response must pass validation before delivery |

Server modules can register full-response processors. Their order is pinned at
the start of the Run. They update string fields of the symbolic candidate
before resolution and business contract validation.

Input comparison concerns what was sent to the client. Output buffering changes
when recipients can see the reply. A late failure cannot retract an already
visible safe prefix. Check the terminal Run state. Reconnecting to an Agent
stream replays symbolic events to recover marker boundaries.

The current ordinary-value path uses `[[v:…]]`. Resolution needs the same
execution scope, Run and authorized recipient. A foreign recipient sees an
unavailable value or a withheld result. Missing references can reject a
structured result. Keep the protected registry and its protection keys available
across a restart. Durable entries expire after two days. Transient state stays
in memory for up to fifteen minutes. Deleting the Run removes its retained
evidence.

## Distinguish references by origin

Ordinary substitution covers eligible user or Flow text, typed string leaves,
assistant history, ordinary Tool results and eligible Context Provider text.
Prepared context stays out of retained prompts and comparisons. A simulator
setting for an origin cannot make an excluded source eligible.

A governed Query can reference returned text fields from a retained direct or
materialized acquisition, or an eligible native member of a structured Snapshot.
Resolution rechecks the exact page and current access. Standalone Store queries
fall outside this path.

A protected Projection can produce a relative marker such as `[[d:/NAME_1]]`.
The server qualifies an observed native occurrence as `[[d:alias/NAME_1]]`
only for the matching document, Snapshot, Tool call and excerpt range.
Text copied from another result cannot create that grant. Delivery rechecks
disclosure. Disabling issuance masks protected occurrences. A Query field
hint alone cannot establish document provenance or access.

A published Tool Relay can separately offer typed Parameter choices such as
`[[p:standard]]` or protected Secret choices such as `[[s:production]]`. Use the
whole marker in the declared input. A Parameter retains its JSON type. The
protected adapter resolves the Secret under current permissions. These
[Tool bindings](../reference/secrets-and-vaults.md) remain independent of
the ordinary replacement switch.

Follow [Runtime execution](../architecture/runtime/agent-execution.md#reference-processing)
for the server and Worker boundaries.
