# Architecture Decision Records

ADRs record durable architectural choices and their consequences. Existing decisions are numbered in chronological order and remain in Git when superseded.

## Format

```markdown
# ADR-XXXX: Title

## Status

Proposed | Accepted | Deprecated | Superseded

## Context

...

## Decision

...

## Consequences

...
```

Use **Proposed** when implementation or repository evidence does not establish a settled choice. Never rewrite an accepted ADR to conceal a later decision; add a new ADR and mark the old one superseded.

## Catalog

1. [ADR-0001 — Start with a modular monolith](0001-modular-monolith.md)
2. [ADR-0002 — Local JSON default, PostgreSQL target](0002-storage-profiles.md)
3. [ADR-0003 — Microsoft.Extensions.AI boundary](0003-ai-boundaries.md)
4. [ADR-0004 — Standalone scheduler before Quartz](0004-standalone-scheduler.md)
5. [ADR-0005 — REST, UI, and MCP share application services](0005-shared-application-services.md)
6. [ADR-0006 — Agentstration is the independent Management Plane](0006-independent-management-plane.md)
7. [ADR-0007 — SQLite control-plane storage for standalone mode](0007-sqlite-control-plane.md)
8. [ADR-0008 — Reconstructible Microsoft Agent Framework runtime](0008-reconstructible-maf-runtime.md)
9. [ADR-0009 — Independent Work Plane with local Runtime dispatch](0009-independent-work-plane.md)
10. [ADR-0010 — Independent Flow definition module](0010-independent-flow-module.md)
11. [ADR-0011 — Dedicated Management module](0011-dedicated-management-module.md)
12. [ADR-0012 — Runtime Run resource and observable execution](0012-runtime-run-resource.md)
13. [ADR-0013 — Model-provider boundary and local Ollama adapter](0013-model-provider-boundary-and-ollama.md)
14. [ADR-0014 — Configuration-backed model resolution into MAF](0014-configuration-backed-model-resolution.md)
15. [ADR-0015 — Persisted model profiles and provider APIs](0015-model-management-apis.md)
16. [ADR-0016 — Real model invocation from Agent Runner](0016-real-agent-runner-model-invocation.md)
17. [ADR-0017 — Canonical runtime/model options and capabilities](0017-canonical-runtime-model-options-and-capabilities.md)
18. [ADR-0018 — Persisted model-provider declarations and dynamic clients](0018-persisted-model-provider-crud.md)
19. [ADR-0019 — Flow-owned Run resource and execution Console](0019-flow-run-resource-and-console.md)
20. [ADR-0020 — Workplace Entry, Interaction, and Task vertical](0020-workplace-entry-interaction-task-vertical.md)
21. [ADR-0021 — Standalone Workplace and Work API hosts](0021-standalone-workplace-and-work-api.md)
22. [ADR-0022 — Interaction as durable conversation and FlowRun continuation](0022-interaction-durable-conversation-flow-continuation.md)
23. [ADR-0023 — Console supervision of WorkTasks through Work API](0023-console-supervises-worktasks-through-work-api.md)
24. [ADR-0024 — Entries always target executable Flows](0024-entries-always-target-executable-flows.md)
25. [ADR-0025 — Tenant, workspace, and identity foundation](0025-tenant-workspace-identity-foundation.md)
26. [ADR-0026 — Out-of-process model-provider extensions through AEP](0026-out-of-process-aep-model-provider-extensions.md)
27. [ADR-0027 — AEP tool contributions resolve to MCP](0027-aep-tool-contributions-resolve-to-mcp.md)
28. [ADR-0028 — Tool Providers materialize a governed catalog](0028-tool-providers-governed-catalog.md)
29. [ADR-0029 — Aspire consumes an existing local Ollama installation](0029-aspire-consumes-local-ollama.md)
30. [ADR-0030 — AEP is an autonomous SDK and Inspector repository](0030-autonomous-aep-repository.md)
31. [ADR-0031 — Agentstration-native declarative resource envelope](0031-agentstration-native-resource-envelope.md)
32. [ADR-0032 — Use one authoritative standalone server](0032-single-authoritative-standalone-server.md)
33. [ADR-0033 — Canonical resource names and explicit execution identities](0033-canonical-names-and-execution-identities.md)
34. [ADR-0034 — Seal MAF Flow orchestration behind the runtime adapter](0034-seal-maf-flow-orchestration-behind-runtime-adapter.md)
35. [ADR-0035 — Resource names are scoped by explicit namespaces](0035-resource-namespaces.md)
36. [ADR-0036 — Runtime resolution and control-plane hardening](0036-runtime-resolution-and-control-plane-hardening.md)
37. [ADR-0037 — Packs are Management and distribution artifacts](0037-packs-are-management-distribution-artifacts.md)
38. [ADR-0038 — Pack Projects retain sources and produce local immutable builds](0038-pack-projects-and-local-builds.md)
39. [ADR-0039 — Pack manifests use the native definition envelope](0039-pack-manifests-use-the-native-definition-envelope.md)
40. [ADR-0040 — Secrets and Vaults V1](0040-secrets-and-vaults-v1.md)
41. [ADR-0041 — Pack resource bindings are logical and installation-scoped](0041-pack-resource-bindings.md)
42. [ADR-0042 — Authentication and authorization boundaries](0042-authentication-and-authorization-boundaries.md)
43. [ADR-0043 — Console API calls propagate only an explicitly trusted Web session](0043-console-api-session-propagation.md)
44. [ADR-0044 — Identity schema and Web key material are durable](0044-durable-identity-schema-and-data-protection.md)
45. [ADR-0045 — Security events are an append-only Management log](0045-security-events-are-an-append-only-management-log.md)
46. [ADR-0046 — Platform administration is explicitly transferable](0046-platform-administration-is-explicitly-transferable.md)
47. [ADR-0047 — External identities are explicitly linked to Principals](0047-external-identities-are-explicitly-linked-to-principals.md)
48. [ADR-0048 — FlowRuns carry a durable execution scope](0048-flow-runs-carry-a-durable-execution-scope.md)
49. [ADR-0049 — Workplace Dashboards own Entry composition](0049-workplace-dashboards-own-entry-composition.md)
50. [ADR-0050 — Background Control Plane access is explicit](0050-background-control-plane-access-is-explicit.md)
51. [ADR-0051 — Pack Projects can originate from reviewed workspace snapshots](0051-pack-projects-from-workspace-snapshots.md)
52. [ADR-0052 — Pack composition distinguishes contained model configuration from bindings](0052-pack-composition-distinguishes-contained-model-configuration-from-bindings.md)
53. [ADR-0053 — Workspace scope is part of durable identity](0053-workspace-scope-is-part-of-durable-identity.md)
54. [ADR-0054 — Durable interactive Flow execution preserves exact runtime identity](0054-durable-interactive-flow-execution.md)
55. [ADR-0055 — Agentstration owns the Tool execution boundary](0055-agentstration-owns-tool-execution-boundary.md)
56. [ADR-0056 — Tool execution hooks are ordered Runtime guards](0056-tool-execution-hooks-are-ordered-runtime-guards.md)
57. [ADR-0057 — Tool execution Hook resources select built-in Runtime handlers](0057-tool-execution-hook-resources-select-built-in-runtime-handlers.md)
58. [ADR-0058 — Tool governance decisions are traced per physical attempt](0058-tool-governance-decisions-are-traced-per-physical-attempt.md)
59. [ADR-0059 — Tool arguments require explicit bounded retention](0059-tool-arguments-require-explicit-bounded-retention.md)
60. [ADR-0060 — Entry owns Workplace execution presentation](0060-entry-owns-workplace-execution-presentation.md)
61. [ADR-0061 — llama.cpp is an AEP provider and capabilities are resolved effectively](0061-llama-cpp-provider-and-effective-capabilities.md)
62. [ADR-0062 — Extension options use immutable versioned contracts](0062-versioned-extension-option-contracts.md)
63. [ADR-0063 — Extension registrations are managed discovery sources](0063-extension-registrations-are-managed-discovery-sources.md)
64. [ADR-0064 — Extension option migrations are explicit](0064-extension-option-migrations-are-explicit.md)
65. [ADR-0065 — Model Providers bind registered extension contributions](0065-model-providers-bind-extension-contributions.md)
66. [ADR-0066 — Pack Runtime Profile bindings drive local deployment](0066-pack-runtime-profile-bindings-drive-local-deployment.md)
67. [ADR-0067 — LocalAI is an independent AEP provider](0067-localai-is-an-independent-aep-provider.md)
68. [ADR-0068 — Triggers submit Work through a reconstructible Quartz projection](0068-triggers-submit-work-through-quartz-projection.md)
69. [ADR-0069 — Built-in resources have explicit provenance](0069-built-in-resources-have-explicit-provenance.md)
70. [ADR-0070 — Personal access tokens are revocable Workspace delegations](0070-personal-access-tokens-are-revocable-workspace-delegations.md)
71. [ADR-0071 — Remove the legacy content and mission vertical](0071-remove-legacy-content-vertical.md)
72. [ADR-0072 — Pack updates reconcile stable resources and preserve Work history](0072-pack-updates-reconcile-stable-resources.md)
73. [ADR-0073 — Bootstrap is a declarative initial-state source](0073-bootstrap-is-a-declarative-initial-state-source.md)
74. [ADR-0074 — Initial topology is declarative and Platform administration is global](0074-initial-topology-is-declarative-and-platform-administration-is-global.md)
75. [ADR-0075 — Bootstrap files are an ordered profile catalog](0075-bootstrap-files-are-an-ordered-profile-catalog.md)
76. [ADR-0076 — UI localization uses RESX and Principal culture preferences](0076-ui-localization-uses-resx-and-principal-culture-preferences.md)
77. [ADR-0077 — Bootstrap profiles are explicit administrative applications](0077-bootstrap-profiles-are-explicit-administrative-applications.md)
78. [ADR-0078 — PostgreSQL is an optional server storage profile](0078-postgresql-is-an-optional-server-storage-profile.md)
79. [ADR-0079 — Management resources use explicit hierarchical scopes](0079-management-resources-have-explicit-ownership-scopes.md)
80. [ADR-0080 — Management resource kinds have an initial scope policy](0080-management-resource-kinds-have-an-initial-scope-policy.md)
81. [ADR-0081 — Source Providers are bounded AEP contributions](0081-source-providers-are-bounded-aep-contributions.md)
82. [ADR-0082 — Sources have immutable versioned definitions](0082-sources-have-immutable-versioned-definitions.md)
83. [ADR-0083 — Git Source Provider pins and archives exact commits](0083-git-source-provider-pins-and-archives-exact-commits.md)
84. [ADR-0084 — Source Provider bindings are local version-aware configuration](0084-source-provider-bindings-are-local-version-aware-configuration.md)
85. [ADR-0085 — Source Channel snapshots pin provider provenance](0085-source-channel-snapshots-pin-provider-provenance.md)
86. [ADR-0086 — Source catalogs resolve inside pinned snapshots](0086-source-catalogs-resolve-inside-pinned-snapshots.md)
87. [ADR-0087 — Source Channel compatibility uses Semantic Version intervals](0087-source-channel-compatibility-uses-semantic-version-intervals.md)
88. [ADR-0088 — Source verification binds exact definitions and snapshots](0088-source-verification-binds-exact-definitions-and-snapshots.md)
89. [ADR-0089 — Source Bootstrap profiles reuse administrative applications](0089-source-bootstrap-profiles-reuse-administrative-applications.md)
90. [ADR-0090 — AEP credentials are scope-owned and late-bound](0090-aep-credentials-are-scope-owned-and-late-bound.md)
91. [ADR-0091 — Orchestrators own development AEP shared keys](0091-orchestrators-own-development-aep-shared-keys.md)
92. [ADR-0092 — Pair manually hosted AEP extensions with workspace-bound codes](0092-pair-aep-extensions-with-workspace-bound-codes.md)
93. [ADR-0093 — AEP enrollment lifecycle is explicit and audited](0093-aep-enrollment-lifecycle-is-explicit-and-audited.md)
94. [ADR-0094 — AEP extensions initiate enrollment](0094-aep-extensions-initiate-enrollment.md)
95. [ADR-0095 — Source Pack installation reuses the Pack lifecycle](0095-source-pack-installation-reuses-pack-lifecycle.md)
96. [ADR-0096 — The official Source registry uses last-known-good observations](0096-official-source-registry-uses-last-known-good-observations.md)
97. [ADR-0097 — Source and Channel refresh are scheduled independently](0097-source-and-channel-refresh-are-scheduled-independently.md)
98. [ADR-0098 — Source registry registrations are instance-owned policies](0098-source-registry-registrations-are-instance-owned.md)
99. [ADR-0099 — Provider-specific Compose owns inference services](0099-provider-specific-compose-owns-inference-services.md)
100. [ADR-0100 — AEP unenrollment is an explicit recoverable transition](0100-aep-unenrollment-is-an-explicit-recoverable-transition.md)
101. [ADR-0101 — Source registry refresh joins the shared local scheduling lifecycle](0101-source-registry-refresh-joins-the-shared-local-scheduling-lifecycle.md)
102. [ADR-0102 — Source Providers follow hierarchical resource visibility](0102-source-providers-follow-hierarchical-resource-visibility.md)
103. [ADR-0103 — Source registry trust evaluates independent evidence dimensions](0103-source-registry-trust-evaluates-independent-evidence-dimensions.md)
104. [ADR-0104 — Source registry discovery imports retained observations exactly](0104-source-registry-discovery-imports-retained-observations.md)
105. [ADR-0105 — Flows compose reusable Flows and governed Tools](0105-flows-compose-flows-and-governed-tools.md)
106. [ADR-0106 — ToolDefinitions publish Flow-backed MCP Tools](0106-tool-definitions-publish-flow-backed-mcp-tools.md)
107. [ADR-0107 — Notification channels are delivery Flows](0107-notification-channels-are-delivery-flows.md)
108. [ADR-0108 — Flow Run causality is a bounded read model](0108-flow-run-causality-is-a-read-model.md)
109. [ADR-0109 — The Control Plane composes plural resource-family modules](0109-control-plane-composes-resource-family-modules.md)
110. [ADR-0110 — API transport is composed from family-owned modules](0110-api-transport-is-composed-from-family-modules.md)
111. [ADR-0111 — The operations Console has an independent process shell](0111-console-has-an-independent-process-shell.md)
112. [ADR-0112 — The Console BFF authenticates with instance-bound signed requests](0112-console-bff-authenticates-with-instance-bound-signed-requests.md)
113. [ADR-0113 — Entry exposure separates ownership from presentation](0113-entry-exposure-separates-ownership-from-presentation.md)
114. [ADR-0114 — Console Entry discovery projects canonical execution readiness](0114-console-entry-discovery-projects-canonical-execution-readiness.md)
115. [ADR-0115 — The Console BFF owns opaque server-side sessions](0115-console-bff-owns-opaque-server-sessions.md)
116. [ADR-0116 — The Console BFF delegates short-lived API requests](0116-console-bff-delegates-short-lived-api-requests.md)
117. [ADR-0117 — Browser journeys are product-owned reusable automation assets](0117-product-owned-browser-journeys.md)
118. [ADR-0118 — Browser campaigns use dedicated Workspaces](0118-browser-campaigns-use-dedicated-workspaces.md)
119. [ADR-0119 — Descendant use grants govern Secrets and Vaults](0119-descendant-use-grants-for-secrets-and-vaults.md)
120. [ADR-0120 — Resource ChangeSet application is durable and ordered](0120-resource-change-set-application-is-durable-and-ordered.md)
121. [ADR-0121 — AEP Secret access uses one-use capabilities](0121-aep-secret-access-capabilities.md)
122. [ADR-0122 — AEP contributions declare protected Value Requirements](0122-aep-value-requirements-and-bound-values.md)
123. [ADR-0123 — AEP Value Requirements may constrain invariant allowed values](0123-aep-value-requirements-constrain-allowed-values.md)
126. [ADR-0126 — Foundry model deployments use an isolated AEP extension](0126-foundry-model-deployments-use-an-isolated-aep-extension.md)
127. [ADR-0127 — Foundry local Aspire discovery is explicitly opt-in](0127-foundry-local-aspire-discovery-is-explicitly-opt-in.md)
128. [ADR-0128 — Foundry non-streaming chat uses the existing AEP runtime path](0128-foundry-chat-uses-the-existing-aep-runtime-path.md)
129. [ADR-0129 — Foundry streaming preserves governed Tool execution](0129-foundry-streaming-preserves-governed-tool-execution.md)
130. [ADR-0130 — Foundry advanced options follow deployment capabilities](0130-foundry-advanced-options-follow-deployment-capabilities.md)
131. [ADR-0131 — Foundry egress and diagnostics are bounded](0131-foundry-egress-and-diagnostics-are-bounded.md)
132. [ADR-0132 — Foundry operator workflow reuses model resources](0132-foundry-operator-workflow-reuses-model-resources.md)
133. [ADR-0133 — Foundry provider Secret binding covers discovery](0133-foundry-provider-secret-binding-covers-discovery.md)
134. [ADR-0134 — Foundry connections are provider-owned AEP values](0134-foundry-connections-are-provider-owned-aep-values.md)
135. [ADR-0135 — Work conversations and tasks are principal-owned](0135-work-conversations-and-tasks-are-principal-owned.md)
136. [ADR-0136 — Model specifications are typed and resolved deterministically](0136-model-specifications-are-typed-and-resolved-deterministically.md)
137. [ADR-0137 — AEP publishes bounded typed Model observations](0137-aep-publishes-bounded-typed-model-observations.md)
138. [ADR-0138 — Provider discovery reconciles governed Model resources](0138-provider-discovery-reconciles-governed-model-resources.md)
139. [ADR-0139 — Model Providers own exact Model specification overrides](0139-model-providers-own-exact-model-specification-overrides.md)
140. [ADR-0140 — Console command fallback is a presentation role](0140-console-command-fallback-is-a-presentation-role.md)
141. [ADR-0141 — Console Entry interactions reuse durable Work](0141-console-entry-interactions-reuse-durable-work.md)
142. [ADR-0142 — Console conversation browsing projects durable Interactions](0142-console-conversation-browsing-projects-durable-interactions.md)
143. [ADR-0143 — Instance initialization uses a durable fenced lease](0143-instance-initialization-uses-a-durable-fenced-lease.md)
144. [ADR-0144 — Resource Plans are reviewed proposals](0144-resource-plans-are-reviewed-proposals.md)
145. [ADR-0145 — Resource Plan Agent bindings are explicit](0145-resource-plan-agent-bindings-are-explicit.md)
146. [ADR-0146 — Resource Plan profile choices are durable review drafts](0146-resource-plan-binding-choices-are-durable-review-drafts.md)
147. [ADR-0147 — The official Assistant is a Workspace-owned composition](0147-official-assistant-is-a-workspace-owned-composition.md)
148. [ADR-0148 — Flow termination uses named outputs](0148-flow-termination-uses-named-outputs.md)
149. [ADR-0149 — Knowledge Sources are Workspace-owned Flow-bound resources](0149-knowledge-sources-are-flow-bound-resources.md)
150. [ADR-0150 — ToolSets compose governed Tools without becoming authority](0150-toolsets-compose-governed-tools.md)
151. [ADR-0151 — Artifacts use ToolSet-backed staging and Storage Flows](0151-artifacts-use-toolset-backed-staging-and-storage-flows.md)
152. [ADR-0152 — Knowledge acquisition runs published ingestion Flows](0152-knowledge-acquisition-runs-published-ingestion-flows.md)
153. [ADR-0153 — Knowledge Snapshots are immutable artifact publications](0153-knowledge-snapshots-are-immutable-publications.md)
154. [ADR-0154 — Knowledge retrieval is a Snapshot-bound Flow invocation](0154-knowledge-retrieval-is-a-snapshot-bound-flow-invocation.md)
155. [ADR-0155 — Knowledge Tools use the governed internal MCP path](0155-knowledge-tools-use-the-governed-internal-mcp-path.md)
156. [ADR-0156 — Workspaces reconcile code-owned built-in resources](0156-workspaces-reconcile-code-owned-builtin-resources.md)
157. [ADR-0157 — Crawl4AI web acquisition is an AEP Tool Provider](0157-crawl4ai-web-acquisition-is-an-aep-tool-provider.md)
158. [ADR-0158 — Bounded Flow repetition composes durable child runs](0158-bounded-flow-repetition-composes-child-runs.md)
159. [ADR-0159 — Knowledge acquisition snapshots governed source configuration](0159-knowledge-acquisition-snapshots-governed-source-configuration.md)
160. [ADR-0160 — Flow expressions use authoritative execution context](0160-flow-expressions-use-authoritative-execution-context.md)
161. [ADR-0161 — Web crawlers produce bounded aggregate content](0161-web-crawlers-produce-bounded-aggregate-content.md)
162. [ADR-0162 — Knowledge Sources resolve reusable versioned profiles](0162-knowledge-sources-resolve-versioned-profiles.md)
163. [ADR-0163 — Core Knowledge Source Profiles are protected local defaults](0163-core-knowledge-source-profiles-are-protected-local-defaults.md)
164. [ADR-0164 — Data Sources own governed acquisition independently from Knowledge](0164-data-sources-own-governed-acquisition.md)
165. [ADR-0165 — Flow steps optionally capture results as governed Artifacts](0165-flow-steps-optionally-capture-results-as-artifacts.md)
166. [ADR-0166 — Flow contracts use one Flow-owned metadata key](0166-flow-contracts-use-one-flow-owned-metadata-key.md)
167. [ADR-0167 — Knowledge Sources project Data Source artifacts](0167-knowledge-sources-project-data-source-artifacts.md)
168. [ADR-0168 — Runtime execution is placed on independent AWP Workers](0168-runtime-execution-is-placed-on-independent-awp-workers.md)
169. [ADR-0169 — Schemas are format-neutral versioned resources](0169-schemas-are-format-neutral-versioned-resources.md)
170. [ADR-0170 — Schema format resolution is explicit](0170-schema-format-resolution-is-explicit.md)
171. [ADR-0171 — AEP Schema formats use governed MCP operations](0171-aep-schema-formats-use-governed-mcp-operations.md)
172. [ADR-0172 — Descendant resource access is a local administrative overlay](0172-resource-access-is-a-local-administrative-overlay.md)
173. [ADR-0173 — Schema bindings resolve at consumer publication](0173-schema-bindings-resolve-at-consumer-publication.md)
174. [ADR-0174 — Agent and Tool Schema bindings preserve runtime protocols](0174-agent-and-tool-schema-bindings-preserve-runtime-protocols.md)
175. [ADR-0175 — Flow error termination has no Failure step](0175-flow-error-termination-has-no-failure-step.md)
176. [ADR-0176 — Flow definitions use hierarchical resource ownership](0176-flow-definitions-use-hierarchical-resource-ownership.md)
177. [ADR-0177 — Model infrastructure is Instance-owned and Model Profiles are hierarchical](0177-model-infrastructure-is-instance-owned.md)
178. [ADR-0178 — Agent definitions use hierarchical resource ownership](0178-agent-definitions-use-hierarchical-resource-ownership.md)
179. [ADR-0179 — Data Source profiles pin owner-scoped dependencies](0179-data-source-profiles-pin-owner-scoped-dependencies.md)
180. [ADR-0180 — Execution state uses the exact invocation scope](0180-execution-state-uses-exact-invocation-scope.md)
181. [ADR-0181 — Managed resources record origin and management authority](0181-managed-resources-record-origin-and-management-authority.md)
182. [ADR-0182 — Data Sources discover and promote acquisition targets](0182-data-sources-discover-and-promote-acquisition-targets.md)
183. [ADR-0183 — Knowledge Source definitions use hierarchical ownership](0183-knowledge-source-definitions-use-hierarchical-ownership.md)
184. [ADR-0184 — Console context is one exact administrative scope](0184-console-context-is-a-single-exact-administrative-scope.md)
185. [ADR-0185 — Administrative execution uses governed operational Workspaces](0185-administrative-execution-uses-governed-operational-workspaces.md)
186. [ADR-0186 — Triggers use operational Workspaces for administrative contexts](0186-triggers-use-operational-workspaces-for-administrative-contexts.md)
187. [ADR-0187 - Console navigation context is URL-authoritative](0187-console-navigation-context-is-url-authoritative.md)
188. [ADR-0188 — Agentstration resources and AEP use agentstration.io/v1](0188-canonical-agentstration-api-version.md)
189. [ADR-0189 — Service registration has explicit module ownership](0189-service-registration-has-explicit-module-ownership.md)
190. [ADR-0190 — ToolDefinitions replay governed Data Source acquisitions](0190-tool-definitions-replay-governed-data-source-acquisitions.md)
191. [ADR-0191 — OpenAPI discovery and invocation remain an AEP extension](0191-openapi-discovery-and-invocation-remain-an-aep-extension.md)
192. [ADR-0192 — ASP defines a standalone content profile over MCP](0192-asp-defines-a-standalone-content-profile-over-mcp.md)
193. [ADR-0193 — ASP Tools select logical targets and Agentstration owns parameter relays](0193-asp-tools-select-logical-targets-and-product-owns-relays.md)
194. [ADR-0194 — Model Provider bindings support typed literals](0194-typed-literal-model-provider-bindings.md)
195. [ADR-0195 — Connected Services are product resources over extension-defined types](0195-connected-services-are-product-resources-over-extension-defined-types.md)
196. [ADR-0196 — Connected Service types are governed resources](0196-connected-service-types-are-governed-resources.md)
197. [ADR-0197 — Connected Service bindings support typed literals](0197-connected-service-bindings-support-typed-literals.md)
198. [ADR-0198 — Connected Service operations are typed discovered resources](0198-connected-service-operations-are-typed-discovered-resources.md)
199. [ADR-0199 — Storages own explicit Connected Service export bindings](0199-storages-own-explicit-service-export-bindings.md)
200. [ADR-0200 — Storage execution pins protected bindings and local Workspace defaults](0200-storage-execution-pins-protected-bindings-and-local-workspace-defaults.md)
201. [ADR-0201 — OpenAPI discovery uses protected Connected Service execution](0201-openapi-discovery-uses-protected-connected-service-execution.md)
202. [ADR-0202 — ToolDefinitions publish independent governed relay versions](0202-tool-definitions-publish-independent-governed-relay-versions.md)
203. [ADR-0203 — Durable Flow inputs retain live Secret references](0203-durable-flow-inputs-retain-live-secret-references.md)
204. [ADR-0204 — Data Sources compose operation acquisitions with logical datasets](0204-data-sources-compose-operation-acquisitions-with-logical-datasets.md)
205. [ADR-0205 — ASP uses scoped progressive content sessions](0205-asp-uses-scoped-progressive-content-sessions.md)
206. [ADR-0206 — OpenDAL runs in an autonomous ASP extension](0206-opendal-runs-in-an-autonomous-asp-extension.md)
207. [ADR-0207 — Knowledge publishes retained Storage content](0207-knowledge-publishes-retained-storage-content.md)

