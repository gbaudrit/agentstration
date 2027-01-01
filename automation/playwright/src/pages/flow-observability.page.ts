import { expect, type Locator, type Page } from '@playwright/test';
import { TestIds } from '../contracts/test-ids.js';
import { ExecutionInspectionTextByLocale } from '../locales/expected-text.js';
import { fillAndCommit } from './controls.js';
import { selectResourceSection } from './resource-sections.js';

type FlowObservabilityMarker = keyof Pick<typeof TestIds.flowObservability,
  'flows' | 'flowDetails' | 'designer' | 'runs' | 'runDetails' | 'agentRunner' |
  'agentRuns' | 'runEvents' | 'tasks' | 'taskDetails' | 'taskRunDetails'>;

export class FlowObservabilityPage {
  public constructor(private readonly page: Page) {}

  public async open(consoleUrl: string, path: string, marker: FlowObservabilityMarker): Promise<void> {
    const response = await this.page.goto(`${consoleUrl}${path}`, { waitUntil: 'domcontentloaded' });
    if (!response?.ok()) throw new Error(`Flow observability route '${path}' returned HTTP ${response?.status() ?? 'no response'}.`);
    await expect(this.page.getByTestId(TestIds.console.shell)).toHaveAttribute('data-preferences-ready', 'true');
    await this.page.getByTestId(TestIds.flowObservability[marker]).waitFor({ state: 'visible' });
  }

  public async exerciseDraftDefinitionAndSplit(consoleUrl: string, checkInvalidYaml: boolean): Promise<void> {
    if (checkInvalidYaml) await this.page.setViewportSize({ width: 1920, height: 1080 });
    const flowName = `definition-editor-smoke-${Date.now()}`;
    const created = await this.page.request.post(`${consoleUrl}/api/flows/drafts`, {
      data: { name: flowName, displayName: 'Definition editor smoke', template: 'Empty' },
    });
    expect(created.status(), await created.text()).toBe(201);
    await this.open(consoleUrl, `/flows/${flowName}/designer`, 'designer');
    await this.page.getByRole('button', { name: ExecutionInspectionTextByLocale['en-US'].runDraft, exact: true })
      .or(this.page.getByRole('button', { name: ExecutionInspectionTextByLocale['fr-FR'].runDraft, exact: true })).click();
    const draftDialog = this.page.getByTestId(TestIds.flowObservability.draftRunDialog);
    await expect(draftDialog).toBeVisible();
    await this.exerciseToolCaptureSwitches(draftDialog);
    if (checkInvalidYaml) expect((await draftDialog.boundingBox())?.width ?? 0).toBeGreaterThan(800);
    await this.page.keyboard.press('Escape');
    await expect(draftDialog).toBeHidden();

    const shell = this.page.locator('.flow-editor-shell.definition');
    const source = shell.locator('.source-editor');
    const lines = source.locator('.view-lines');
    await expect(async () => {
      await this.page.getByRole('button', { name: 'Definition', exact: true }).click();
      await expect(shell).toBeVisible({ timeout: 2_000 });
      await expect(lines).toBeVisible({ timeout: 2_000 });
    }).toPass({ timeout: 20_000 });
    await expect(lines).toContainText('entryStep');
    await expect(lines).not.toContainText('sourceText');
    await expect(source.locator('.error-panel')).toHaveCount(0);
    await expect(shell.locator('.flow-canvas-wrap')).toHaveCount(0);
    const shellWidth = (await shell.boundingBox())?.width ?? 0;
    const sourceWidth = (await source.boundingBox())?.width ?? 0;
    expect(sourceWidth).toBeGreaterThan(shellWidth * 0.9);

    await source.getByRole('textbox', { name: 'Editor content' }).focus();
    await this.page.keyboard.press('ControlOrMeta+End');
    await this.page.keyboard.insertText('\n# definition-editor-smoke');
    await expect(lines).toContainText('definition-editor-smoke');
    await source.getByRole('button', { name: 'Apply and save' }).click();
    await expect(source.locator('.error-panel')).toHaveCount(0);

    await this.page.getByRole('button', { name: 'Split', exact: true }).click();
    const split = this.page.locator('.flow-editor-shell.split');
    await expect(split).toBeVisible();
    await expect(split.locator('.flow-canvas-wrap')).toBeVisible();
    await expect(split.locator('.flow-node')).toHaveCount(3);
    await expect(split.locator('.source-editor')).toBeVisible();

    if (!checkInvalidYaml) return;
    await split.getByRole('textbox', { name: 'Editor content' }).focus();
    await this.page.keyboard.press('ControlOrMeta+A');
    await this.page.keyboard.insertText('entryStep: [');
    await expect(split.locator('.view-lines')).toContainText('entryStep: [');
    await split.getByRole('button', { name: 'Apply and save' }).click();
    await expect(split.locator('.source-editor .error-panel')).toBeVisible();
    await expect(split.locator('.view-lines')).toContainText('entryStep: [');
    await expect(split.locator('.flow-node')).toHaveCount(3);
  }

