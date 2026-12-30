import { waitForModelDiscovery } from './model-discovery.js';
import { selectResourceSection } from './resource-sections.js';
import { expect, type Locator, type Page } from '@playwright/test';
import { TestIds } from '../contracts/test-ids.js';
import { ExpectedTextByLocale } from '../locales/expected-text.js';
import { LoginPage } from './login.page.js';

interface IdentityContextWire {
  context: { principalId: string; tenantId: string; workspaceId: string };
  availableWorkspaces: Array<{ id: string; tenantId: string; tenantName: string; name: string }>;
}

interface AgentWire {
  uid: string;
  generation: number;
  namespace: string;
  kind: string;
}

interface ResourceIdentityWire {
  uid: string;
  generation?: number;
  namespace: string;
  kind: string;
}

interface RuntimeRunWire {
  id: string;
  executionScopeRef: string;
  status: { state: string; errorCode?: string | null };
  properties: { agent: { scopeRef?: string } };
}

interface FlowRunWire {
  id: string;
  status: string | number;
  definitionScopeRef?: string;
  executionScopeRef: string;
  workItemResourceId?: string;
}

interface WorkItemWire {
  id: string;
  status: string | number;
  executionScopeRef: string;
}

export interface ExecutionScopeFixture {
  agentName: string;
  modelProfileName: string;
  flowName: string;
  agentUid: string;
  agentGeneration: number;
  tenantId: string;
  workspaceId: string;
  siblingWorkspaceId: string;
  siblingTenantId: string;
  siblingTenantWorkspaceId: string;
  scopes: { instance: string; tenant: string; workspace: string };
}

export interface ScopedExecutionEvidence {
  scopeRef: string;
  runtimeRunId: string;
  flowRunId: string;
  workItemId: string;
}

export interface ModelProfileDiagnosticEvidence {
  scopeRef: string;
  flowRunId: string;
}

const agentName = 'hierarchical-execution-agent';
const flowName = 'hierarchical-execution-flow';
const modelProviderName = 'execution-scope-ollama';
const modelProfileName = 'execution-scope-reasoning';
const siblingWorkspaceName = 'execution-scope-sibling';
const siblingProfileName = 'playwright-execution-scope-sibling';

export class ExecutionScopesPage {
  public constructor(private readonly page: Page) {}

  public async ensureFixture(consoleUrl: string): Promise<ExecutionScopeFixture> {
    const original = await this.identityContext(consoleUrl);
    await this.ensureSiblingTenant(consoleUrl);
    await this.ensureSiblingWorkspace(consoleUrl, original.context.tenantId);
    const context = await this.identityContext(consoleUrl);
    const siblingWorkspace = context.availableWorkspaces.find(value =>
      value.tenantId === original.context.tenantId && value.name === siblingWorkspaceName);
    const siblingTenantWorkspace = context.availableWorkspaces.find(value =>
      value.tenantName === 'playwright-sibling' && value.name === 'playwright-sibling');
    if (!siblingWorkspace || !siblingTenantWorkspace) {
      throw new Error('The execution-scope fixture did not expose both sibling Workspaces.');
    }

    const scopes = {
      instance: '/instance',
      tenant: `/tenants/${original.context.tenantId}`,
      workspace: `/workspaces/${original.context.workspaceId}`,
    };
    await this.ensureInstanceModelProfile(consoleUrl, scopes.tenant);
    const agent = await this.ensureInstanceAgent(consoleUrl, scopes.tenant);
    await this.ensureInstanceFlow(consoleUrl, agent.uid, scopes.tenant);

    return {
      agentName,
      modelProfileName,
      flowName,
      agentUid: agent.uid,
      agentGeneration: agent.generation,
      tenantId: original.context.tenantId,
      workspaceId: original.context.workspaceId,
      siblingWorkspaceId: siblingWorkspace.id,
      siblingTenantId: siblingTenantWorkspace.tenantId,
      siblingTenantWorkspaceId: siblingTenantWorkspace.id,
      scopes,
    };
  }

