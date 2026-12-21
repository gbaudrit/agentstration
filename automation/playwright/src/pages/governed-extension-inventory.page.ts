import { selectResourceSection } from './resource-sections.js';
import { expect, type Locator, type Page } from '@playwright/test';
import { fillAndCommit } from './controls.js';
import { TestIds } from '../contracts/test-ids.js';
import { GovernedInventoryTextByLocale, type SupportedTestLocale } from '../locales/expected-text.js';

const namespace = 'qa-inventory';
const query = 'namespace=qa-inventory&scopeRef=%2Finstance&context=%2Finstance';

export class GovernedExtensionInventoryPage {
  public constructor(private readonly page: Page) {}
  public get inventory(): Locator { return this.page.getByTestId(TestIds.governedInventory.inventory); }
  public get managed(): Locator { return this.page.getByTestId(TestIds.governedInventory.managed); }
  public get contributions(): Locator { return this.page.getByTestId(TestIds.governedInventory.contributions); }

  private async openManagedIdentity(): Promise<void> {
    const identity = this.page.locator('.resource-details-main .resource-identity-summary');
    const disclosure = identity.locator('.panel-disclosure');
    if (await disclosure.getAttribute('aria-expanded') === 'false') await disclosure.click();
    await expect(this.managed).toBeVisible();
    const details = this.managed.locator('.extension-management-details');
    if (await details.getAttribute('open') === null) await details.locator('summary').click();
  }

  private async navigate(url: string): Promise<void> {
    const current = new URL(this.page.url());
    const target = new URL(url);
    if (current.origin === target.origin && current.pathname === target.pathname && current.search === target.search && target.hash) {
      await selectResourceSection(this.page, target.hash.slice(1));
    } else {
      const response = await this.page.goto(url, { waitUntil: 'domcontentloaded' });
      expect(response?.ok(), `Governed inventory route ${url}`).toBe(true);
    }
    // The details shell may add its default fragment before navigation settles.
    await expect(this.page).toHaveURL(actual => actual.origin === target.origin
      && actual.pathname === target.pathname && actual.search === target.search
      && (actual.hash === target.hash || !target.hash && actual.hash === '#overview'));
    await expect(this.page.locator('[aria-busy="true"]')).toHaveCount(0);
  }

  private assertScopedLink(href: string | null): void {
    expect(href).not.toBeNull();
    const url = new URL(href!, this.page.url());
    expect(url.searchParams.get('scopeRef')).toBe('/instance');
    expect(url.searchParams.get('context')).toBe('/instance');
    expect(url.searchParams.get('namespace') === namespace || url.pathname.includes(`/namespaces/${namespace}/`)).toBe(true);
  }

  public async openFromCatalog(consoleUrl: string, registration = 'qa-managed'): Promise<void> {
    await this.navigate(`${consoleUrl}/extensions?context=%2Finstance`);
    await this.page.locator(`[data-testid="${TestIds.distribution.extensions}"][data-interactive="true"]`).waitFor();
    const link = this.page.locator(`a[href^='/extensions/${registration}?']`).first();
    this.assertScopedLink(await link.getAttribute('href'));
    await link.click();
    await this.page.getByTestId(TestIds.distribution.extensionDetails).waitFor();
    await expect(this.page).toHaveURL(url => url.pathname === `/extensions/${registration}` && url.searchParams.get('context') === '/instance');
  }