208. [ADR-0208 — Produced content remains an Artifact materialized in Storage](0208-produced-content-remains-an-artifact-materialized-in-storage.md)
209. [ADR-0209 — Knowledge Tools follow the publishing Console scope](0209-knowledge-tools-follow-the-publishing-console-scope.md)

210. [ADR-0210 — Knowledge exposes native Snapshot access Tools](0210-knowledge-exposes-native-snapshot-access-tools.md)

211. [ADR-0211 — Resources bind ordered Flows to typed composition points](0211-resource-bound-flow-composition-points.md)

212. [ADR-0212 — Source content has independent freshness and retention policies](0212-source-content-lifecycle-and-ephemeral-handoff.md)

213. [ADR-0213 — Artifact transformations own scoped content processing](0213-artifact-transformations-own-scoped-content-processing.md)

214. [ADR-0214 — Effective data contracts follow Flow invocations](0214-effective-data-contracts-follow-flow-invocations.md)

215. [ADR-0215 — Process regions have derived Flow identities](0215-process-regions-have-derived-flow-identities.md)

219. [ADR-0219 — Builtin HTTP discovery derives request shape from example URLs](0219-builtin-http-discovery-derives-request-shape-from-example-urls.md)

220. [ADR-0220 — ASP documents use additive capabilities and open query profiles](0220-asp-document-capabilities-and-open-query-profiles.md)