  public async executeFromWorkspaceConsole(consoleUrl: string, fixture: ExecutionScopeFixture): Promise<ScopedExecutionEvidence> {
    const scopeRef = fixture.scopes.workspace;
    await this.selectWorkspace(consoleUrl, fixture.workspaceId);

    await this.open(
      `${consoleUrl}/agents/${encodeURIComponent(fixture.agentName)}/run?scopeRef=${encodeURIComponent('/instance')}`,
      TestIds.flowObservability.agentRunner,
    );
    await expect(this.agentRunnerHeaderScope).toContainText('Instance');
    await expect(this.agentRunnerFormScope).toHaveCount(0);
    const prompt = this.page.getByTestId(TestIds.flowObservability.agentRunPrompt);
    await expect(prompt).toHaveAttribute('rows', '12');
    const submit = this.page.getByTestId(TestIds.flowObservability.agentRunSubmit);
    const promptValue = 'Run the Instance Agent from the selected Workspace.';
    await expect(async () => {
      await prompt.fill(promptValue);
      await prompt.dispatchEvent('change');
      await expect(prompt).toHaveValue(promptValue);
      await expect(submit).toBeEnabled();
    }).toPass({ timeout: 30_000 });
    await submit.click();
    const agentRun = this.page.getByTestId(TestIds.flowObservability.agentRunDetails);
    await agentRun.waitFor({ state: 'visible' });
    await expect.poll(async () => await agentRun.getAttribute('data-run-state'), { timeout: 90_000 }).toBe('Succeeded');
    const runtimeRunId = await agentRun.getAttribute('data-run-id');
    if (!runtimeRunId) throw new Error('The Agent runner did not expose the created Runtime Run identifier.');
    const runtime = await this.read<RuntimeRunWire>(`${consoleUrl}/api/runtime/runs/${encodeURIComponent(runtimeRunId)}`);

    await this.open(
      `${consoleUrl}/flows/${encodeURIComponent(fixture.flowName)}?scopeRef=${encodeURIComponent('/instance')}`,
      TestIds.flowObservability.flowDetails,
    );
    await expect(async () => {
      await selectResourceSection(this.page, 'runs');
      await expect(this.page.getByTestId(TestIds.flowObservability.flowRunOpen)).toBeVisible();
    }).toPass({ timeout: 30_000 });
    await this.page.getByTestId(TestIds.flowObservability.flowRunOpen).click();
    const flowInput = this.page.getByRole('textbox', { name: 'JSON input' });
    await flowInput.fill('{}');
    await flowInput.dispatchEvent('change');
    await this.page.getByTestId(TestIds.flowObservability.flowRunSubmit).click();
    await this.page.waitForURL(/\/flow-runs\/[^?]+\?scopeRef=/, { timeout: 30_000 });
    await this.page.getByTestId(TestIds.flowObservability.runDetails).waitFor({ state: 'visible' });
    const flowRunId = decodeURIComponent(new URL(this.page.url()).pathname.split('/').at(-1) ?? '');
    if (!flowRunId) throw new Error('The Flow runner did not navigate to the created Flow Run.');
    await expect.poll(async () => flowStatus(await this.read<FlowRunWire>(
      `${consoleUrl}/api/flowRuns/${encodeURIComponent(flowRunId)}`)),
    { timeout: 90_000 }).toBe('Succeeded');
    const flow = await this.read<FlowRunWire>(`${consoleUrl}/api/flowRuns/${encodeURIComponent(flowRunId)}`);
    if (!flow.workItemResourceId) throw new Error(`Flow Run '${flow.id}' did not expose its WorkItem.`);
    const work = await this.waitForWorkItem(consoleUrl, flow.workItemResourceId, scopeRef);
    expect(runtime.executionScopeRef).toBe(scopeRef);
    expect(runtime.properties.agent.scopeRef).toBe('/instance');
    expect(flow.executionScopeRef).toBe(scopeRef);
    expect(flow.definitionScopeRef).toBe('/instance');
    expect(work.executionScopeRef).toBe(scopeRef);
    return { scopeRef, runtimeRunId: runtime.id, flowRunId: flow.id, workItemId: work.id };
  }