  public async inspectInventory(locale: SupportedTestLocale): Promise<void> {
    const text = GovernedInventoryTextByLocale[locale];
    await selectResourceSection(this.page, 'resources');
    const installation = this.inventory.getByTestId(TestIds.governedInventory.installation);
    await expect(installation).toContainText('qa-managed');
    await expect(installation).toContainText(text.installed);
    await expect(installation).toContainText('9.0.0');
    await expect(installation).toContainText('2.4.0');
    await expect(installation.locator('.extension-bundle-meta > span').filter({ hasText: text.bundleVersion })).toContainText('2.4.0');
    await expect(installation.locator('.extension-bundle-meta > span').filter({ hasText: text.extensionVersion })).toContainText('9.0.0');
    const grid = installation.getByTestId(TestIds.governedInventory.resources);
    await expect(grid.locator('tbody > tr, .collection-card')).toHaveCount(3);
    await expect(grid.locator('a')).toHaveCount(3);
    for (const [index, kind] of text.kinds.entries()) {
      const row = grid.locator('tbody > tr, .collection-card').nth(index);
      await expect(row.locator('.extension-bundle-kind')).toHaveText(kind);
      await expect(row.locator('.collection-qualified-name code')).toHaveText(`${namespace}/qa-managed`);
      await expect(row.locator('.resource-owner-icon button')).toHaveAccessibleName(text.scope);
      await expect(row.locator('.scope-letter')).toHaveText('I');
      await expect(row).toContainText('2.4.0');
      await expect(row.locator('.managed-resource-badge button')).toHaveAccessibleName(text.managedBadge);
    }
    for (const href of await grid.locator('a').evaluateAll(nodes => nodes.map(node => node.getAttribute('href')))) this.assertScopedLink(href);
    await expect(grid).toContainText(`${namespace}/qa-managed`);
    const bounds = await this.inventory.boundingBox();
    expect(bounds!.width).toBeLessThanOrEqual(this.page.viewportSize()!.width);
  }

  public async inspectTechnicalDetails(locale: SupportedTestLocale): Promise<void> {
    const text = GovernedInventoryTextByLocale[locale];
    const evidence = this.inventory.getByTestId(TestIds.governedInventory.evidence);
    await expect(evidence).not.toHaveAttribute('open', '');
    await evidence.getByText(text.technical, { exact: true }).click();
    await expect(evidence).toHaveAttribute('open', '');
    await expect(evidence).toContainText('example.governed-inventory');
    await expect(evidence.locator('code').filter({ hasText: /^aep-fe2894091928dc6833342faf$/ })).toHaveCount(1);
    await expect(evidence.locator('code').filter({ hasText: /^fixture\.ready$/ })).toHaveCount(1);
    await expect(evidence.locator('code').filter({ hasText: /^qa-managed\.ready$/ })).toHaveCount(1);
    await expect(evidence.locator('code').filter({ hasText: /^[a-f0-9]{64}$/ })).toHaveCount(1);
    const publications = evidence.getByTestId(TestIds.governedInventory.publications);
    await expect(evidence.getByRole('heading', { name: text.publications, exact: true })).toBeVisible();
    await expect(publications.locator('li')).toHaveCount(3);
    await expect(publications.locator('a')).toHaveCount(0);
    for (const row of await publications.locator('li').all()) {
      await expect(row).toContainText('2.4.0');
      await expect(row).toContainText(namespace);
    }
  }

  private async assertNoMutation(locale: SupportedTestLocale): Promise<void> {
    for (const name of GovernedInventoryTextByLocale[locale].mutations) {
      for (const button of await this.page.getByRole('button', { name, exact: true }).all()) await expect(button).toBeDisabled();
    }
    await expect(this.page.locator('a.flow-header-designer')).toHaveCount(0);
    await expect(this.page.getByRole('link', { name: GovernedInventoryTextByLocale[locale].yamlEditor, exact: true })).toHaveCount(0);
  }