221. [ADR-0221 — Structured queries start with a bounded OData profile](0221-bounded-standard-odata-query-profile.md)

222. [ADR-0222 — Logical document collections remain governed Storage configuration (superseded)](0222-logical-document-collections-remain-storage-configuration.md)

223. [ADR-0223 — PostgreSQL JSONB uses an autonomous provider-owned layout](0223-postgresql-jsonb-is-an-autonomous-asp-provider.md)

224. [ADR-0224 — Structured Snapshots pin immutable document publications](0224-structured-snapshots-pin-immutable-document-publications.md)

225. [ADR-0225 — Structured storage does not define agent Memory policy](0225-structured-storage-does-not-define-memory-policy.md)

226. [ADR-0226 — Schema bindings select sub-schemas of exact published versions](0226-schema-bindings-select-versioned-subschemas.md)

227. [ADR-0227 — Data Source document Tools select latest or exact acquisitions](0227-data-source-document-tools-select-latest-or-exact-acquisitions.md)

228. [ADR-0228 — Data Source queries evolve independently from Tool exposures](0228-data-source-queries-evolve-independently-from-tool-exposures.md)
229. [ADR-0229 — General HTTP diagnostics observe bounded streams](0229-http-diagnostics-observe-bounded-streams.md)
230. [ADR-0230 — HTTP diagnostics use explicit category capture policies](0230-http-diagnostics-use-category-policies.md)
231. [ADR-0231 — HTTP category switches always enable both payload directions](0231-http-categories-enable-both-bodies.md)