  public async exerciseUnavailableModelProfileDiagnostic(
    consoleUrl: string,
    fixture: ExecutionScopeFixture,
  ): Promise<ModelProfileDiagnosticEvidence> {
    const profile = await this.resolveExactResourceIdentity(
      consoleUrl,
      fixture.scopes.instance,
      'ModelProfile',
      fixture.modelProfileName,
    );
    const policyUrl = `${consoleUrl}/api/resource-access-policies/${profile.uid}`;
    const ownerHeaders = { 'X-Agentstration-Context': fixture.scopes.instance };
    const current = await this.page.request.get(policyUrl, { headers: ownerHeaders });
    expect(current.status(), await current.text()).toBe(200);
    const original = await current.json() as {
      resource: Record<string, unknown>;
      grants: Array<{ targetScopeRef: string; actions: string[]; includeDescendants: boolean }>;
    };
    const etag = current.headers()['etag'];
    const withoutTenant = original.grants.filter(grant => grant.targetScopeRef !== fixture.scopes.tenant);

    const denied = await this.page.request.put(policyUrl, {
      headers: { ...ownerHeaders, ...(etag ? { 'If-Match': etag } : {}) },
      data: { resource: original.resource, grants: withoutTenant },
    });
    expect(denied.status(), await denied.text()).toBe(200);

    try {
      await this.selectWorkspace(consoleUrl, fixture.workspaceId);
      await this.open(
        `${consoleUrl}/flows/${encodeURIComponent(fixture.flowName)}?scopeRef=${encodeURIComponent(fixture.scopes.instance)}`,
        TestIds.flowObservability.flowDetails,
      );
      const openRun = this.page.getByTestId(TestIds.flowObservability.flowRunOpen);
      await expect(async () => {
        await selectResourceSection(this.page, 'runs');
        await expect(openRun).toBeVisible({ timeout: 2_000 });
      }).toPass({ timeout: 20_000 });
      await openRun.click();
      await this.page.getByTestId(TestIds.flowObservability.flowRunDialog).waitFor({ state: 'visible' });
      const flowInput = this.page.getByRole('textbox', { name: 'JSON input' });
      await flowInput.fill('{}');
      await flowInput.dispatchEvent('change');
      await this.page.getByTestId(TestIds.flowObservability.flowRunSubmit).click();
      await this.page.waitForURL(/\/flow-runs\/[^?]+\?scopeRef=/, { timeout: 30_000 });
      await this.page.getByTestId(TestIds.flowObservability.runDetails).waitFor({ state: 'visible' });
      const flowRunId = decodeURIComponent(new URL(this.page.url()).pathname.split('/').at(-1) ?? '');
      if (!flowRunId) throw new Error('The failed Flow execution did not expose its Flow Run identifier.');
      await expect.poll(async () => {
        const run = await this.read<FlowRunWire & { error?: { code?: string } }>(
          `${consoleUrl}/api/flowRuns/${encodeURIComponent(flowRunId)}`,
        );
        return run.error?.code;
      }, { timeout: 90_000 }).toBe('agent_model_profile_unavailable');

      const error = this.runError;
      await expect(error).not.toContainText('agent_model_profile_unavailable');
      await error.getByRole('button', { name: ExpectedTextByLocale['en-US'].flowDiagnostics.showErrorDetails, exact: true }).click();
      await expect(error).toContainText('agent_model_profile_unavailable');
      await expect(error).toContainText(ExpectedTextByLocale['en-US'].flowDiagnostics.modelProfileUnavailable);
      await expect(error).toContainText(fixture.modelProfileName);
      await expect(error).not.toContainText(/stack trace|authorization|forbidden|secret|prompt|provider response/i);

      await this.page.request.put(`${consoleUrl}/api/identity/preferences`, { data: { theme: 'Dark', language: 'fr-FR' } });
      await this.page.request.get(`${consoleUrl}/_culture?culture=fr-FR&returnUrl=%2F`);
      await this.open(this.page.url(), TestIds.flowObservability.runDetails);
      const localizedError = this.runError;
      await expect(localizedError).not.toContainText('agent_model_profile_unavailable');
      await localizedError.getByRole('button', { name: ExpectedTextByLocale['fr-FR'].flowDiagnostics.showErrorDetails, exact: true }).click();
      await expect(localizedError).toContainText('agent_model_profile_unavailable');
      await expect(localizedError).toContainText(ExpectedTextByLocale['fr-FR'].flowDiagnostics.modelProfileUnavailable);
      await expect(localizedError).toContainText(fixture.modelProfileName);
      await expect(localizedError).not.toContainText(/stack trace|authorization|forbidden|secret|prompt|provider response/i);

      await this.page.request.put(`${consoleUrl}/api/identity/preferences`, { data: { theme: 'Dark', language: 'en-US' } });
      await this.page.request.get(`${consoleUrl}/_culture?culture=en-US&returnUrl=%2F`);
      return { scopeRef: fixture.scopes.workspace, flowRunId };
    } finally {
      const latest = await this.page.request.get(policyUrl, { headers: ownerHeaders });
      expect(latest.status(), await latest.text()).toBe(200);
      const restored = await this.page.request.put(policyUrl, {
        headers: {
          ...ownerHeaders,
          ...(latest.headers()['etag'] ? { 'If-Match': latest.headers()['etag']! } : {}),
        },
        data: { resource: original.resource, grants: original.grants },
      });
      expect(restored.status(), await restored.text()).toBe(200);
    }
  }

  public get runError(): Locator { return this.page.getByTestId(TestIds.flowObservability.runError); }