  public async inspectManagedResources(consoleUrl: string, locale: SupportedTestLocale): Promise<void> {
    const hrefs = await this.inventory.getByTestId(TestIds.governedInventory.resources).locator('a').evaluateAll(nodes => nodes.map(node => node.getAttribute('href')!));
    for (const href of hrefs) {
      await this.navigate(new URL(href, consoleUrl).href);
      await this.openManagedIdentity();
      await expect(this.managed).toContainText(GovernedInventoryTextByLocale[locale].managed);
      await expect(this.managed).toContainText('9.0.0');
      await expect(this.managed).toContainText('2.4.0');
      const owner = this.managed.locator('.extension-management-summary > a');
      this.assertScopedLink(await owner.getAttribute('href'));
      await this.assertNoMutation(locale);
      if (href.includes('/flows/')) {
        for (const section of ['definition/configuration', 'deployments', 'yaml']) {
          await selectResourceSection(this.page, section);
          await this.assertNoMutation(locale);
        }
      }
      if (href.includes('/data-source-profiles/')) {
        await expect(this.page.locator('a[data-resource-section^="definition/"]')).toHaveCount(4);
        for (const section of ['definition/identity', 'definition/configuration', 'definition/contracts', 'definition/policies', 'revisions', 'yaml']) {
          await selectResourceSection(this.page, section);
          await this.assertNoMutation(locale);
        }
        await expect(this.page.getByTestId(TestIds.sourceLifecycle.profileYaml)).toHaveAttribute('readonly', '');
        await expect(this.page.locator('#profile-resource-form > fieldset')).toHaveAttribute('disabled', '');
      }
      await this.navigate(new URL(href, consoleUrl).href);
      await this.openManagedIdentity();
      await this.managed.locator('.extension-management-summary > a').click();
      await expect(this.page).toHaveURL(url => url.pathname === '/extensions/qa-managed' && url.searchParams.get('namespace') === namespace);
    }
    await this.navigate(`${consoleUrl}/data-source-profiles/qa-managed?${query}`);
    await this.openManagedIdentity();
    await expect(this.managed).toBeVisible();
    await this.navigate(`${consoleUrl}/data-source-profiles?context=%2Finstance`);
    const profileRow = this.page.locator('tbody tr, .collection-card').filter({ has: this.page.locator("a.resource-name-link[href^='/data-source-profiles/qa-managed?']") });
    await expect(profileRow).toContainText('Governed inventory fixture');
    await expect(profileRow).toContainText('9.0.0');
    await expect(profileRow).toContainText('2.4.0');
    this.assertScopedLink(await profileRow.locator("a[href^='/extensions/qa-managed?']").getAttribute('href'));
    await this.navigate(`${consoleUrl}/data-source-profiles/qa-managed?${query}`);
  }

  public async inspectContributionsAndTools(consoleUrl: string, locale: SupportedTestLocale): Promise<void> {
    const text = GovernedInventoryTextByLocale[locale];
    await this.navigate(`${consoleUrl}/extensions/qa-managed?${query}`);
    await selectResourceSection(this.page, 'contributions');
    for (const [id, label, hasLink] of [
      ['ready', text.available, true], ['disabled', text.unavailable, true],
      ['missing', text.missing, false], ['conflict', text.conflict, false],
    ] as const) {
      const card = this.contributions.locator(`[data-contribution-id='fixture.${id}']`);
      await expect(card).toContainText(label);
      await expect(card.locator('.extension-materialized-resources a.resource-name-link')).toHaveCount(hasLink ? 1 : 0);
      if (id === 'conflict') await expect(card.locator('a')).toHaveCount(0);
      if (id === 'missing') this.assertScopedLink(await card.locator("a[href^='/tools/providers/qa-managed?']").getAttribute('href'));
    }
    const ready = this.contributions.locator("[data-contribution-id='fixture.ready']");
    await ready.locator('.extension-materialized-resources a.resource-name-link').click();
    await expect(this.page.getByTestId(TestIds.toolExecution.enabledToggle)).toBeEnabled();
    const provider = this.page.locator("a[href^='/tools/providers/qa-managed?']");
    this.assertScopedLink(await provider.getAttribute('href'));
    await expect(this.page.locator('main')).toContainText('Governed inventory fixture');
    await provider.click();
    await expect(this.page.getByTestId(TestIds.resourceAdministration.toolProviderEditor)).toBeVisible();
    await selectResourceSection(this.page, 'definition/identity');
    await expect(this.page.locator('#tool-provider-resource-form > fieldset')).toHaveAttribute('disabled', '');
    await selectResourceSection(this.page, 'overview');
    const managingExtension = this.page.locator('.provider-ownership-banner .provider-ownership-link');
    this.assertScopedLink(await managingExtension.getAttribute('href'));
    await managingExtension.click();
    await this.navigate(`${consoleUrl}/tools?context=%2Finstance`);
    const owners = this.page.locator("a[href^='/extensions/qa-managed?']");
    await expect(async () => {
      await fillAndCommit(this.page.getByRole('search').getByRole('searchbox'), 'qa-managed');
      await expect(owners).toHaveCount(4);
    }).toPass();
    for (const owner of await owners.all()) {
      await expect(owner).toHaveText('Governed inventory fixture');
      this.assertScopedLink(await owner.getAttribute('href'));
    }
    await owners.first().click();
    await selectResourceSection(this.page, 'contributions');
  }

