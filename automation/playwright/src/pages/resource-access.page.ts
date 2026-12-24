import { expect, type Locator, type Page } from '@playwright/test';
import { TestIds } from '../contracts/test-ids.js';
import { selectResourceSection } from './resource-sections.js';
import { revealCollectionAction } from './collection-actions.js';

export interface ResourceAccessIdentity {
  uid: string;
  generation: string;
  version: string;
  originVersion: string;
}

export class ResourceAccessPage {
  public constructor(private readonly page: Page) {}

  public get panel(): Locator { return this.page.getByTestId(TestIds.resourceAccess.panel); }

  public async authorizeNativeFlowAndToolSet(consoleUrl: string, workspaceScope: string): Promise<void> {
    const headers = { 'X-Agentstration-Context': '/instance' };
    for (const resource of [
      { api: '/api/flows/knowledge-retrieval-builtin', route: '/flows/knowledge-retrieval-builtin', members: false },
      { api: '/api/toolsets/staged-artifacts-builtin', route: '/tools/sets/staged-artifacts-builtin', members: true },
    ]) {
      const api = `${consoleUrl}${resource.api}?scopeRef=%2Finstance`;
      const before = await this.page.request.get(api, { headers });
      expect(before.status(), await before.text()).toBe(200);
      const definition = await before.json() as { uid: string; activeVersion?: string };
      await this.page.goto(`${consoleUrl}${resource.route}?scopeRef=%2Finstance&context=%2Finstance#access`);
      await selectResourceSection(this.page, 'access');
      await expect(this.panel).toHaveAttribute('data-resource-uid', definition.uid);
      expect((await this.identity()).version).toBe(resource.members ? '' : definition.activeVersion!);
      if (resource.members) await expect(this.page.getByTestId(TestIds.relatedResourceAccess.panel)).toHaveAttribute('aria-busy', 'false');
      const all = this.panel.getByTestId(TestIds.resourceAccess.allDescendants).getByRole('switch');
      await all.check();
      const policyUrl = `${consoleUrl}/api/resource-access-policies/${definition.uid}`;
      let memberCount = 0;
      if (resource.members) {
        const related = this.page.getByTestId(TestIds.relatedResourceAccess.panel);
        const response = await this.page.request.get(`${policyUrl}/related`, { headers });
        expect(response.status(), await response.text()).toBe(200);
        const snapshot = await response.json() as { resources: Array<{ name: string; displayName?: string }> };
        memberCount = snapshot.resources.length;
        expect(memberCount).toBeGreaterThan(0);
        const row = related.locator(`.related-access-row[data-scope-ref="${workspaceScope}"]`);
        await expect(row).toContainText(`${memberCount}/${memberCount}`);
        await row.getByTestId(TestIds.relatedResourceAccess.expand).click();
        await related.getByTestId(TestIds.relatedFeatures.toolSetToggle).click();
        for (const member of snapshot.resources) await expect(related).toContainText(member.displayName ?? member.name);
      }
      await this.page.getByTestId(TestIds.resourceAccess.save).click();
      await expect(this.page.getByTestId(resource.members ? TestIds.relatedResourceAccess.saved : TestIds.resourceAccess.saved)).toBeVisible();
      await expect(this.page.getByTestId(TestIds.resourceAccess.save)).toHaveCount(0);
      const saved = await this.page.request.get(policyUrl, { headers });
      expect(saved.status(), await saved.text()).toBe(200);
      expect((await saved.json()).allDescendantActions).toEqual(['discover', 'use']);
      if (resource.members) {
        const evaluated = await this.page.request.get(`${policyUrl}/related/evaluate?consumerScopeRef=${encodeURIComponent(workspaceScope)}`, { headers });
        expect(evaluated.status(), await evaluated.text()).toBe(200);
        expect((await evaluated.json()).usable).toBe(memberCount);
      }
      const after = await this.page.request.get(api, { headers });
      expect(after.headers().etag).toBe(before.headers().etag);
      expect(await after.json()).toEqual(definition);
      await this.page.reload();
      await expect(all).toBeChecked();
    }
  }

  public async openVaultAccess(): Promise<void> {
    await selectResourceSection(this.page, 'access');
    await this.panel.waitFor({ state: 'visible' });
    await this.revealTargetedAccess();
  }