  public async openRuntimeRun(consoleUrl: string, evidence: ScopedExecutionEvidence): Promise<void> {
    await this.open(
      `${consoleUrl}/runs/${encodeURIComponent(evidence.runtimeRunId)}?scopeRef=${encodeURIComponent(evidence.scopeRef)}`,
      TestIds.flowObservability.agentRunner,
    );
    await selectResourceSection(this.page, 'run');
    await expect(this.agentRunnerHeaderScope).toHaveAttribute('data-scope-ref', evidence.scopeRef);
    await expect(this.agentRunnerFormScope).toHaveCount(0);
    await selectResourceSection(this.page, 'execution/details');
    await expect(this.agentRunDefinitionScope).toContainText('Instance');
  }

  public async expectLastAgentEventAboveMobileNavigation(): Promise<void> {
    await selectResourceSection(this.page, 'execution/activity');
    const activity = this.page.locator('.flow-timeline-list:visible');
    await expect(activity).toBeVisible();
    await expect.poll(() => activity.evaluate(list => list.scrollHeight > list.clientHeight)).toBe(true);

    // Use real Tab navigation. Focusing through a locator can scroll the list into view first.
    for (let step = 0; step < 12 && !await activity.evaluate(list => list === document.activeElement); step++) {
      await this.page.keyboard.press('Tab');
    }
    await expect(activity).toBeFocused();
    await this.page.keyboard.press('End');
    await expect.poll(() => activity.evaluate(list => {
      const last = list.lastElementChild;
      if (!last || list.scrollHeight - list.clientHeight - list.scrollTop > 1) return false;
      const { left, width, bottom } = last.getBoundingClientRect();
      return last.contains(document.elementFromPoint(left + width / 2, bottom - 2));
    }), 'The last event clears the fixed navigation after one End keypress').toBe(true);
    await expect(activity).toBeFocused();
  }

  public async openFlowRun(consoleUrl: string, evidence: ScopedExecutionEvidence): Promise<void> {
    await this.open(
      `${consoleUrl}/flow-runs/${encodeURIComponent(evidence.flowRunId)}?scopeRef=${encodeURIComponent(evidence.scopeRef)}`,
      TestIds.flowObservability.runDetails,
    );
    await expect(this.flowRunDefinitionScope).toContainText('/instance');
    await expect(this.flowRunExecutionScope).toContainText(evidence.scopeRef);
  }

  public async recoverFlowRunThroughWorkspaceList(consoleUrl: string, evidence: ScopedExecutionEvidence): Promise<void> {
    await this.open(`${consoleUrl}/flow-runs`, TestIds.flowObservability.runs);
    const link = this.page.locator(`a.resource-name-link[href^="/flow-runs/${evidence.flowRunId}?"]`);
    await expect(link).toBeVisible();
    await expect(link).toHaveAttribute(
      'href',
      `/flow-runs/${evidence.flowRunId}?scopeRef=${encodeURIComponent(evidence.scopeRef)}`,
    );
    await link.click();
    await this.page.getByTestId(TestIds.flowObservability.runDetails).waitFor({ state: 'visible' });
    await expect(this.flowRunDefinitionScope).toContainText('/instance');
    await expect(this.flowRunExecutionScope).toContainText(evidence.scopeRef);
  }

  public async expectWorkspaceIsolation(consoleUrl: string, fixture: ExecutionScopeFixture, evidence: ScopedExecutionEvidence): Promise<void> {
    await this.selectWorkspace(consoleUrl, fixture.siblingWorkspaceId);
    await this.expectNotFound(`${consoleUrl}/api/runtime/runs/${encodeURIComponent(evidence.runtimeRunId)}`);
    await this.expectNotFound(`${consoleUrl}/api/flowRuns/${encodeURIComponent(evidence.flowRunId)}`);
    await this.expectNotFound(`${consoleUrl}/api/work/workitems/${encodeURIComponent(evidence.workItemId)}`);

    await this.expectUnrelatedTenantDenied(consoleUrl, fixture, [evidence]);

    await this.selectWorkspace(consoleUrl, fixture.workspaceId);
  }

  public async assertLocalizedLabels(consoleUrl: string, evidence: ScopedExecutionEvidence): Promise<void> {
    await this.page.request.put(`${consoleUrl}/api/identity/preferences`, { data: { theme: 'Dark', language: 'fr-FR' } });
    await this.page.request.get(`${consoleUrl}/_culture?culture=fr-FR&returnUrl=%2F`);
    await this.openFlowRun(consoleUrl, evidence);
    await expect(this.flowRunDefinitionScope.getByText('Périmètre de définition', { exact: true })).toBeVisible();
    await expect(this.flowRunExecutionScope.getByText('Périmètre d’exécution', { exact: true })).toBeVisible();
    await this.page.request.put(`${consoleUrl}/api/identity/preferences`, { data: { theme: 'Dark', language: 'en-US' } });
    await this.page.request.get(`${consoleUrl}/_culture?culture=en-US&returnUrl=%2F`);
    await this.openFlowRun(consoleUrl, evidence);
    await expect(this.flowRunDefinitionScope.getByText('Definition scope', { exact: true })).toBeVisible();
    await expect(this.flowRunExecutionScope.getByText('Execution scope', { exact: true })).toBeVisible();
  }

