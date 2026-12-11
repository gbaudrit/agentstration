# Integration test migration plan

This rollout starts with the repository instructions, then moves one family of tests at a time. Agents and reviewers use the same guidance for new behavior, regression tests and migrations. The examples below identify where to start and which existing checks protect each change. [Agent instructions](https://github.com/gbaudrit/agentstration/blob/main/AGENTS.md#tests) · [Choosing a test level](testing.md#choosing-a-test-level) · [Using Moq at a boundary](testing.md#using-moq-at-a-boundary) · [Migrating integration tests](testing.md#migrating-integration-tests)

## Audited baseline

The audit of `main` at `db4546b0` identified **1,337 backend integration cases**, including the standalone AEP SDK. One case is one discovered MSTest invocation, including each data row. The proposed destinations combine source analysis, observed host starts and targeted review. Confirm each case against the implementation revision before changing it.

| Audit decision | Backend cases | Work implied |
| --- | ---: | --- |
| Split the evidence across levels | 661 | For 12 cases, extract unit coverage. For 644, extract component coverage. For five, both levels contribute. Identify the distinct boundary assertions that each integration test still needs. |
| Candidate for full transfer | 37 | Two product cases started a host. The other 35 exercised outgoing HTTP diagnostics and built a host, with zero observed starts. |
| Transfer demonstrated on the DataSources POC branch | 2 | Reconcile the original RSS rows, their replacements and the retained provider tests against the migration revision. |
| Keep at integration level | 637 | The observed guarantee depends on a technical boundary, including checks that run only in a dedicated provider profile. |

Of the **818 backend cases with an observed host start**, 415 contained a potentially transferable guarantee. **413 of those 415** are candidates for a split. They may still need a host to exercise their integration assertions. Count actual starts again after each batch. The separate .NET frontend review identified 15 cases to split and 18 to retain. Browser journeys follow the UX validation workflow. [UX test instructions](https://github.com/gbaudrit/agentstration/blob/main/automation/playwright/AGENTS.md)

## Rollout by batch

| Stage | Scope and first cases | Evidence to close the stage |
| --- | --- | --- |
| **0. Adopt the instructions** | Use the repository rules and testing guide in agent tasks and reviews. Calibrate the choice of level against a pure size limit, a mapping with a publication boundary, and recovery after an actual host restart. | Reviewers can identify the observable failure, choose the level and name the integration check needed for recovery. |
| **1. Classify existing cases and apply the rules to new work** | Review the 197 backend unit tests, 333 backend component tests and 13 backend architecture checks already assigned to the Integration lane. Review the 43 integration cases identified in Fast. Preserve SDK ownership and existing provider profiles when improving selection. | Compare discovered case identities and data rows before and after each move. Run the affected selections and verify the actual dependencies of the cases in Fast. |
| **2. Pilot full transfers** | Start with the two RSS precedents. Then exercise the invalid raw sample and permissive RSS transformation as production components. Next, move the 35 outgoing HTTP diagnostic variants family by family, using the real pipeline with a controlled handler. | Run the replacement cases alongside the checks for resource access, profile binding and handler registration. Record host builds and starts separately. |
| **3. Split mixed scenarios** | Start with the five ASC byte-range cases and retain an MCP transport check. Continue with DataSources, Flows, resources and other audited families. Review the database, authorization and recovery assertions with the owner of the boundary. | The migration record links each affected variant to its replacement assertions and any retained integration case. Record results from the provider profiles that exercise those boundaries. A batch can retain every integration case when each still supplies distinct evidence. |
| **4. Measure and expand** | For each completed family, count cases by level, host builds and starts, database use, skipped cases and covered behaviors. Measure the median local validation time over repeated runs with comparable scope, options and parallelism. | Use the results and any gaps to choose the next family. Evaluate changes to CI profiles after measuring completed batches. |

The two full-transfer candidates with observed starts illustrate the pilot. The invalid sample must remain inspectable as raw data and must produce the existing error when requested as a conformant preview. The RSS profile must preserve the expected item content when titles and GUIDs are missing. The component tests can exercise the sample service and the actual XML transformation. Retained integration cases cover workspace access and the deployed profile wiring respectively. [Invalid raw sample](https://github.com/gbaudrit/agentstration/blob/db4546b0/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.Samples.cs#L55) · [Permissive RSS profile](https://github.com/gbaudrit/agentstration/blob/db4546b0/tests/Agentstration.Api.Resources.Tests/TransformationSchemaTests.cs#L102)

## Example of partial coverage in the RSS pilot

| Original data row | Guarantee exercised by the replacement | Remaining integration evidence |
| --- | --- | --- |
| `RssRunsIntoDataSpaceWithoutTransformationCalls`, record count above the provider limit | `RecordLimitRefusesTheBatchBeforePreparingPublication` exercises the real ASC rejection, checks the limit diagnostic and verifies that publication preparation is never requested. | The retained logical-limit RSS rejection covers propagation through the acquisition path and the absence of publication. |

The POC removed the end-to-end PostgreSQL assertion for the HTTP response specific to the **record-count error code**. The replacement verifies that code at the ASC boundary. If the HTTP mapping for that particular code is a public guarantee, retain a transport assertion for it before removing the original row. Record this decision with the commands and results in the pull request. [POC behavior matrix](datasource-testing-poc.md#matrice-comportementale) · [Pull request validation](https://github.com/gbaudrit/agentstration/blob/main/.github/pull_request_template.md#validation)

## Backend tracking

The planning target is approximately **70% unit and component tests combined, 10% architecture checks and 20% integration tests**. Count each discovered backend variant once across the full backend inventory, with an explicit, consistent SDK scope. Track frontend, browser end-to-end and performance results separately. Use the trend across batches to investigate test design and execution cost. A change qualifies for merge when it demonstrates the behavior and its required boundaries.
