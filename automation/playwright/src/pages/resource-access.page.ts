import { randomUUID } from 'node:crypto';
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

  public async openVaultAccess(): Promise<void> {
    await selectResourceSection(this.page, 'access');
    await this.panel.waitFor({ state: 'visible' });
  }

  public async openSecretAccess(): Promise<void> {
    await selectResourceSection(this.page, 'access');
    await this.panel.waitFor({ state: 'visible' });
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
      const assigned = await this.page.request.post(`${consoleUrl}/api/aep/enrollments/${requestId}/assign-enrollment-only`, {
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

    const contributionId = 'hash.compute';
    const toolName = `${registrationName}.${contributionId}`;
    const scopeQuery = `scopeRef=${encodeURIComponent('/instance')}`;
    const toolUrl = `${consoleUrl}/api/tools/${encodeURIComponent(toolName)}?${scopeQuery}`;
    const existing = await this.page.request.get(toolUrl, { headers: instanceHeaders });
    if (existing.ok()) return toolName;
    expect(existing.status(), await existing.text()).toBe(404);

    const enrollment = await this.page.request.get(
      `${consoleUrl}/api/aep/enrollments/${requestId}/summary?${scopeQuery}`,
      { headers: instanceHeaders },
    );
    expect(enrollment.status(), await enrollment.text()).toBe(200);
    const enrollmentResource = await enrollment.json() as {
      uid: string;
      generation: number;
      definition: { extensionId: string; extensionVersion: string };
    };
    const registration = await this.page.request.get(
      `${consoleUrl}/api/extensionregistrations/${encodeURIComponent(registrationName)}?${scopeQuery}`,
      { headers: instanceHeaders },
    );
    expect(registration.status(), await registration.text()).toBe(200);
    const registrationResource = await registration.json() as { uid: string; generation: number };
    const enrollmentETag = enrollment.headers()['etag'];
    const registrationETag = registration.headers()['etag'];
    expect(enrollmentETag).toBeTruthy();
    expect(registrationETag).toBeTruthy();

    const selection = {
      profiles: [],
      declarativePlanOptions: {
        mode: 'explicit',
        maximumEffects: 2,
        materializeAepTool: {
          installation: {
            extensionId: enrollmentResource.definition.extensionId,
            extensionVersion: enrollmentResource.definition.extensionVersion,
            instanceId: requestId,
            registration: { uid: registrationResource.uid, generation: registrationResource.generation, eTag: registrationETag },
            enrollment: { uid: enrollmentResource.uid, generation: enrollmentResource.generation, eTag: enrollmentETag },
          },
          contributionId,
          enableOnCreate: true,
        },
      },
    };
    const preview = await this.page.request.post(`${consoleUrl}/api/bootstrap/profiles/preview`, {
      headers: instanceHeaders,
      data: selection,
    });
    const previewBody = await preview.text();
    expect(preview.status(), previewBody).toBe(200);
    const plan = JSON.parse(previewBody) as { canApply: boolean; digest: string };
    expect(plan.canApply, previewBody).toBe(true);

    const apply = await this.page.request.post(`${consoleUrl}/api/bootstrap/applications`, {
      headers: instanceHeaders,
      data: { ...selection, expectedDigest: plan.digest, requestId: randomUUID() },
    });
    expect(apply.status(), await apply.text()).toBe(202);
    const application = await apply.json() as { metadata: { name: string } };
    await expect(async () => {
      const response = await this.page.request.get(
        `${consoleUrl}/api/bootstrap/applications/${encodeURIComponent(application.metadata.name)}`,
        { headers: instanceHeaders },
      );
      const body = await response.text();
      expect(response.status(), body).toBe(200);
      const current = JSON.parse(body) as { definition: { status: string } };
      expect(current.definition.status, body).toBe('succeeded');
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
    await expect(this.panel).toHaveAttribute('data-resource-managed', 'true');
    await expect(this.panel).toHaveAttribute('data-resource-origin', 'Extension');
    return this.identity();
  }

  public async addGrant(scopeRef: string): Promise<void> {
    await this.openAddition();
    await this.page.getByTestId(TestIds.resourceAccess.target).selectOption(scopeRef);
    await this.save();
    await this.grant(scopeRef).waitFor({ state: 'visible' });
    await this.expectPersistedGrant(scopeRef, true);
  }

  public async removeGrant(scopeRef: string): Promise<void> {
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
    const toggle = this.page.getByTestId(TestIds.resourceAccess.openAdd);
    if (await toggle.getAttribute('aria-expanded') !== 'true') await toggle.click();
    await this.page.getByTestId(TestIds.resourceAccess.target).waitFor({ state: 'visible' });
  }

  private async save(): Promise<void> {
    await this.page.getByTestId(TestIds.resourceAccess.save).click();
    await expect(this.page.getByTestId(TestIds.resourceAccess.saved)).toBeVisible();
  }
}