  private get agentRunnerHeaderScope(): Locator { return this.page.getByTestId(TestIds.flowObservability.agentRunner).locator('.resource-header-badges [data-scope-ref]'); }
  private get agentRunnerFormScope(): Locator { return this.page.getByTestId(TestIds.flowObservability.agentRunner).locator('#agent-runner-form [data-scope-ref]'); }
  public get agentRunDefinitionScope(): Locator { return this.page.getByTestId(TestIds.flowObservability.agentRunDefinitionScope); }
  public get flowRunDefinitionScope(): Locator { return this.page.getByTestId(TestIds.flowObservability.flowRunDefinitionScope); }
  public get flowRunExecutionScope(): Locator { return this.page.getByTestId(TestIds.flowObservability.flowRunExecutionScope); }

  private async ensureSiblingTenant(consoleUrl: string): Promise<void> {
    const catalog = await this.read<{ catalog: { profiles: Array<{ name: string }> } }>(`${consoleUrl}/api/bootstrap/profiles`);
    expect(catalog.catalog.profiles.some(profile => profile.name === siblingProfileName)).toBe(true);
    const previewResponse = await this.page.request.post(`${consoleUrl}/api/bootstrap/profiles/preview`, {
      data: { profiles: [siblingProfileName] },
    });
    const previewText = await previewResponse.text();
    expect(previewResponse.status(), previewText).toBe(200);
    const preview = JSON.parse(previewText) as { digest: string; resources: Array<{ disposition: string | number }> };
    if (preview.resources.every(resource => resource.disposition === 'Skip' || resource.disposition === 1)) return;
    const apply = await this.page.request.post(`${consoleUrl}/api/bootstrap/applications`, {
      data: { profiles: [siblingProfileName], expectedDigest: preview.digest },
    });
    expect(apply.status(), await apply.text()).toBe(202);
    const application = await apply.json() as { metadata: { name: string } };
    await expect.poll(async () => {
      const current = await this.read<{ definition: { status: string } }>(`${consoleUrl}/api/bootstrap/applications/${application.metadata.name}`);
      return current.definition.status;
    }, { timeout: 60_000 }).toBe('succeeded');
  }

  private async ensureSiblingWorkspace(consoleUrl: string, tenantId: string): Promise<void> {
    const context = await this.identityContext(consoleUrl);
    if (context.availableWorkspaces.some(value => value.tenantId === tenantId && value.name === siblingWorkspaceName)) return;
    const created = await this.page.request.post(`${consoleUrl}/api/identity/workspaces`, {
      data: { name: siblingWorkspaceName, displayName: 'Execution scope sibling Workspace' },
    });
    expect(created.status(), await created.text()).toBe(201);
  }

  private async ensureInstanceAgent(consoleUrl: string, tenantScope: string): Promise<AgentWire> {
    const url = `${consoleUrl}/api/agents/${agentName}?scopeRef=${encodeURIComponent('/instance')}`;
    const contextHeaders = { 'X-Agentstration-Context': '/instance' };
    const current = await this.page.request.get(url, { headers: contextHeaders });
    let agent: AgentWire;
    if (current.status() === 404) {
      const created = await this.page.request.put(`${consoleUrl}/api/agents/${agentName}`, {
        headers: { ...contextHeaders, 'If-None-Match': '*' },
        data: {
          apiVersion: 'agentstration.io/v1', kind: 'Agent', scopeRef: '/instance',
          metadata: { name: agentName, namespace: 'default' },
          definition: {
            displayName: 'Hierarchical execution Agent',
            description: 'Deterministic Instance Agent for exact execution-scope browser coverage.',
            instructions: 'Return a concise deterministic response.',
            modelProfile: { name: modelProfileName, namespace: 'default', scopeRef: '/instance' },
            runtimeProfile: { name: 'maf-builtin', namespace: 'default', scopeRef: '/instance' },
            tools: [], toolSets: [], behaviors: [], middleware: [], contextProviders: [], settings: {},
          },
        },
      });
      expect(created.status(), await created.text()).toBe(200);
      agent = await created.json() as AgentWire;
    } else {
      expect(current.status(), await current.text()).toBe(200);
      agent = await current.json() as AgentWire;
    }
    await this.grantDescendantUse(consoleUrl, agent, tenantScope);
    const revisionName = `${agentName}--${agent.generation.toString().padStart(6, '0')}`;
    let revision = await this.page.request.get(
      `${consoleUrl}/api/agents/${agentName}/revisions/${revisionName}?scopeRef=${encodeURIComponent('/instance')}`,
      { headers: contextHeaders },
    );
    if (revision.status() === 404) {
      const prepared = await this.page.request.post(
        `${consoleUrl}/api/runtime/agents/${agentName}/prepare?generation=${agent.generation}&scopeRef=${encodeURIComponent('/instance')}`,
        { headers: contextHeaders },
      );
      expect(prepared.status(), await prepared.text()).toBe(200);
      revision = await this.page.request.get(
        `${consoleUrl}/api/agents/${agentName}/revisions/${revisionName}?scopeRef=${encodeURIComponent('/instance')}`,
        { headers: contextHeaders },
      );
    }
    expect(revision.status(), await revision.text()).toBe(200);
    return agent;
  }