232. [ADR-0232 — Tool relays can omit optional inputs](0232-tool-relays-can-omit-optional-inputs.md)

233. [ADR-0233 — Native function catalogue and explicit iteration](0233-native-function-catalogue-and-explicit-iteration.md)
234. [ADR-0234 — Knowledge consultation reads only metadata](0234-knowledge-consultation-reads-only-metadata.md)

235. [ADR-0235 — One Artifact owns a collection of JSON records](0235-json-record-projection.md)

236. [ADR-0236 — Storage content has operator ceilings and resource envelopes](0236-storage-content-has-operator-ceilings-and-resource-envelopes.md)

237. [ADR-0237 — Knowledge ToolSets describe and restrict published contributions](0237-knowledge-toolsets-describe-and-restrict-contributions.md)

238. [ADR-0238 — Resource-local sections use URL fragments](0238-fragment-selection-for-resource-navigation.md)
239. [ADR-0239 — Discovered operations can inherit Connected Service access](0239-discovered-operations-can-inherit-connected-service-access.md)
240. [ADR-0240 — Shared Connected Service consumption keeps owner-bound dependencies](0240-shared-connected-service-consumption-keeps-owner-bound-dependencies.md)

241. [ADR-0241 — Bootstrap declares local descendant resource access](0241-bootstrap-declares-local-descendant-access.md)

