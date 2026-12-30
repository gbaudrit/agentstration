import { selectResourceSection } from './resource-sections.js';
import { expect, type APIResponse, type Locator, type Page } from '@playwright/test';
import { TestIds } from '../contracts/test-ids.js';
import type { ExpectedText, SupportedTestLocale } from '../locales/expected-text.js';
import { AgentEditorPage } from './agent-editor.page.js';
import { ConsoleAdministrationPage } from './console-administration.page.js';
import { LoginPage } from './login.page.js';

interface Exposure {
  toolSet: { name: string };
  toolSetVersion: string;
  operations: { route: string; tool: { name: string }; proposal: { definitionName: string } }[];
}

export interface AgentPinEvidence {
  toolSetName: string;
  excluded: string[];
  revisionUrl: string;
  revision: unknown;
  agentUrl: string;
  selected: string;
  definitionName: string;
}

export class GovernedKnowledgePage {
  private publishedHash?: string;
  public constructor(private readonly page: Page) {}
  public get publishedTools(): Locator { return this.page.getByTestId(TestIds.governedKnowledge.toolSetDetails); }
  public get versions(): Locator { return this.page.getByTestId(TestIds.governedKnowledge.toolSetVersions); }
  public get pinnedAssignment(): Locator { return this.page.getByTestId(TestIds.governedKnowledge.activeAssignments); }

  private toolSetCard(name: string, version: string): Locator {
    return this.page.getByTestId(TestIds.agentEditor.toolSetConfiguration)
      .locator(`article[data-toolset][data-version="${version}"]`)
      .filter({ has: this.page.getByRole('link', { name, exact: true }) });
  }