  private async ensureInstanceModelProfile(consoleUrl: string, tenantScope: string): Promise<void> {
    const contextHeaders = { 'X-Agentstration-Context': '/instance' };
    const providerUrl = `${consoleUrl}/api/modelproviders/${modelProviderName}?scopeRef=${encodeURIComponent('/instance')}`;
    const currentProvider = await this.page.request.get(providerUrl, { headers: contextHeaders });
    let provider: AgentWire;
    if (currentProvider.status() === 404) {
      const created = await this.page.request.post(`${consoleUrl}/api/modelproviders`, {
        headers: contextHeaders,
        data: {
          name: modelProviderName,
          namespace: 'default',
          scopeRef: '/instance',
          properties: {
            displayName: 'Execution scope Ollama',
            extension: { name: 'ollama-extension', namespace: 'default' },
            contributionId: 'ollama',
            valueBindings: [],
            specificationOverrides: {},
          },
        },
      });
      expect(created.status(), await created.text()).toBe(201);
      provider = await created.json() as AgentWire;
    } else {
      expect(currentProvider.status(), await currentProvider.text()).toBe(200);
      provider = await currentProvider.json() as AgentWire;
    }
    await this.grantDescendantUse(consoleUrl, provider, tenantScope);
    const refreshed = await this.page.request.post(
      `${consoleUrl}/api/modelproviders/${modelProviderName}/models/refresh`,
      { headers: contextHeaders },
    );
    expect(refreshed.status(), await refreshed.text()).toBe(202);
    await waitForModelDiscovery(this.page, consoleUrl, modelProviderName, contextHeaders);

    const profileUrl = `${consoleUrl}/api/modelprofiles/${modelProfileName}?scopeRef=${encodeURIComponent('/instance')}`;
    const currentProfile = await this.page.request.get(profileUrl, { headers: contextHeaders });
    let profile: AgentWire;
    if (currentProfile.status() === 404) {
      const created = await this.page.request.post(`${consoleUrl}/api/modelprofiles`, {
        headers: contextHeaders,
        data: {
          name: modelProfileName,
          namespace: 'default',
          scopeRef: '/instance',
          properties: {
            displayName: 'Execution scope reasoning',
            description: 'Deterministic Instance model profile for exact execution-scope browser coverage.',
            provider: { name: modelProviderName, namespace: 'default', scopeRef: '/instance' },
            model: { name: 'qwen3:1.7b' },
            generation: { temperature: 0 },
            reasoning: { mode: 0 },
            output: { format: 0, strict: false },
            providerOptions: {},
            secretBindings: [],
          },
        },
      });
      expect(created.status(), await created.text()).toBe(201);
      profile = await created.json() as AgentWire;
    } else {
      expect(currentProfile.status(), await currentProfile.text()).toBe(200);
      profile = await currentProfile.json() as AgentWire;
    }
    await this.grantDescendantUse(consoleUrl, profile, tenantScope);
    const runtimeProfile = await this.resolveExactResourceIdentity(
      consoleUrl,
      '/instance',
      'RuntimeProfile',
      'maf-builtin',
    );
    await this.grantDescendantUse(consoleUrl, runtimeProfile, tenantScope);
  }