  public async inspectCausalOutputs(): Promise<void> {
    await selectResourceSection(this.page, 'causality');
    const tree = this.page.locator('.causality-tree');
    await expect(tree.locator('.causality-node').first()).toBeVisible();
    const card = tree.locator('.causality-node').first();
    await expect(card.locator(':scope > .panel-header .status-badge')).toBeVisible();
    const link = card.locator('.causality-meta a[href^="/flow-runs/"]').first();
    await expect(link).toHaveAttribute('href', /scopeRef=/);
    const toggle = tree.getByTestId(TestIds.flowObservability.causalOutputToggle).first();
    await expect(toggle).toHaveAttribute('aria-expanded', 'false');
    await this.expectCausalityToFit();
    await toggle.click();
    await expect(this.page.getByTestId(TestIds.flowObservability.output)).toBeVisible();
    await expect(toggle).toHaveAttribute('aria-expanded', 'true');
    await this.expectCausalityToFit();
    await link.click();
    await expect(this.page.getByTestId(TestIds.flowObservability.runDetails)).toBeVisible();
    await selectResourceSection(this.page, 'overview');
    await expect(this.page.getByTestId(TestIds.flowObservability.runTokenUsage)).toBeVisible();
  }

  private async expectCausalityToFit(): Promise<void> {
    await expect.poll(() => this.page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth),
      { message: 'Flow causality must not introduce horizontal document scrolling' }).toBeLessThanOrEqual(0);
  }

  public async openManualRunDialog(consoleUrl: string, expectWide: boolean): Promise<void> {
    await this.open(consoleUrl, '/flows/universal-router', 'flowDetails');
    const openRun = this.page.getByTestId(TestIds.flowObservability.runOpen);
    await selectResourceSection(this.page, 'runs');
    await expect(openRun).toBeVisible();
    await openRun.click();
    const dialog = this.page.getByTestId(TestIds.flowObservability.runDialog);
    await expect(dialog).toBeVisible();
    await expect(dialog.locator('select')).toHaveCount(1);
    await this.exerciseToolCaptureSwitches(dialog);
    await expect(this.page.getByTestId(TestIds.common.schemaInputEditor)).toBeVisible();
    await expect(this.page.getByTestId(TestIds.common.schemaRawMode)).toBeVisible();
    await expect(this.page.getByTestId(TestIds.flowObservability.runSubmit)).toBeEnabled();
    const dialogWidth = (await dialog.boundingBox())?.width ?? 0;
    if (expectWide) expect(dialogWidth).toBeGreaterThan(800);
    else expect(dialogWidth).toBeLessThanOrEqual(390);
  }

  public async exerciseToolCaptureSwitches(dialog: Locator): Promise<void> {
    for (const key of ['retainToolArguments', 'retainToolResponse', 'retainModelPrompt'] as const) {
      const field = dialog.getByRole('switch', { name: ExecutionInspectionTextByLocale['en-US'][key], exact: true })
        .or(dialog.getByRole('switch', { name: ExecutionInspectionTextByLocale['fr-FR'][key], exact: true }));
      await expect(field).not.toBeChecked();
      await field.click();
      await expect(field).toBeChecked();
      await field.click();
      await expect(field).not.toBeChecked();
    }
  }

  public async inspectTokenBreakdown(owner: 'flow' | 'agent'): Promise<void> {
    const section = owner === 'flow' ? 'tokens' : 'execution/tokens';
    await selectResourceSection(this.page, section);
    const icon = this.page.locator(`.resource-navigation-rail a[data-resource-section="${section}"] use`);
    await expect(icon).toHaveAttribute('href', /#tabler-hash$/);
    const breakdown = this.page.getByRole('region', { name: ExecutionInspectionTextByLocale['en-US'].tokens, exact: true });
    await expect(breakdown.getByRole('table')).toBeVisible();
    await expect.poll(() => breakdown.getByRole('row').count()).toBeGreaterThan(3);
    if (owner === 'flow') {
      const step = breakdown.locator('.token-step-heading').first();
      const graphLink = step.getByRole('link', { name: ExecutionInspectionTextByLocale['en-US'].openInGraph });
      await expect(graphLink).toHaveAttribute('href', /[?&]step=[^&#]+.*#overview$/);
      const linkWidth = (await graphLink.boundingBox())!.width;
      const rowWidth = (await step.boundingBox())!.width;
      expect(linkWidth).toBeLessThan(rowWidth);
      const toggle = step.getByRole('button');
      await expect(toggle).toHaveAttribute('aria-expanded', 'true');
      await toggle.click();
      await expect(toggle).toHaveAttribute('aria-expanded', 'false');
      await expect(graphLink).toBeVisible();
    }
    await selectResourceSection(this.page, 'overview');
  }

  public async inspectFlowTools(): Promise<void> {
    await selectResourceSection(this.page, 'tools');
    const tools = this.page.getByRole('region', { name: ExecutionInspectionTextByLocale['en-US'].toolCalls, exact: true });
    await expect(tools.getByRole('heading', { name: ExecutionInspectionTextByLocale['en-US'].toolCalls })).toBeVisible();
    await selectResourceSection(this.page, 'overview');
  }

  public async openTask(consoleUrl: string, taskId: string): Promise<void> {
    requireIdentifier(taskId, 'task');
    await this.open(consoleUrl, `/tasks/${encodeURIComponent(taskId)}`, 'taskDetails');
  }

  public async openFirstTaskFlowRun(taskId: string): Promise<string> {
    requireIdentifier(taskId, 'task');
    await selectResourceSection(this.page, 'execution');
    const link = this.page.locator(`a[href^="/tasks/${attributeValue(taskId)}/flowruns/"]`).first();
    await link.waitFor({ state: 'visible' });
    const href = await link.getAttribute('href');
    if (!href) throw new Error(`Task '${taskId}' does not expose a Flow Run link.`);
    const runId = decodeURIComponent(new URL(href, this.page.url()).pathname.split('/').at(-1)!);
    await link.click();
    await this.page.getByTestId(TestIds.flowObservability.taskRunDetails).waitFor({ state: 'visible' });
    await expect(this.page.locator('[data-task-run-section=overview]')).toContainText(runId);
    await selectResourceSection(this.page, 'execution');
    await expect(this.page.locator('[data-task-run-section=execution] .topology-shell')).toBeVisible();
    return runId;
  }

  public async openFirstFlowRun(): Promise<string> {
    const link = this.page.locator('[data-testid="flow-observability-runs"] a[href^="/flow-runs/"]').first();
    await link.waitFor({ state: 'visible' });
    const href = await link.getAttribute('href');
    if (!href) throw new Error('The Flow Runs list does not expose a details link.');
    const runId = decodeURIComponent(href.split('/').at(-1)!);
    await link.click();
    await this.page.getByTestId(TestIds.flowObservability.runDetails).waitFor({ state: 'visible' });
    return runId;
  }

  public async openFirstAgentRun(): Promise<string> {
    const link = this.page.locator('[data-testid="flow-observability-agent-runs"] a[href^="/runs/"]').first();
    await link.waitFor({ state: 'visible' });
    const href = await link.getAttribute('href');
    if (!href) throw new Error('The Agent Runs list does not expose a details link.');
    const runId = decodeURIComponent(href.split('/').at(-1)!);
    await link.click();
    await this.page.getByTestId(TestIds.flowObservability.agentRunner).waitFor({ state: 'visible' });
    return runId;
  }

  public async createAgentRun(consoleUrl: string, agentName: string, prompt: string): Promise<string> {
    requireIdentifier(agentName, 'agent');
    await this.open(consoleUrl, `/agents/${encodeURIComponent(agentName)}/run`, 'agentRunner');
    await this.page.locator(`[data-testid="${TestIds.flowObservability.agentRunner}"][data-interactive="true"]`).waitFor({ state: 'visible' });
    const promptInput = this.page.getByTestId(TestIds.flowObservability.agentRunPrompt);
    await fillAndCommit(promptInput, prompt);
    await expect(promptInput).toHaveValue(prompt);
    const submit = this.page.getByTestId(TestIds.flowObservability.agentRunSubmit);
    await expect(submit).toBeEnabled();
    await submit.click();
    const details = this.page.getByTestId(TestIds.flowObservability.agentRunDetails);
    await details.waitFor({ state: 'visible' });
    const runId = await details.getAttribute('data-run-id');
    if (!runId) throw new Error(`Agent '${agentName}' did not expose its Run identifier.`);
    return runId;
  }
}

function requireIdentifier(value: string, label: string): void {
  if (!/^[a-zA-Z0-9_.:-]+$/.test(value)) throw new Error(`Unsupported ${label} identifier '${value}'.`);
}

function attributeValue(value: string): string {
  requireIdentifier(value, 'locator');
  return value;
}