242. [ADR-0242 — Model Provider discovery runs asynchronously](0242-model-provider-discovery-runs-asynchronously.md)

243. [ADR-0243 — Standalone startup always runs in phases](0243-standalone-startup-always-runs-in-phases.md)
244. [ADR-0244 — Observe startup through an administrator-only progress screen](0244-authenticated-startup-progress-and-admission.md)

245. [ADR-0245 — Bootstrap policies assign SharedKeyFile extension installations](0245-bootstrap-policies-assign-shared-key-extensions.md)

246. [ADR-0246 — Bootstrap applications run independently of HTTP requests](0246-bootstrap-applications-run-independently-of-http.md)

247. [ADR-0247 — Correct blocked Bootstrap models through versioned plan substitutions](0247-bootstrap-model-substitutions-preserve-plan-and-owner.md)

248. [ADR-0248 — Manual Bootstrap plans preserve per-profile targets](0248-manual-bootstrap-plans-preserve-profile-targets.md)

249. [ADR-0249 — Bootstrap resolves public extension and contribution identities](0249-bootstrap-resolves-public-extension-contribution-identities.md)

250. [ADR-0250 — Initial Bootstrap waits for required extension contributions](0250-initial-bootstrap-waits-for-required-extension-contributions.md)

251. [ADR-0251 — Bootstrap configures resource graphs and discovers operations](0251-bootstrap-configures-resource-graphs-and-discovers-operations.md)