  public async openSecretAccess(): Promise<void> {
    await selectResourceSection(this.page, 'access');
    await this.panel.waitFor({ state: 'visible' });
    await this.revealTargetedAccess();
  }

  public async ensureManagedUtilitiesTool(consoleUrl: string): Promise<string> {
    const instanceHeaders = { 'X-Agentstration-Context': '/instance' };
    let requestId = '';
    let pairingUri = '';
    let registrationName = '';
    let available = false;
    await expect(async () => {
      const response = await this.page.request.get(`${consoleUrl}/api/aep/enrollments`, { headers: instanceHeaders });
      const body = await response.text();
      expect(response.status(), body).toBe(200);
      const enrollments = JSON.parse(body) as Array<{
        definition?: { instanceId?: string; extensionId?: string; state?: string; pairingUri?: string; registrationName?: string };
      }>;
      const enrollment = enrollments.find(value => value.definition?.extensionId === 'Agentstration.Extensions.Utilities');
      expect(enrollment, 'Utilities AEP enrollment announcement').toBeDefined();
      requestId = enrollment?.definition?.instanceId ?? '';
      pairingUri = enrollment?.definition?.pairingUri ?? '';
      registrationName = enrollment?.definition?.registrationName ?? '';
      available = enrollment?.definition?.state?.toLowerCase() === 'available';
      expect(requestId).not.toBe('');
      expect(pairingUri).not.toBe('');
    }).toPass({ timeout: 30_000 });

    if (!available) {
      const assigned = await this.page.request.post(`${consoleUrl}/api/aep/enrollments/${requestId}/assign`, {
        headers: instanceHeaders,
        data: { scopeRef: '/instance' },
      });
      expect(assigned.status(), await assigned.text()).toBe(204);

      const rotated = await this.page.request.post(
        `${consoleUrl}/api/aep/enrollments/${requestId}/rotate`,
        { headers: instanceHeaders },
      );
      const rotationBody = await rotated.text();
      expect(rotated.status(), rotationBody).toBe(200);
      const rotation = JSON.parse(rotationBody) as { code?: string };
      expect(rotation.code).toBeTruthy();

      const paired = await this.page.request.post(pairingUri, { form: { code: rotation.code! } });
      expect(paired.status(), await paired.text()).toBe(200);

      await expect(async () => {
        const response = await this.page.request.get(`${consoleUrl}/api/aep/enrollments`, { headers: instanceHeaders });
        const body = await response.text();
        expect(response.status(), body).toBe(200);
        const enrollments = JSON.parse(body) as Array<{
          definition?: { instanceId?: string; state?: string; registrationName?: string };
        }>;
        const enrollment = enrollments.find(value => value.definition?.instanceId === requestId);
        expect(enrollment?.definition?.state?.toLowerCase()).toBe('available');
        registrationName = enrollment?.definition?.registrationName ?? '';
        expect(registrationName).not.toBe('');
      }).toPass({ timeout: 30_000 });
    }

    const toolName = `${registrationName}.hash.compute`;
    await expect(async () => {
      const response = await this.page.request.get(
        `${consoleUrl}/api/tools/${encodeURIComponent(toolName)}?scopeRef=${encodeURIComponent('/instance')}`,
        { headers: { 'X-Agentstration-Context': '/instance' } },
      );
      expect(response.status(), await response.text()).toBe(200);
    }).toPass({ timeout: 30_000 });
    return toolName;
  }

  public async openManagedTool(consoleUrl: string, name: string, scopeRef = '/instance'): Promise<ResourceAccessIdentity> {
    const route = new URL(`/tools/${encodeURIComponent(name)}`, consoleUrl);
    route.searchParams.set('scopeRef', scopeRef);
    route.searchParams.set('context', scopeRef);
    await expect(async () => {
      const response = await this.page.goto(route.toString(), { waitUntil: 'domcontentloaded' });
      expect(response?.status(), `Managed Tool route '${route.toString()}'`).toBe(200);
      await this.page.getByTestId(TestIds.resourceAdministration.toolDetails).waitFor({ state: 'visible' });
    }).toPass({ timeout: 30_000 });
    await expect(this.page.getByTestId(TestIds.toolExecution.enabledToggle)).toBeEnabled();
    await expect(this.page.locator('.resource-readonly-notice')).toBeVisible();
    await selectResourceSection(this.page, 'access');
    await this.panel.waitFor({ state: 'visible' });
    await this.revealTargetedAccess();
    await expect(this.panel).toHaveAttribute('data-resource-managed', 'true');
    await expect(this.panel).toHaveAttribute('data-resource-origin', 'Extension');
    return this.identity();
  }