  private async ensureInstanceFlow(consoleUrl: string, agentUid: string, tenantScope: string): Promise<void> {
    const contextHeaders = { 'X-Agentstration-Context': '/instance' };
    const current = await this.page.request.get(
      `${consoleUrl}/api/flows/${flowName}?scopeRef=${encodeURIComponent('/instance')}`,
      { headers: contextHeaders },
    );
    if (current.status() === 404) {
      const created = await this.page.request.post(`${consoleUrl}/api/flows`, {
        headers: contextHeaders,
        data: {
          name: flowName, displayName: 'Hierarchical execution Flow',
          description: 'Deterministic Instance Flow for exact execution-scope browser coverage.',
          version: '1.0.0', enabled: true, scopeRef: '/instance',
          definition: {
            flowKind: 'direct',
            target: { kind: 0, id: agentName, namespace: 'default', scopeRef: '/instance', resourceUid: agentUid },
          },
        },
      });
      expect(created.status(), await created.text()).toBe(201);
      const published = await this.page.request.post(
        `${consoleUrl}/api/flows/${flowName}/versions?scopeRef=${encodeURIComponent('/instance')}`,
        { headers: contextHeaders, data: { version: '1.0.0', activate: true } },
      );
      expect(published.status(), await published.text()).toBe(201);
    } else {
      expect(current.status(), await current.text()).toBe(200);
    }
    const flow = await this.resolveExactResourceIdentity(consoleUrl, '/instance', 'Flow', flowName);
    await this.grantDescendantUse(consoleUrl, flow, tenantScope);
  }

  public async grantDescendantUse(consoleUrl: string, resource: ResourceIdentityWire, tenantScope: string): Promise<void> {
    const url = `${consoleUrl}/api/resource-access-policies/${resource.uid}`;
    const contextHeaders = { 'X-Agentstration-Context': '/instance' };
    const current = await this.page.request.get(url, { headers: contextHeaders });
    const grants = current.status() === 404
      ? []
      : ((await current.json()) as { grants: Array<{ targetScopeRef: string; actions: string[]; includeDescendants: boolean }> }).grants;
    if (grants.some(grant => grant.targetScopeRef === tenantScope
      && grant.includeDescendants && grant.actions.includes('discover') && grant.actions.includes('use'))) return;
    const saved = await this.page.request.put(url, {
      headers: {
        ...contextHeaders,
        ...(current.status() === 200 && current.headers()['etag'] ? { 'If-Match': current.headers()['etag']! } : {}),
      },
      data: {
        resource: {
          uid: resource.uid, ownerScopeRef: '/instance', namespace: resource.namespace,
          kind: resource.kind, generation: resource.generation,
        },
        grants: [
          ...grants.filter(grant => grant.targetScopeRef !== tenantScope),
          { targetScopeRef: tenantScope, actions: ['discover', 'use'], includeDescendants: true },
        ],
      },
    });
    expect(saved.status(), await saved.text()).toBe(200);
  }

  private async resolveExactResourceIdentity(
    consoleUrl: string,
    scopeRef: string,
    kind: string,
    name: string,
  ): Promise<ResourceIdentityWire> {
    const response = await this.page.request.get(`${consoleUrl}/api/resource-scopes`, {
      headers: { 'X-Agentstration-Context': scopeRef },
    });
    expect(response.status(), await response.text()).toBe(200);
    const inventory = await response.json() as {
      scopes: Array<{
        scopeRef: string;
        resources: Array<{ uid: string; namespace: string; kind: string; name: string }>;
      }>;
    };
    const resource = inventory.scopes.find(scope => scope.scopeRef === scopeRef)?.resources
      .find(candidate => candidate.kind === kind && candidate.name === name);
    expect(resource, `${kind} '${name}' in '${scopeRef}'`).toBeDefined();
    return resource!;
  }

  private runtimeRunRequest(fixture: ExecutionScopeFixture, scopeRef: string): object {
    return {
      executionScopeRef: scopeRef,
      agent: {
        resourceId: fixture.agentName, version: fixture.agentGeneration, namespace: 'default',
        scopeRef: '/instance', resourceUid: fixture.agentUid,
      },
      input: { messages: [{ role: 'User', content: `Execute deterministically at ${scopeRef}.` }] },
      origin: 'Api',
    };
  }

  private async waitForWorkItem(consoleUrl: string, workItemId: string, scopeRef: string): Promise<WorkItemWire> {
    const url = `${consoleUrl}/api/work/workitems/${encodeURIComponent(workItemId)}?scopeRef=${encodeURIComponent(scopeRef)}`;
    await expect.poll(async () => workStatus(await this.read<WorkItemWire>(url)), { timeout: 90_000 }).toBe('Completed');
    return await this.read<WorkItemWire>(url);
  }

  private async identityContext(consoleUrl: string): Promise<IdentityContextWire> {
    return await this.read<IdentityContextWire>(`${consoleUrl}/api/identity/context`);
  }

  private async selectWorkspace(consoleUrl: string, workspaceId: string): Promise<void> {
    const selected = await this.page.request.post(`${consoleUrl}/bff/identity/context/workspace`, { data: { workspaceId } });
    expect(selected.status(), await selected.text()).toBe(200);
  }