252. [ADR-0252 — Extension images have independent OCI releases](0252-extension-images-have-independent-oci-releases.md)

253. [ADR-0253 — Initial Bootstrap admits its own Worker assignments](0253-initial-bootstrap-admits-its-own-worker-assignments.md)

254. [ADR-0254 — MAF Worker images have independent AWP releases](0254-maf-worker-images-have-independent-awp-releases.md)

255. [ADR-0255 — SQLite previews consume private OCI deliveries](0255-sqlite-previews-consume-private-oci-deliveries.md)

256. [ADR-0256 — Preview lifecycle binds provider-neutral requests to owned resources](0256-preview-lifecycle-binds-provider-neutral-requests-to-owned-resources.md)

257. [ADR-0257 — Azure previews use OIDC and credential-free OCI transfer](0257-azure-previews-use-oidc-and-credential-free-oci-transfer.md)

258. [ADR-0258 — Manual previews resolve published revisions as data](0258-manual-previews-resolve-published-revisions-as-data.md)

259. [ADR-0259 — Preview routes use owned tunnels and an isolated Access proxy](0259-preview-routes-use-owned-tunnels-and-an-isolated-access-proxy.md)

260. [ADR-0260 — Transformation Schemas have explicit function exposure](0260-transformation-schemas-have-explicit-function-exposure.md)

261. [ADR-0261 — Acquisition text content is selected at admission](0261-acquisition-text-content-is-selected-at-admission.md)

262. [ADR-0262 — XML processing uses operator content settings](0262-xml-processing-uses-operator-content-settings.md)

263. [ADR-0263 — Issue preview commands dispatch trusted manual workflows](0263-issue-preview-commands-dispatch-trusted-manual-workflows.md)

264. [ADR-0264 — Storage contract identity is independent of its MCP exposure](0264-storage-contract-identity-and-mcp-exposure.md)

265. [ADR-0265 — Preview labels select independently delivered AEP extensions](0265-preview-labels-select-independently-delivered-aep-extensions.md)

266. [ADR-0266 — PR preview commands use frozen heads and owned feedback](0266-pr-preview-commands-use-frozen-heads-and-owned-feedback.md)

267. [ADR-0267 — Pre-merge AEP previews consume published catalogue data](0267-pre-merge-aep-previews-consume-published-catalogue-data.md)

268. [ADR-0268 — Explicit preview redeployment resets owned state](0268-explicit-preview-redeployment-resets-owned-state.md)

269. [ADR-0269 — Preview reconciliation enforces owned expiry and capacity](0269-preview-reconciliation-enforces-owned-expiry-and-capacity.md)

270. [ADR-0270 — Instance extension options use a separate operational AEP contract](0270-instance-extension-options-use-an-operational-aep-contract.md)

271. [ADR-0271 — Opted-in PRs publish server images through main](0271-opted-in-prs-publish-server-images-through-main.md)

272. [ADR-0272 — Preview publication promotes selective CI archives](0272-preview-publication-promotes-selective-ci-archives.md)

273. [ADR-0273 — Preview extension recipes own optional dependencies](0273-preview-extension-recipes-own-optional-dependencies.md)

274. [ADR-0274 — Additional settings compose independent startup Bootstrap](0274-additional-settings-compose-independent-startup-bootstrap.md)

275. [ADR-0275 — Bootstrap binds Connected Services at the consumer scope](0275-bootstrap-binds-connected-services-at-the-consumer-scope.md)

276. [ADR-0276 — Preview administration access is independent of execution readiness](0276-preview-administration-access-is-independent-of-execution-readiness.md)

