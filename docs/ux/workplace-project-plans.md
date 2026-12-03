# Workplace Projects and WorkPlans

The Workplace provides Workspace-qualified Project list/detail and WorkPlan detail routes:

- `/w/{WorkspaceName}/projects`
- `/w/{WorkspaceName}/projects/{ProjectId}`
- `/w/{WorkspaceName}/projects/{ProjectId}/plans/{PlanId}`

Project sections use the `section` query parameter (`overview`, `plans`, `connections`, `sharing`, `coding`, `usage`). Switching a section keeps mounted form state. Leaving an edited resource prompts before navigation. Reads and commands use the existing Work, sharing, usage and Coding APIs through the trusted Workplace session handler. Workspace and Principal ownership, exact revisions, command receipts and external provider admission remain enforced by the application services. The capabilities projection at `/api/workspaces/{WorkspaceName}/work-capabilities` evaluates the existing read/create/execute policies; it is presentation information and does not replace endpoint authorization.

## Local deterministic check

Start the Console and Workplace using the supported Development configuration or Aspire. The standalone Workplace needs `Agentstration:ApiBaseUrl` pointing to the Console and may configure `Agentstration:WorkplaceHubUrl`. Use a disposable Development account and select its Workspace.

1. Open **Projects**, create a local Project, then open its **Plans** section.
2. Create a composite plan with two required children. Keep the second child's dependency on acceptance of the first.
3. Open the plan, validate its exact revision, then activate it. Activation does not start execution.
4. Select each atomic task, a visible enabled published deterministic Flow, and its inputs. Add each target to the execution review. Confirm and start only after every atomic task has a target.
5. Refresh the plan to observe attempts. Follow **Open execution results** to the existing functional task screen. Record a reviewed outcome with evidence. Technical completion alone leaves functional acceptance pending, so the dependent task remains blocked until its prerequisite is accepted.
6. Refresh or reopen the direct plan link to restore persisted state. Cancel/retry are explicit commands. An uncertain command retains its request for replay; **Refresh persisted state** reads current state before preparing a replacement.

Use a published deterministic Flow from the Development fixture or a local test fixture; no Git, issue tracker, Coding CLI or live LLM is required for this path. This increment creates a simple task or a two-child composite; arbitrary graph/revision editing and attaching pre-existing standalone plans remain outside the authoring form.

## Coding demo check

Apply the demo's **Instance extension-access profile**, then its **Workspace profile** with the required secrets, as documented by `agentstration-coding-demo-tracking`. Restart the updated Console and Workplace. The existing Project must be owned by the account used to apply the Workspace profile.

1. Open the seeded Project and **Connections**. Explicitly check availability of the already assigned services and Tools. This screen inspects configured bindings; Connected Service assignment editing remains in the configuration/bootstrap path.
2. In **Shared work**, preview the plans, inspect the source revision and confirm import. Import creates Draft plans and does not execute them. The original import identity is retained for retry/resume while the screen remains open.
3. Open an imported plan. Under **Coding coordination**, review its shared issue and participant allocation, confirm, then acknowledge the issue. Check issue prerequisites; the source issue authority remains responsible for blocking dependencies.
4. Validate and activate the plan. Select the published `library-code` Flow and its task. Enter the reviewed source commit SHA (`git rev-parse HEAD`, 40 lowercase hexadecimal characters). Harness bindings default to an empty object for the demo. Select the named `issues` and `forge` connections, add the target, confirm and start execution.
5. After the compatible local Coding worker reaches a terminal attempt, refresh. Review the current shared plan again, select that retained attempt, enter the draft title/body and explicitly choose the forge, code-publication and sharing connections. Confirm delivery.
6. Follow the Project's **Coding** section for retained checks, draft-review link, usage publication and retry/resume of pending or uncertain deliveries. Read local/shared token accounting under **Usage**. Missing measurements remain unknown.

These are real application commands: acknowledgement and delivery may write to the configured repositories. They do not merge a review, close an issue or accept a functional task automatically. A live demo run still requires working credentials, an enrolled compatible Coding worker, its native prerequisites and a valid source base commit. Browser smoke validation with offline fixtures does not establish that a real Codex/GitHub run has completed.

## Validation ownership

#927 owns generic WorkPlan UX, #929 owns Project UX and #942 owns Coding UX. Their existing native scenario children #928, #930 and #943 remain blocked pending maintainer UX approval and implementation merge. Component/API tests and ad hoc desktop/mobile smoke checks accompany this increment; no new reusable Playwright journey is started before that gate. The parents remain open for remaining scope and deferred scenario coverage.