  private async expectUnrelatedTenantDenied(
    consoleUrl: string,
    fixture: ExecutionScopeFixture,
    evidence: ScopedExecutionEvidence[],
  ): Promise<void> {
    const suffix = Date.now().toString(36);
    const userName = `execution-scope-member-${suffix}`;
    const password = 'Execution-Scope-Member-812!';
    const accountResponse = await this.page.request.post(`${consoleUrl}/api/identity/accounts`, {
      data: {
        userName,
        password,
        displayName: 'Execution scope member',
        email: null,
        workspaceId: fixture.siblingTenantWorkspaceId,
        role: 'Member',
      },
    });
    expect(accountResponse.status(), await accountResponse.text()).toBe(201);

    const browser = this.page.context().browser();
    if (!browser) throw new Error('The browser context is unavailable.');
    const memberContext = await browser.newContext({ locale: 'en-US', colorScheme: 'dark' });
    const memberPage = await memberContext.newPage();
    try {
      await new LoginPage(memberPage).signIn(consoleUrl, userName, password);
      const selected = await memberPage.request.post(`${consoleUrl}/bff/identity/context/workspace`, {
        data: { workspaceId: fixture.siblingTenantWorkspaceId },
      });
      expect(selected.status(), await selected.text()).toBe(200);
      const memberIdentity = await memberPage.request.get(`${consoleUrl}/api/identity/context`);
      const memberIdentityBody = await memberIdentity.text();
      expect(memberIdentity.status(), memberIdentityBody).toBe(200);
      expect((JSON.parse(memberIdentityBody) as IdentityContextWire).context.tenantId).toBe(fixture.siblingTenantId);
      const deniedScope = `/workspaces/${fixture.siblingTenantWorkspaceId}`;
      const denied = await memberPage.request.post(`${consoleUrl}/api/runtime/runs`, {
        data: this.runtimeRunRequest(fixture, deniedScope),
      });
      const deniedBody = await denied.text();
      expect(denied.status(), deniedBody).toBe(404);
      expect(deniedBody).toContain('resource_not_found');
      for (const item of evidence) {
        for (const path of [
          `/api/runtime/runs/${encodeURIComponent(item.runtimeRunId)}`,
          `/api/flowRuns/${encodeURIComponent(item.flowRunId)}`,
          `/api/work/workitems/${encodeURIComponent(item.workItemId)}`,
        ]) {
          const response = await memberPage.request.get(`${consoleUrl}${path}`);
          expect(response.status(), await response.text()).toBe(404);
        }
      }
    } finally {
      await memberContext.close();
    }
  }

  private async expectNotFound(url: string): Promise<void> {
    const response = await this.page.request.get(url);
    expect(response.status(), await response.text()).toBe(404);
  }

  private async read<T>(url: string): Promise<T> {
    const response = await this.page.request.get(url);
    const body = await response.text();
    expect(response.status(), body).toBe(200);
    return JSON.parse(body) as T;
  }

  private async open(url: string, marker: string): Promise<void> {
    const target = new URL(url);
    const scopeRef = await this.page.getByTestId(TestIds.console.shell)
      .getAttribute('data-context-scope')
      .catch(() => null);
    if (scopeRef && !target.searchParams.has('context')) target.searchParams.set('context', scopeRef);
    const previous = new URL(this.page.url());
    const sameDocument = previous.origin === target.origin && previous.pathname === target.pathname && previous.search === target.search;
    let response = await this.page.goto(target.toString(), { waitUntil: 'domcontentloaded' });
    if (!response && sameDocument) response = await this.page.reload({ waitUntil: 'domcontentloaded' });
    if (!response?.ok()) throw new Error(`Execution-scope route '${url}' returned HTTP ${response?.status() ?? 'no response'}.`);
    await this.page.getByTestId(marker).waitFor({ state: 'visible' });
    if (marker === TestIds.flowObservability.runDetails) {
      await expect(this.page.locator('.resource-details-navigation .resource-navigation')).toHaveAttribute('data-navigation-ready', 'true');
    }
    if (marker === TestIds.flowObservability.agentRunner) {
      await expect(this.page.getByTestId(marker)).toHaveAttribute('data-interactive', 'true');
    }
  }
}

function flowStatus(run: FlowRunWire): string {
  return typeof run.status === 'string' ? run.status : ['Pending', 'Running', 'WaitingForInput', 'Succeeded', 'Failed', 'Cancelled', 'TimedOut', 'WaitingForChild'][run.status] ?? `${run.status}`;
}

function workStatus(work: WorkItemWire): string {
  return typeof work.status === 'string' ? work.status : ['Created', 'Queued', 'Running', 'WaitingForInput', 'WaitingForApproval', 'Paused', 'Completed', 'Failed', 'Cancelled'][work.status] ?? `${work.status}`;
}