277. [ADR-0277 — Preview Bootstrap passwords use host-scoped Key Vault delivery](0277-preview-bootstrap-passwords-use-host-scoped-key-vault-delivery.md)

278. [ADR-0278 — Preview access references can use private SMTP notifications](0278-preview-access-references-can-use-private-smtp-notifications.md)

279. [ADR-0279 — Native acquisition publication is durable Flow execution](0279-native-acquisition-publication-is-durable-flow-execution.md)

280. [ADR-0280 — Execution inspection records model calls and bounded Tool responses](0280-execution-inspection-records-model-calls-and-bounded-tool-responses.md)

281. [ADR-0281 — Execution traces can retain Tool results passed to model clients](0281-execution-traces-retain-tool-results-passed-to-model-clients.md)

282. [ADR-0282 — Data Source Artifact expansion preserves publication membership](0282-data-source-artifact-expansion-preserves-publication-membership.md)

283. [ADR-0283 — Content transformations share function editors and contract resolution](0283-content-transformations-share-function-editors-and-contract-resolution.md)

284. [ADR-0284 — Native functions own analysis and builtin registration](0284-native-functions-own-analysis-and-registration.md)

285. [ADR-0285 — Flow input shape is independent of object contracts](0285-flow-input-shape-is-independent-of-object-contracts.md)

286. [ADR-0286 — CSDL conversion declares entity shape and key supply](0286-csdl-conversion-declares-entity-shape-and-key-supply.md)

287. [ADR-0287 — DataSpaces replace Storage-owned document collections (partially superseded)](0287-dataspaces-replace-storage-owned-document-collections.md)

288. [ADR-0288 — Compatible model reads pin historical defaults](0288-compatible-model-reads-pin-historical-defaults.md)

289. [ADR-0289 — Structured ingestion adapts native input through pinned profiles](0289-structured-ingestion-adapts-native-input-through-pinned-profiles.md)

290. [ADR-0290 — ASC structured ingress binds model and publication evidence (proposed)](0290-asc-structured-ingress-binds-model-and-publication-evidence.md)

291. [ADR-0291 — Defer DuckLake until an embedded workload is validated](0291-defer-ducklake-until-an-embedded-workload-is-validated.md)

292. [ADR-0292 — DataSpace writes seal an exact head (proposed)](0292-dataspace-writes-seal-an-exact-head.md)

293. [ADR-0293 — Materializations freeze reviewed schema mappings (proposed)](0293-materializations-freeze-reviewed-schema-mappings.md)

294. [ADR-0294 — Resource graphs project named requirements onto pure dependency algorithms](0294-resource-graphs-project-named-requirements-onto-pure-dependency-algorithms.md)

295. [ADR-0295 — Source authoring keeps contracts and raw samples separate](0295-source-authoring-keeps-contracts-and-raw-samples-separate.md)

296. [ADR-0296 — Guided projections and disabled composition calls](0296-guided-projections-and-disabled-composition-calls.md)

297. [ADR-0297 — Tenant administration discovers explicitly shared ancestors (proposed)](0297-tenant-administration-discovers-explicitly-shared-ancestors.md)

298. [ADR-0298 — Governed Query Tools bind a reviewed result contract (proposed)](0298-governed-query-tools-bind-a-reviewed-result-contract.md)

299. [ADR-0299 — Knowledge Snapshot orchestration records authority-owned phases (proposed)](0299-knowledge-snapshot-orchestration-records-authority-owned-phases.md)

300. [ADR-0300 — Knowledge retains exact DataSpace publications (proposed)](0300-knowledge-retains-dataspace-publications.md)

301. [ADR-0301 — Tool execution policy is part of publication](0301-tool-execution-policy-is-part-of-publication.md)

302. [ADR-0302 — Deferred Tools suspend direct Runtime Runs](0302-deferred-tools-suspend-direct-runtime-runs.md)

303. [ADR-0303 — Suspended Tool batches resume in call order](0303-suspended-tool-batches-resume-in-call-order.md)

304. [ADR-0304 — Deferred Tool replay requires an explicit guarantee](0304-deferred-tool-replay-requires-an-explicit-guarantee.md)

305. [ADR-0305 — Durable Tool batches gate protected calls on approval](0305-durable-tool-batches-gate-protected-calls-on-approval.md)

306. [ADR-0306 — Sequential workflows resume a whole assignment](0306-sequential-workflows-resume-a-whole-assignment.md)

307. [ADR-0307 — Durable Tool dispatch preserves Run authority](0307-durable-tool-dispatch-preserves-run-authority.md)

308. [ADR-0308 — Experimental deferred Knowledge suspends an AWP assignment (proposed)](0308-experimental-awp-deferred-knowledge-suspends-an-assignment.md)

309. [ADR-0309 — Bootstrap versions, scoped history and application provenance](0309-bootstrap-versions-scoped-history-and-application-provenance.md)

310. [ADR-0310 — Startup Bootstrap remembers completed compositions](0310-startup-bootstrap-remembers-completed-compositions.md)

311. [ADR-0311 — Store profiles select Storage and StoreType](0311-store-profiles-select-storage-and-store-type.md)

312. [ADR-0312 — Agents bind Tool exposures at admission](0312-agents-bind-tool-exposures-at-admission.md)

313. [ADR-0313 — Store producers govern context freshness](0313-store-producers-govern-context-freshness.md)

314. [ADR-0314 — Core preserves instance identity and delegation](0314-core-preserves-instance-identity-and-delegation.md)

315. [ADR-0315 — Governed Store reads and Projection output retirement](0315-governed-store-reads-and-projection-output-retirement.md)

316. [ADR-0316 — Namespace and Storage revision in Store resolution](0316-namespace-and-storage-revision-in-store-resolution.md)

317. [ADR-0317 — ASC Store governs automatic StoreInstance provisioning](0317-asc-store-governs-automatic-store-instance-provisioning.md)

318. [ADR-0318 — Knowledge Tool calls prepare bound Data Sources](0318-knowledge-tool-calls-prepare-bound-data-sources.md)

319. [ADR-0319 — Core shortens Knowledge Query continuations for models](0319-core-shortens-knowledge-query-continuations.md)

320. [ADR-0320 — Initiators isolate Knowledge and Store instances](0320-initiators-isolate-knowledge-and-store-instances.md)

