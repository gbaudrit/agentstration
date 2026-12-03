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

## Validation ownership

#927 owns generic WorkPlan UX, #929 owns Project UX and #942 owns Coding UX. Their existing native scenario children #928, #930 and #943 remain blocked pending maintainer UX approval and implementation merge. Component/API tests and ad hoc desktop/mobile smoke checks accompany this increment; no new reusable Playwright journey is started before that gate. The parents remain open for remaining scope and deferred scenario coverage.
