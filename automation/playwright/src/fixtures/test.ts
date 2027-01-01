import { test as base } from '@playwright/test';
import { resolveExternalProductAddresses } from './external-product.js';
import { startProductHosts, type ProductHosts } from './product-hosts.js';
import { isActionableAssetResponse, isActionableConsoleError, isActionableFirstPartyFailure } from '../health/page-health.js';

interface AgentstrationWorkerFixtures {
  product: ProductHosts;
  sourcePolicyFixture: boolean;
  acquisitionFailureFixture: boolean;
  governedInventoryFixture: boolean;
  organizationStructureFixture: boolean;
  collectionCampaign: boolean;
  collectionLayoutFixture: boolean;
  authenticationMode: 'Development' | 'Local';
  initialBootstrapEnabled: boolean;
  formPendingFixture: boolean;
  bootstrapProvenanceFixture: boolean;
  aiProvider: 'Deterministic' | 'Managed';
  ollamaEndpoint: string | undefined;
}

interface AgentstrationTestFixtures {
  pageHealth: void;
}

export const test = base.extend<AgentstrationTestFixtures, AgentstrationWorkerFixtures>({
  authenticationMode: ['Development', { option: true, scope: 'worker' }],
  initialBootstrapEnabled: [true, { option: true, scope: 'worker' }],
  formPendingFixture: [false, { option: true, scope: 'worker' }],
  bootstrapProvenanceFixture: [false, { option: true, scope: 'worker' }],
  aiProvider: ['Deterministic', { option: true, scope: 'worker' }],
  ollamaEndpoint: [undefined, { option: true, scope: 'worker' }],
  sourcePolicyFixture: [false, { option: true, scope: 'worker' }],
  acquisitionFailureFixture: [false, { option: true, scope: 'worker' }],
  governedInventoryFixture: [false, { option: true, scope: 'worker' }],
  organizationStructureFixture: [false, { option: true, scope: 'worker' }],
  // The worker-scoped key gives the expanded campaign its own managed product data.
  collectionLayoutFixture: [false, { option: true, scope: 'worker' }],
  collectionCampaign: [false, { option: true, scope: 'worker' }],
  product: [async ({ collectionLayoutFixture, authenticationMode, aiProvider, acquisitionFailureFixture, governedInventoryFixture, organizationStructureFixture, sourcePolicyFixture, initialBootstrapEnabled, formPendingFixture, bootstrapProvenanceFixture, ollamaEndpoint }, use) => {
    const external = resolveExternalProductAddresses(process.env);
    if (external) {
      if (ollamaEndpoint) throw new Error('The MockServer scenario requires managed local product hosts.');
      await use({ ...external, stop: async () => {} });
      return;
    }

    const product = await startProductHosts(authenticationMode, aiProvider, acquisitionFailureFixture, governedInventoryFixture, organizationStructureFixture, sourcePolicyFixture, initialBootstrapEnabled, formPendingFixture, bootstrapProvenanceFixture, collectionLayoutFixture, ollamaEndpoint);
    try {
      await use(product);
    } finally {
      await product.stop();
    }
  }, { scope: 'worker' }],
  pageHealth: [async ({ page, product }, use) => {
    const failures: string[] = [];
    const firstPartyOrigins = new Set([new URL(product.consoleUrl).origin, new URL(product.workplaceUrl).origin]);
    page.on('pageerror', error => failures.push(`Unhandled page error: ${error.message}`));
    page.on('console', message => {
      if (isActionableConsoleError(message.type(), message.text())) {
        failures.push(`Browser console error: ${message.text()}`);
      }
    });
    page.on('requestfailed', request => {
      const reason = request.failure()?.errorText ?? 'unknown failure';
      if (!isActionableFirstPartyFailure(request.url(), firstPartyOrigins, reason)) return;
      failures.push(`First-party request failed: ${request.method()} ${request.url()} (${reason})`);
    });
    page.on('response', response => {
      const resourceType = response.request().resourceType();
      if (isActionableAssetResponse(response.url(), firstPartyOrigins, resourceType, response.status())) {
        failures.push(`First-party ${resourceType} failed: HTTP ${response.status()} ${response.url()}`);
      }
    });
    await use();
    if (!page.isClosed()) {
      const fatalState = page.locator('#blazor-error-ui, [data-testid="fatal-ui-state"]').filter({ visible: true });
      if (await fatalState.count() > 0) failures.push('A fatal application error state is visible.');
    }
    if (failures.length > 0) throw new Error(`Page health guard detected actionable failures:\n${failures.join('\n')}`);
  }, { auto: true }],
});

export { expect } from '@playwright/test';