  public async publishExposure(consoleUrl: string, knowledge: string, scope: string, text: ExpectedText['governedKnowledge']): Promise<void> {
    const url = new URL(`/data-projections/${knowledge}`, consoleUrl);
    url.search = new URLSearchParams({ namespace: 'default', context: scope, scopeRef: scope }).toString();
    url.hash = 'tools';
    await this.page.goto(url.toString());
    await selectResourceSection(this.page, 'tools');
    const exposurePanel = this.page.getByTestId(TestIds.governedKnowledge.exposure);
    await exposurePanel.getByRole('button', { name: text.publishExposure, exact: true }).click();
    const publication = this.page.getByTestId(TestIds.governedKnowledge.publicationDialog);
    const versionField = publication.getByTestId(TestIds.schemaDrivenSources.knowledgeExposureVersion);
    await expect(versionField).toHaveValue('1.0.0');
    await expect(versionField).toBeEditable();
    await publication.getByTestId(TestIds.governedKnowledge.confirmPublication).click();
    await expect(exposurePanel.getByTestId(TestIds.governedKnowledge.toolLink)).toHaveCount(6);
    const response = await this.page.request.get(`${consoleUrl}/api/projections/${knowledge}/tool-exposure?scopeRef=${encodeURIComponent(scope)}`);
    await status(response, 200);
    const exposure = await response.json() as Exposure;
    expect(exposure.toolSetVersion).toBe('1.0.0');
    expect(exposure.operations).toHaveLength(6);
    expect(exposure.operations.filter(item => item.route.endsWith('.describe'))).toHaveLength(2);
    expect(exposure.operations.some(item => item.route === 'describe')).toBe(true);
    await expect(exposurePanel.getByRole('tab', { name: text.publishedTools })).toHaveAttribute('aria-selected', 'true');
    const pageSize = exposurePanel.locator('.collection-pager select');
    await expect(pageSize).toHaveValue('20');
    await pageSize.selectOption('50');
    await expect(pageSize).toHaveValue('50');
    await exposurePanel.locator('.collection-actions-menu summary').first().click();
    await exposurePanel.getByTestId(TestIds.governedKnowledge.toolPreview).first().click();
    const toolPreview = this.page.getByTestId(TestIds.governedKnowledge.toolPreviewBody);
    await expect(this.page.getByRole('dialog').filter({ has: toolPreview })).toBeVisible();
    await expect(toolPreview.locator('.tool-contract')).toHaveCount(2);
    await this.page.keyboard.press('Escape');
    await expect(toolPreview).toHaveCount(0);
    await expect(exposurePanel.getByTestId(TestIds.governedKnowledge.queryToolSet)).toHaveAccessibleName(text.openToolSet);
    await exposurePanel.getByTestId(TestIds.governedKnowledge.toolLink).first().click();
    await expect(this.page.getByTestId(TestIds.governedKnowledge.toolSource)).toHaveAttribute('href', /&toolsView=published#tools$/);
    await this.page.getByTestId(TestIds.governedKnowledge.toolToolSet).click();
    await expect(this.publishedTools).toBeVisible();
    await expect(this.page.getByTestId(TestIds.governedKnowledge.toolSetSource)).toHaveAttribute('href', /&toolsView=published#tools$/);
    await selectResourceSection(this.page, 'versions');
    const version = this.page.getByTestId(TestIds.governedKnowledge.toolSetVersion);
    await expect(version).toHaveCount(1);
    this.publishedHash = await version.locator('code').first().innerText();
    expect(this.publishedHash).toMatch(/^[a-f0-9]{64}$/i);
    for (const operation of exposure.operations) {
      await expect(version).toContainText(operation.tool.name);
      await expect(version).toContainText(`knowledge.${operation.route}`);
    }
    await selectResourceSection(this.page, 'overview');
    const overview = this.publishedTools.locator('.resource-overview');
    const identity = overview.locator('.resource-identity-summary');
    const configuration = overview.locator('.resource-configuration-summary');
    for (const panel of [identity, configuration]) {
      const disclosure = panel.locator('.panel-disclosure');
      if (await disclosure.getAttribute('aria-expanded') === 'false') await disclosure.click();
    }
    await expect(configuration).toBeVisible();
    await expect(identity.locator('.resource-label')
      .filter({ hasText: 'agentstration.io/category' })).toHaveText('agentstration.io/category : knowledge-source');
    await expect(configuration).toContainText(`agentstration.io/knowledge-source=${knowledge}`);
    await this.page.goto(`${consoleUrl}/tools/sets?context=${encodeURIComponent(scope)}`);
    await expect(this.page.getByTestId(TestIds.resourceAdministration.toolSets)).toBeVisible();
    await this.page.getByTestId(TestIds.governedKnowledge.toolSetRow).filter({ hasText: exposure.toolSet.name }).locator('.resource-name-link').click();
    await expect(this.publishedTools).toBeVisible();
    await selectResourceSection(this.page, 'versions');
  }

  public async assignSubset(consoleUrl: string, knowledge: string, scope: string, text: ExpectedText['governedKnowledge']): Promise<AgentPinEvidence> {
    const response = await this.page.request.get(`${consoleUrl}/api/projections/${knowledge}/tool-exposure?scopeRef=${encodeURIComponent(scope)}`);
    await status(response, 200);
    const exposure = await response.json() as Exposure;
    // The materialized search member is chosen by its invariant capability route.
    const search = exposure.operations.find(item => item.route.endsWith('.search_regex'));
    expect(search).toBeDefined();
    const selected = search!.tool.name;
    const excluded = exposure.operations.filter(item => item.tool.name !== selected).map(item => item.tool.name);
    const agentName = `knowledge-reader-${Date.now().toString(36)}`;
    // Keep the shared execution-scope profile's usage graph unchanged for other journeys.
    const template = await this.page.request.get(`${consoleUrl}/api/modelprofiles/execution-scope-reasoning?scopeRef=${encodeURIComponent('/instance')}`);
    await status(template, 200);
    const model = await template.json() as { definition: Record<string, unknown> };
    const profileName = `${agentName}-model`;
    const profile = await this.page.request.post(`${consoleUrl}/api/modelprofiles`, {
      data: { name: profileName, namespace: 'default', scopeRef: scope,
        properties: { ...model.definition, displayName: profileName } },
    });
    await status(profile, 201);
    const editor = new AgentEditorPage(this.page);
    await editor.openNew(consoleUrl);
    await editor.fillIdentity({ name: agentName, displayName: agentName, description: 'Offline governed Knowledge reader' });
    await editor.configureBehavior({ instructions: 'Use only the granted Knowledge search tool.',
      modelProfile: `${scope}|default|${profileName}`, runtimeProfile: '/instance|default|maf-builtin' });
    await editor.openToolSets();
    const card = this.toolSetCard(exposure.toolSet.name, exposure.toolSetVersion);
    await expect(card).toHaveCount(1);
    await card.getByRole('switch').check();
    await expect(card).toContainText(text.pinnedHelp);
    for (const member of excluded) await card.getByRole('checkbox', { name: member, exact: false }).uncheck();
    await expect(card.getByRole('checkbox', { name: selected, exact: false })).toBeChecked();
    await editor.createAndDeploy(agentName);
    await editor.openOverview();
    const pinned = this.pinnedAssignment;
    await expect(pinned).toContainText(text.activeHelp);
    await expect(pinned).toContainText(exposure.toolSet.name);
    await expect(pinned).toContainText('1.0.0');
    expect(this.publishedHash).toBeTruthy();
    await expect(pinned).toContainText(this.publishedHash!);
    await expect(pinned).toContainText(selected);
    for (const member of excluded) await expect(pinned).not.toContainText(member);
    const evidence = await pinned.textContent();
    expect(evidence).toBeTruthy();
    await this.page.reload();
    await expect(pinned).toHaveText(evidence!);
    const revisionName = await pinned.locator('code').first().innerText();
    const revisionUrl = `${consoleUrl}/api/agents/${agentName}/revisions/${revisionName}?scopeRef=${encodeURIComponent(scope)}`;
    const responseRevision = await this.page.request.get(revisionUrl);
    await status(responseRevision, 200);
    const revision = await responseRevision.json() as { definition: { effectiveToolNames: string[] } };
    expect(revision.definition.effectiveToolNames).toEqual([selected]);
    await editor.openToolSets();
    await editor.showIndividualTools();
    await this.expectInheritedTool(selected);
    return { toolSetName: exposure.toolSet.name, excluded, revisionUrl, revision, agentUrl: this.page.url(), selected, definitionName: search!.proposal.definitionName };
  }

  public async broadenDraft(evidence: AgentPinEvidence, text: ExpectedText['governedKnowledge']): Promise<void> {
    const editor = new AgentEditorPage(this.page);
    await editor.openToolSets();
    const card = this.toolSetCard(evidence.toolSetName, '1.0.0');
    for (const member of evidence.excluded) await card.getByRole('checkbox', { name: member, exact: false }).check();
    await editor.saveDraft();
    await expect(this.page.getByRole('status').filter({ hasText: text.draftSaved })).toBeVisible();
    await this.page.reload();
    await editor.openToolSets();
    for (const member of evidence.excluded) await expect(card.getByRole('checkbox', { name: member, exact: false })).toBeChecked();
    const revision = await this.page.request.get(evidence.revisionUrl);
    await status(revision, 200);
    expect(await revision.json()).toEqual(evidence.revision);
  }

  public async exerciseVersionGovernance(consoleUrl: string, knowledge: string, scope: string,
    evidence: AgentPinEvidence, text: ExpectedText['governedKnowledge']): Promise<void> {
    const path = `/api/toolsets/${evidence.toolSetName}`;
    const originalVersion = await (await this.get(consoleUrl, `${path}/versions/1.0.0`, scope)).json() as unknown;
    const current = await this.get(consoleUrl, path, scope);
    const toolSet = await current.json() as { definition: { members: unknown[] } & Record<string, unknown> };
    const definition = await (await this.get(consoleUrl, `/api/tooldefinitions/${evidence.definitionName}`, scope)).json() as { definition: Record<string, unknown> };
    const additionalName = `${knowledge}.additional-search`;
    await this.post(consoleUrl, '/api/tooldefinitions', scope, {
      name: additionalName, namespace: 'default', properties: { ...definition.definition, displayName: additionalName, publish: true },
    }, 201);
    const additionalTool = `agentstration.${additionalName}.v${String(definition.definition.version)}`;
    const updated = await this.page.request.put(this.url(consoleUrl, path, scope), {
      headers: { 'X-Agentstration-Context': scope, 'If-Match': current.headers()['etag']! },
      data: { properties: { ...toolSet.definition, version: '2.0.0', publish: true,
        members: [...toolSet.definition.members, { tool: { name: additionalTool, namespace: 'default', scopeRef: scope },
          capability: 'knowledge.search_regex', route: 'additional-search' }] } },
    });
    await status(updated, 200);
    const latest = await (await this.get(consoleUrl, `${path}/versions/2.0.0`, scope)).json() as { members: { toolName: string }[] };
    expect(latest.members.map(member => member.toolName)).toContain(additionalTool);
    expect(latest.members).toHaveLength(toolSet.definition.members.length + 1);
    expect(await (await this.get(consoleUrl, `${path}/versions/1.0.0`, scope)).json()).toEqual(originalVersion);

    await this.openToolSet(consoleUrl, evidence.toolSetName, scope);
    const versions = this.page.getByTestId(TestIds.governedKnowledge.toolSetVersion);
    await expect(versions).toHaveCount(2);
    await expect(versions.filter({ has: this.page.getByRole('heading', { level: 3, name: /\b2\.0\.0$/ }) })).toContainText(additionalTool);
    await expect(versions.filter({ has: this.page.getByRole('heading', { level: 3, name: /\b1\.0\.0$/ }) })).not.toContainText(additionalTool);
    const beforeDelete = await (await this.get(consoleUrl, path, scope)).json() as unknown;
    await this.publishedTools.getByRole('button', { name: text.deleteToolSet, exact: true }).click();
    await this.page.getByRole('alertdialog').getByRole('button', { name: text.confirmToolSetDelete, exact: true }).click();
    await expect(this.page.getByRole('alert')).toContainText(evidence.toolSetName);
    await expect(this.page.getByRole('alertdialog')).toHaveCount(0);
    expect(await (await this.get(consoleUrl, path, scope)).json()).toEqual(beforeDelete);
    const blocked = await this.page.request.delete(this.url(consoleUrl, path, scope), {
      headers: { 'X-Agentstration-Context': scope, 'If-Match': updated.headers()['etag']! },
    });
    await status(blocked, 422);
    expect((await blocked.json() as { type: string }).type).toContain('tool_set_in_use_by_agent');

    await this.page.goto(evidence.agentUrl);
    const editor = new AgentEditorPage(this.page);
    await editor.openOverview();
    await expect(this.pinnedAssignment).toContainText('1.0.0');
    await expect(this.pinnedAssignment).toContainText(this.publishedHash!);
    await expect(this.pinnedAssignment).toContainText(evidence.selected);
    await expect(this.pinnedAssignment).not.toContainText(additionalTool);
    expect(await (await this.get(consoleUrl, new URL(evidence.revisionUrl).pathname, scope)).json()).toEqual(evidence.revision);
    await editor.openToolSets();
    const laterCard = this.toolSetCard(evidence.toolSetName, '2.0.0');
    await expect(laterCard.getByRole('switch')).not.toBeChecked();
    await editor.showIndividualTools();
    await this.expectInheritedTool(evidence.selected);
  }

  public async exerciseExposureFailures(consoleUrl: string, knowledge: string, scope: string,
    text: ExpectedText['governedKnowledge'], locale: SupportedTestLocale): Promise<void> {
    const source = await (await this.get(consoleUrl, `/api/projections/${knowledge}`, scope)).json() as { definition: Record<string, unknown> };
    const createSource = async (name: string, enabled: boolean) => this.post(consoleUrl, '/api/projections', scope, {
      name, namespace: 'default', scopeRef: scope, definition: { ...source.definition, displayName: name, enabled },
    }, 201);
    const unavailable = `${knowledge}-not-ready`;
    await createSource(unavailable, false);
    await this.openTools(consoleUrl, unavailable, scope);
    const exposure = this.page.getByTestId(TestIds.governedKnowledge.exposure);
    await expect(exposure.getByRole('button', { name: text.publishExposure, exact: true })).toBeDisabled();
    const disabled = exposure.getByTestId('knowledge-proposal-issue').filter({ hasText: 'knowledge_projection_source_disabled' });
    await expect(disabled).toBeVisible();
    await expect(disabled).toContainText(text.projectionDisabled);
    await expect(disabled.locator('code')).toHaveText('knowledge_projection_source_disabled');
    const rejected = await this.post(consoleUrl, `/api/projections/${unavailable}/tool-exposure`, scope, { version: '1.0.0' }, 422);
    expect((await rejected.json() as { type: string }).type).toContain('knowledge_source_not_ready');

    const conflict = `${knowledge}-conflict`;
    await createSource(conflict, true);
    const current = await (await this.get(consoleUrl, `/api/toolsets/${knowledge}.access`, scope)).json() as { definition: Record<string, unknown> };
    // A foreign unpublished ToolSet deliberately owns this otherwise-ready source's name.
    await this.post(consoleUrl, '/api/toolsets', scope, {
      name: `${conflict}.access`, namespace: 'default', properties: { ...current.definition, displayName: conflict, version: '1.0.0', publish: false },
    }, 201);
    const foreign = await (await this.get(consoleUrl, `/api/toolsets/${conflict}.access`, scope)).json() as unknown;
    await this.openTools(consoleUrl, conflict, scope);
    await expect(exposure.getByRole('button', { name: text.publishExposure, exact: true })).toBeDisabled();
    await expect(exposure.locator('.inline-warning').filter({ hasText: 'knowledge_source_tool_set_conflict' })).toBeVisible();
    const conflicting = await this.post(consoleUrl, `/api/projections/${conflict}/tool-exposure`, scope, { version: '1.0.0' }, 422);
    expect((await conflicting.json() as { type: string }).type).toContain('knowledge_source_tool_set_conflict');
    expect(await (await this.get(consoleUrl, `/api/toolsets/${conflict}.access`, scope)).json()).toEqual(foreign);

    const restricted = `${knowledge}-restricted`;
    await createSource(restricted, true);
    const userName = `toolset-viewer-${Date.now().toString(36)}`;
    const password = 'ToolSet-Viewer-640!'; // Public, disposable local browser fixture.
    await this.post(consoleUrl, '/api/identity/accounts', scope, {
      userName, password, displayName: 'ToolSet browser viewer', email: null, workspaceId: scope.split('/')[2], role: 'Viewer',
    }, 201);
    const browser = this.page.context().browser();
    if (!browser) throw new Error('A browser is required for the ToolSet authorization fixture.');
    const readerContext = await browser.newContext({ viewport: this.page.viewportSize() ?? { width: 1440, height: 1000 }, locale, colorScheme: 'dark' });
    try {
      const reader = await readerContext.newPage();
      await new LoginPage(reader).signIn(consoleUrl, userName, password);
      await new ConsoleAdministrationPage(reader).restoreLanguage(consoleUrl, locale);
      await reader.goto(this.toolsUrl(consoleUrl, restricted, scope));
      await selectResourceSection(reader, 'tools');
      await reader.getByTestId(TestIds.governedKnowledge.exposure).getByRole('button', { name: text.publishExposure, exact: true }).click();
      await reader.getByTestId(TestIds.governedKnowledge.publicationDialog).getByTestId(TestIds.governedKnowledge.confirmPublication).click();
      const denied = reader.getByRole('alert');
      await expect(denied.getByRole('heading', { name: text.accessDenied, exact: true })).toBeVisible();
      await expect(denied).toContainText(text.resourceForbidden);
      await expect(reader.getByTestId(TestIds.governedKnowledge.exposure)).toHaveCount(0);
      await expect(reader.locator('.resource-details-navigation')).toHaveCount(0);
      await status(await reader.request.post(this.url(consoleUrl, `/api/projections/${restricted}/tool-exposure`, scope), {
        data: { version: '1.0.0' },
      }), 403);
      await reader.goto(this.toolSetUrl(consoleUrl, `${knowledge}.access`, scope));
      await reader.getByTestId(TestIds.governedKnowledge.toolSetDetails).getByRole('button', { name: text.deleteToolSet, exact: true }).click();
      await reader.getByRole('alertdialog').getByRole('button', { name: text.confirmToolSetDelete, exact: true }).click();
      await expect(reader.getByRole('alert')).toContainText(/403|Forbidden/i);
      await status(await reader.request.delete(this.url(consoleUrl, `/api/toolsets/${knowledge}.access`, scope)), 403);
      await expect(reader.locator('#blazor-error-ui')).not.toBeVisible();
    } finally { await readerContext.close(); }
    expect(await (await this.get(consoleUrl, `/api/toolsets/${knowledge}.access`, scope)).json()).toEqual(current);
    const noExposure = await this.page.request.get(this.url(consoleUrl, `/api/projections/${restricted}/tool-exposure`, scope));
    await status(noExposure, 422);
    expect((await noExposure.json() as { type: string }).type).toContain('knowledge_source_tool_exposure_not_found');
    await this.openToolSet(consoleUrl, `${knowledge}.access`, scope);
  }

  private url(consoleUrl: string, path: string, scope: string): string {
    const url = new URL(path, consoleUrl);
    url.search = new URLSearchParams({ namespace: 'default', resourceNamespace: 'default', scopeRef: scope }).toString();
    return url.toString();
  }
  private toolsUrl(consoleUrl: string, knowledge: string, scope: string): string {
    const url = new URL(`/data-projections/${knowledge}`, consoleUrl);
    url.search = new URLSearchParams({ namespace: 'default', context: scope, scopeRef: scope }).toString();
    url.hash = 'tools';
    return url.toString();
  }
  private toolSetUrl(consoleUrl: string, name: string, scope: string): string {
    return `${consoleUrl}/tools/sets/${name}?context=${encodeURIComponent(scope)}&scopeRef=${encodeURIComponent(scope)}&namespace=default#versions`;
  }
  private async openToolSet(consoleUrl: string, name: string, scope: string): Promise<void> {
    await this.page.goto(this.toolSetUrl(consoleUrl, name, scope));
    await expect(this.publishedTools).toBeVisible();
    await selectResourceSection(this.page, 'versions');
  }
  private async expectInheritedTool(name: string): Promise<void> {
    const catalog = this.page.getByTestId(TestIds.agentEditor.toolConfiguration);
    const granted = catalog.locator('.agent-tool-option').filter({ hasText: name }).getByRole('checkbox').first();
    await expect(granted).toBeChecked();
    await expect(granted).toBeDisabled();
    await expect(catalog.locator('input[type="checkbox"]:checked:enabled')).toHaveCount(0);
  }

  private async openTools(consoleUrl: string, knowledge: string, scope: string): Promise<void> {
    await this.page.goto(this.toolsUrl(consoleUrl, knowledge, scope));
    await selectResourceSection(this.page, 'tools');
    await expect(this.page.getByTestId(TestIds.governedKnowledge.exposure)).toBeVisible();
  }
  private async get(consoleUrl: string, path: string, scope: string): Promise<APIResponse> {
    const response = await this.page.request.get(this.url(consoleUrl, path, scope), { headers: { 'X-Agentstration-Context': scope } });
    await status(response, 200);
    return response;
  }
  private async post(consoleUrl: string, path: string, scope: string, data: object, expected: number): Promise<APIResponse> {
    const response = await this.page.request.post(this.url(consoleUrl, path, scope), { headers: { 'X-Agentstration-Context': scope }, data });
    await status(response, expected);
    return response;
  }

}

async function status(response: APIResponse, expected: number): Promise<void> {
  expect(response.status(), await response.text()).toBe(expected);
}