321. [ADR-0321 — Projections own publication and govern Run payloads](0321-projections-own-publication-and-govern-run-payloads.md)

322. [ADR-0322 — Disabled Knowledge withholds admitted results](0322-disabled-knowledge-withholds-admitted-results.md)

323. [ADR-0323 — Knowledge versions govern Snapshot Queries and Tools](0323-knowledge-versions-govern-snapshot-queries-and-tools.md)

324. [ADR-0324 — Snapshot discovery and Current reads](0324-snapshot-discovery-and-current-reads.md)

325. [ADR-0325 — Sequential Flows use durable Tool approvals](0325-sequential-flows-use-durable-tool-approvals.md)

326. [ADR-0326 — Project direct execution metrics from durable evidence](0326-project-direct-execution-metrics-from-durable-evidence.md)

327. [ADR-0327 — Attribute inclusive execution usage through durable links](0327-attribute-inclusive-execution-usage-through-durable-links.md)

328. [ADR-0328 — Tool call constraints on Flow Agent steps](0328-flow-agent-tool-call-constraints.md)

329. [ADR-0329 — Flow transitions name the target input](0329-flow-transitions-name-the-target-input.md)

330. [ADR-0330 — ForEach admits collection pages before processing](0330-foreach-admits-collection-pages-before-processing.md)

331. [ADR-0331 — Knowledge collection reads retain the exact acquisition](0331-knowledge-collection-reads-retain-the-exact-acquisition.md)

332. [ADR-0332 — System Explorer streams provisional authorized observations](0332-system-explorer-streams-provisional-authorized-observations.md)

333. [ADR-0333 — Agent deployments record exact durable assignments](0333-agent-deployments-record-exact-durable-assignments.md)

334. [ADR-0334 — Tool access summaries preserve authorized provenance](0334-tool-access-summaries-preserve-authorized-provenance.md)

335. [ADR-0335 — System Explorer projects declared external service origins](0335-system-explorer-projects-declared-external-service-origins.md)

347. [ADR-0347 — The ASC SDK negotiates native structured input](0347-asc-sdk-negotiates-native-structured-input.md)

348. [ADR-0348 — DataSpaces and Storage collections during the Store transition](0348-dataspaces-and-storage-collections-during-transition.md)

349. [ADR-0349 — Adopted read models determine default values](0349-adopted-read-models-own-default-values.md)

350. [ADR-0350 — Structured Tools declare operations and selectors](0350-structured-tools-declare-operations-and-selectors.md)

351. [ADR-0351 — SystemGraph is an authorized rebuildable semantic projection](0351-system-graph-is-an-authorized-rebuildable-semantic-projection.md)

352. [ADR-0352 — SystemGraph impact uses authorized family evidence](0352-system-graph-impact-uses-authorized-family-evidence.md)

353. [ADR-0353 — Authored systems and replaceable Explorer rendering](0353-authored-systems-and-replaceable-explorer-rendering.md)

354. [ADR-0354 — Reconciliation preview reviews selected authorized evidence](0354-reconciliation-preview-reviews-selected-authorized-evidence.md)

355. [ADR-0355 — System operations is a separate authorized volatile overlay](0355-system-operations-is-a-separate-authorized-volatile-overlay.md)

356. [ADR-0356 — Agent Model Profile adoption publishes a new generation](0356-agent-model-profile-adoption-publishes-a-new-generation.md)

357. [ADR-0357 — Reconciliation executes selected family publications](0357-reconciliation-executes-selected-family-publications.md)

358. [ADR-0358 — Reconciliation publishes ToolSets with reviewed relays](0358-reconciliation-publishes-toolsets-with-reviewed-relays.md)

359. [ADR-0359 — Reconciliation publishes reviewed Tool relay versions](0359-reconciliation-publishes-reviewed-tool-relay-versions.md)

360. [ADR-0360 — Reconciliation publishes prepared Agent ToolSet adoptions](0360-reconciliation-publishes-prepared-agent-toolset-adoptions.md)

361. [ADR-0361 — Runtime references and selective streaming](0361-runtime-references-and-selective-streaming.md)

362. [ADR-0362 — Persist execution metrics with Run events](0362-persist-execution-metrics-with-run-events.md)

363. [ADR-0363 — Query verified execution links separately](0363-query-verified-execution-links-separately.md)

364. [ADR-0364 — Required Tool calls use governed execution evidence](0364-required-tool-calls-use-governed-execution-evidence.md)

365. [ADR-0365 — Model response format follows the invocation contract](0365-model-response-format-follows-the-invocation-contract.md)

366. [ADR-0366: Versioned Bootstrap compositions select profile revisions and unit roots](0366-versioned-bootstrap-compositions-select-profile-revisions-and-unit-roots.md)

367. [ADR-0367 — Resolve native dependencies from pinned candidates](0367-resolve-native-dependencies-from-pinned-candidates.md)

368. [ADR-0368: AEP publishes frozen declarative catalogues](0368-aep-publishes-frozen-declarative-catalogues.md)

369. [ADR-0369 — Bootstrap declarative preview pins approved effects](0369-bootstrap-declarative-preview-pins-approved-effects.md)

370. [ADR-0370 — Bootstrap executes approved revisions with native receipts](0370-bootstrap-executes-approved-revisions-with-native-receipts.md)

378. [ADR-0378 — AEP enrollment separates installation trust from provisioning](0378-aep-enrollment-separates-installation-trust-from-provisioning.md)

383. [ADR-0383 — Administrators pin AEP declarative provisioning](0383-administrators-pin-aep-declarative-provisioning.md)

384. [ADR-0384 — Resource listing is independent of publication](0384-resource-listing-is-independent-of-publication.md)

385. [ADR-0385 — Unit manifest catalogs pin native resource content](0385-unit-manifest-catalogs-pin-native-resource-content.md)

386. [ADR-0386 — Pack profile indexes pin explicit archive content](0386-pack-profile-indexes-pin-explicit-archive-content.md)

387. [ADR-0387 — Prepare typed bindings against native unit definitions](0387-prepare-typed-bindings-against-native-unit-definitions.md)