  public async verifyToolActivation(consoleUrl: string, locale: SupportedTestLocale): Promise<void> {
    const text = GovernedInventoryTextByLocale[locale];
    const extensionUrl = `${consoleUrl}/extensions/qa-managed?${query}#contributions`;
    await this.navigate(extensionUrl);
    const card = this.contributions.locator("[data-contribution-id='fixture.disabled']");
    await expect(card).toContainText(text.unavailable);
    const contributionToggle = card.getByRole('switch');
    await expect(contributionToggle).not.toBeChecked();
    await contributionToggle.click();
    await expect(card).toContainText(text.available);
    expect(await card.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true);

    await card.locator('a.resource-name-link').click();
    const detailToggle = this.page.getByTestId(TestIds.toolExecution.enabledToggle);
    await expect(detailToggle).toBeChecked();
    await detailToggle.click();
    await expect(detailToggle.locator('xpath=..')).toHaveText(text.disabled);
    await expect(detailToggle).not.toBeChecked();

    await this.navigate(`${consoleUrl}/tools/providers/qa-managed?${query}#tools`);
    const providerTools = this.page.getByTestId(TestIds.resourceAdministration.toolProviderTools);
    const toolRow = providerTools.locator(':is(tr, .collection-card)').filter({ hasText: 'Fixture disabled' }).filter({ visible: true });
    const providerToggle = toolRow.getByRole('switch');
    await expect(providerToggle).not.toBeChecked();
    await providerToggle.click();
    await expect(providerToggle.locator('xpath=..')).toHaveText(text.enabled);
    await expect(providerToggle).toBeChecked();

    await this.navigate(extensionUrl);
    await expect(contributionToggle).toBeChecked();
    await contributionToggle.click();
    await expect(card).toContainText(text.unavailable);
  }

  public async inspectOrdinaryResources(consoleUrl: string, locale: SupportedTestLocale): Promise<void> {
    const text = GovernedInventoryTextByLocale[locale];
    await this.navigate(`${consoleUrl}/tools/sets/qa-user?${query}`);
    await expect(this.managed).toHaveCount(0);
    await expect(this.page.getByRole('button', { name: text.delete, exact: true })).toBeEnabled();
    await this.navigate(`${consoleUrl}/namespaces/${namespace}/flows/qa-user?scopeRef=%2Finstance&context=%2Finstance`);
    await expect(this.managed).toHaveCount(0);
    await expect(this.page.locator('a.flow-header-designer')).toBeVisible();
    await this.navigate(`${consoleUrl}/data-source-profiles/qa-user?${query}`);
    await expect(this.managed).toHaveCount(0);
    await expect(this.page.getByRole('button', { name: text.delete, exact: true })).toBeEnabled();
    await selectResourceSection(this.page, 'definition/identity');
    await expect(this.page.locator('#profile-resource-form > fieldset')).not.toHaveAttribute('disabled', '');
    const displayName = this.page.getByTestId(TestIds.sourceLifecycle.profileDisplayName);
    const savedName = await displayName.inputValue();
    await displayName.fill(savedName + ' editable');
    await expect(this.page.getByTestId(TestIds.sourceLifecycle.profileSave)).toBeEnabled();
    await displayName.fill(savedName);
    await expect(this.page.getByTestId(TestIds.sourceLifecycle.profileSave)).toHaveCount(0);
  }

  public async inspectDegraded(consoleUrl: string, locale: SupportedTestLocale): Promise<void> {
    const text = GovernedInventoryTextByLocale[locale];
    await this.openFromCatalog(consoleUrl, 'qa-degraded');
    await selectResourceSection(this.page, 'resources');
    await expect(this.inventory).toContainText(text.degraded);
    await expect(this.inventory).toContainText('fixture: recorded definition drift');
    await expect(this.inventory.getByTestId(TestIds.governedInventory.resources).locator('a')).toHaveCount(0);
    await expect(this.inventory.getByTestId(TestIds.governedInventory.publications).locator('li')).toHaveCount(3);
    await selectResourceSection(this.page, 'contributions');
    const bundle = this.contributions.locator("[data-contribution-id='qa-degraded']");
    await expect(bundle).toContainText(text.conflict);
    await expect(bundle.locator('a')).toHaveCount(0);
    await selectResourceSection(this.page, 'resources');
  }
}