  private async revealTargetedAccess(): Promise<void> {
    const toggle = this.panel.getByTestId(TestIds.resourceAccess.targetedToggle);
    await toggle.waitFor({ state: 'visible' });
    if (await toggle.getAttribute('aria-expanded') === 'false') await toggle.click();
    await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  }

  public async addGrant(scopeRef: string): Promise<void> {
    await this.openAddition();
    await this.page.getByTestId(TestIds.resourceAccess.target).selectOption(scopeRef);
    await this.save();
    await this.grant(scopeRef).waitFor({ state: 'visible' });
    await this.expectPersistedGrant(scopeRef, true);
  }

  public async removeGrant(scopeRef: string): Promise<void> {
    await this.revealTargetedAccess();
    const grant = this.grant(scopeRef);
    const remove = grant.getByTestId(TestIds.resourceAccess.remove);
    await revealCollectionAction(remove);
    await remove.click();
    await grant.waitFor({ state: 'detached' });
    await this.save();
    await this.expectPersistedGrant(scopeRef, false);
  }

  private async expectPersistedGrant(scopeRef: string, expected: boolean): Promise<void> {
    const identity = await this.identity();
    const policyUrl = new URL(`/api/resource-access-policies/${identity.uid}`, this.page.url()).toString();
    const context = new URL(this.page.url()).searchParams.get('context');
    await expect(async () => {
      const response = await this.page.request.get(
        policyUrl,
        context ? { headers: { 'X-Agentstration-Context': context } } : undefined,
      );
      const body = await response.text();
      expect(response.status(), body).toBe(200);
      const policy = JSON.parse(body) as { grants?: Array<{ targetScopeRef?: string }> };
      const containsGrant = (policy.grants ?? []).some(grant => grant.targetScopeRef === scopeRef);
      expect(containsGrant).toBe(expected);
    }).toPass();
  }

  public grant(scopeRef: string): Locator {
    return this.page.locator(`[data-testid="${TestIds.resourceAccess.grant}"][data-scope-ref="${scopeRef}"]`);
  }

  public async rejectInjectedTarget(scopeRef: string, expectedMessage: string): Promise<void> {
    await this.openAddition();
    const target = this.page.getByTestId(TestIds.resourceAccess.target);
    await target.evaluate((element, value) => {
      const option = document.createElement('option');
      option.value = value;
      option.textContent = value;
      element.append(option);
    }, scopeRef);
    await target.selectOption(scopeRef);
    await this.page.getByTestId(TestIds.resourceAccess.add).click();
    await expect(this.page.getByTestId(TestIds.resourceAccess.invalidTarget)).toHaveText(expectedMessage);
    await expect(this.grant(scopeRef)).toHaveCount(0);
  }

  public async identity(): Promise<ResourceAccessIdentity> {
    await expect(this.panel).toHaveAttribute('data-resource-uid', /.+/);
    const attributes = await Promise.all([
      this.panel.getAttribute('data-resource-uid'),
      this.panel.getAttribute('data-resource-generation'),
      this.panel.getAttribute('data-resource-version'),
      this.panel.getAttribute('data-resource-origin-version'),
    ]);
    return {
      uid: attributes[0] ?? '', generation: attributes[1] ?? '',
      version: attributes[2] ?? '', originVersion: attributes[3] ?? '',
    };
  }

  public async assertIdentity(expected: ResourceAccessIdentity): Promise<void> {
    expect(await this.identity()).toEqual(expected);
  }

  private async openAddition(): Promise<void> {
    await this.revealTargetedAccess();
    const toggle = this.page.getByTestId(TestIds.resourceAccess.openAdd);
    if (await toggle.getAttribute('aria-expanded') !== 'true') await toggle.click();
    await this.page.getByTestId(TestIds.resourceAccess.target).waitFor({ state: 'visible' });
  }

  private async save(): Promise<void> {
    await this.page.getByTestId(TestIds.resourceAccess.save).click();
    await expect(this.page.getByTestId(TestIds.resourceAccess.saved)).toBeVisible();
  }
}
