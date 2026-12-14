import { revealCollectionAction } from './collection-actions.js';
import { expect, type Locator, type Page } from '@playwright/test';
import { TestIds } from '../contracts/test-ids.js';
import { fillAndCommit } from './controls.js';
import type { ExpectedText } from '../locales/expected-text.js';

type AdministrationMarker = keyof Pick<typeof TestIds.consoleAdministration,
  'settings' | 'profileSettings' | 'organization' | 'organizationAccess' |
  'organizationMembers' | 'organizationMemberDetails' | 'organizationSecurityAudit' |
  'accountPat' | 'accountSecurity' | 'logout' | 'storages' | 'storageEditor'>;

export class ConsoleAdministrationPage {
  public constructor(private readonly page: Page) {}

  public async open(consoleUrl: string, path: string, marker: AdministrationMarker): Promise<void> {
    const response = await this.page.goto(`${consoleUrl}${path}`, { waitUntil: 'domcontentloaded' });
    if (!response?.ok()) throw new Error(`Console administration route '${path}' returned HTTP ${response?.status() ?? 'no response'}.`);
    await this.page.getByTestId(TestIds.consoleAdministration[marker]).waitFor({ state: 'visible' });
  }

  public async openBootstrapRedirect(consoleUrl: string): Promise<void> {
    const response = await this.page.goto(`${consoleUrl}/bootstrap`, { waitUntil: 'domcontentloaded' });
    if (response?.status() === 404) return;
    if (!response?.ok()) throw new Error(`Bootstrap route returned HTTP ${response?.status() ?? 'no response'}.`);
    if (new URL(this.page.url()).pathname === '/bootstrap') {
      await this.page.getByTestId(TestIds.consoleAdministration.bootstrap).waitFor({ state: 'visible' });
      return;
    }
    await this.page.getByTestId(TestIds.console.shell).waitFor({ state: 'visible' });
  }

  public async openWorkspaces(consoleUrl: string): Promise<void> {
    const response = await this.page.goto(`${consoleUrl}/workspaces`, { waitUntil: 'domcontentloaded' });
    if (!response?.ok()) throw new Error(`Workspaces route returned HTTP ${response?.status() ?? 'no response'}.`);
    await this.page.getByTestId(TestIds.dashboardEditor.editor).waitFor({ state: 'visible' });
  }

  public async openFirstMember(): Promise<string> {
    const link = this.page.locator('[data-testid="console-admin-organization-members"] a[href^="/settings/organization/members/"]').first();
    await link.waitFor({ state: 'visible' });
    const href = await link.getAttribute('href');
    if (!href) throw new Error('The organization member list does not expose a details link.');
    const memberId = new URL(href, this.page.url()).pathname.split('/').at(-1)!;
    if (!/^[0-9a-f-]{36}$/i.test(memberId)) throw new Error(`Invalid member identifier '${memberId}'.`);
    await link.click();
    await this.page.getByTestId(TestIds.consoleAdministration.organizationMemberDetails).waitFor({ state: 'visible' });
    await this.page.getByTestId(TestIds.consoleAdministration.organizationMemberDetails).locator('.resource-identity-summary').waitFor({ state: 'visible' });
    return memberId;
  }

  public async openMemberInstanceAdministration(): Promise<void> {
    const member = this.page.getByTestId(TestIds.consoleAdministration.organizationMemberDetails);
    const link = member.getByTestId(TestIds.consoleAdministration.organizationMemberOpenInstance);
    await expect(link).toBeVisible();
    await expect(member.getByRole('button', { name: /^(Grant|Revoke) platform administrator$/ })).toHaveCount(0);
    await Promise.all([
      this.page.waitForURL(url => url.searchParams.get('context') === '/instance' && url.hash === '#administration'),
      link.click(),
    ]);
    await expect(member.getByRole('button', { name: /^(Grant|Revoke) platform administrator$/ })).toBeVisible();
    await expect(member.getByTestId(TestIds.consoleAdministration.organizationMemberOpenInstance)).toHaveCount(0);
  }

  public async selectTheme(theme: 'system' | 'light' | 'dark'): Promise<void> {
    const option = this.page.locator(`[data-testid="${TestIds.consoleAdministration.profileThemeOption}"][data-theme="${theme}"]`);
    await option.click();
    const effectiveTheme = theme === 'system' ? 'dark' : theme;
    await this.page.locator(`[data-testid="${TestIds.console.shell}"].theme-${effectiveTheme}`).waitFor({ state: 'visible' });
  }

  public async selectLanguage(language: 'auto' | 'en-US' | 'fr-FR'): Promise<void> {
    await Promise.all([
      this.page.waitForEvent('framenavigated'),
      this.page.getByTestId(TestIds.consoleAdministration.profileLanguage).selectOption(language),
    ]);
    await this.page.getByTestId(TestIds.consoleAdministration.profileSettings).waitFor({ state: 'visible' });
    if (language !== 'auto') await this.page.locator(`html[lang="${language}"]`).waitFor({ state: 'attached' });
  }

  public async restoreLanguage(consoleUrl: string, language: 'en-US' | 'fr-FR'): Promise<void> {
    const response = await this.page.request.put(`${consoleUrl}/api/identity/preferences`, {
      data: { theme: 'Dark', language },
    });
    if (!response.ok()) throw new Error(`Preference cleanup returned HTTP ${response.status()}.`);
    const culture = await this.page.request.get(`${consoleUrl}/_culture?culture=${encodeURIComponent(language)}&returnUrl=${encodeURIComponent('/settings/profile')}`);
    if (!culture.ok()) throw new Error(`Culture cleanup returned HTTP ${culture.status()}.`);
    try {
      await this.page.goto(`${consoleUrl}/settings/profile`, { waitUntil: 'domcontentloaded' });
    } catch (error) {
      if (!(error instanceof Error) || !/net::ERR_ABORTED|interrupted by another navigation/.test(error.message)) throw error;
      await this.page.waitForLoadState('domcontentloaded');
    }
    await this.page.locator(`html[lang="${language}"]`).waitFor({ state: 'attached' });
  }

  public async assertNavigationLocale(expected: ExpectedText['navigation']): Promise<void> {
    const navigation = this.page.getByTestId(TestIds.console.sidebar).filter({ has: this.page.locator('.side-nav') });
    await navigation.and(this.page.locator(`[aria-label="${expected.main}"]`)).waitFor({ state: 'visible' });
    const groups = navigation.locator('.navigation-group');
    await expect(groups).toHaveCount(expected.groups.length);
    for (const [index, expectedGroup] of expected.groups.entries()) {
      const group = groups.nth(index);
      if (expectedGroup.heading) await expect(group.locator('h2')).toHaveText(expectedGroup.heading);
      else await expect(group.locator('h2')).toHaveCount(0);
      const links = group.locator('a');
      await expect(links).toHaveCount(expectedGroup.links.length);
      for (const [linkIndex, expectedLink] of expectedGroup.links.entries()) {
        const link = links.nth(linkIndex);
        await expect(link).toHaveText(expectedLink.label);
        await expect(link).toHaveAttribute('href', expectedLink.url);
      }
    }
    await expect(navigation.locator(`a[href="/settings/profile"]`)).toHaveCount(0);
    await expect(this.page.locator(`.topbar-actions a[href="/settings/profile"]`)).toHaveAttribute('aria-label', expected.profile);
  }

  public async createToken(name: string): Promise<Locator> {
    await fillAndCommit(this.page.getByTestId(TestIds.consoleAdministration.patName), name);
    const permission = this.page.getByTestId(TestIds.consoleAdministration.patPermission).first();
    if (!await permission.isChecked()) await permission.check();
    await this.page.getByTestId(TestIds.consoleAdministration.patCreate).click();
    const row = this.page.getByTestId(TestIds.consoleAdministration.patTokenRow).filter({ hasText: name });
    await row.waitFor({ state: 'visible' });
    return row;
  }

  public async createAndRevokeToken(name: string): Promise<void> {
    const row = await this.createToken(name);
    const trigger = row.locator('.collection-actions-menu > summary');
    await trigger.focus();
    await trigger.press('ArrowDown');
    await expect(row.getByTestId(TestIds.consoleAdministration.patRotate)).toBeFocused();
    await this.page.keyboard.press('Escape');
    await expect(trigger).toBeFocused();
    await revealCollectionAction(row.getByTestId(TestIds.consoleAdministration.patRevoke));
    await row.getByTestId(TestIds.consoleAdministration.patRevoke).click();
    await row.getByTestId(TestIds.consoleAdministration.patRevoke).waitFor({ state: 'detached' });
  }

  public async exerciseShellNavigation(): Promise<void> {
    await this.page.getByTestId(TestIds.console.breadcrumb).waitFor({ state: 'visible' });
    await this.page.locator(`[data-testid="${TestIds.console.shell}"][data-preferences-ready="true"]`).waitFor({ state: 'visible' });
    const sidebarToggle = this.page.getByTestId(TestIds.console.sidebarToggle);
    const expanded = await sidebarToggle.getAttribute('aria-expanded');
    await sidebarToggle.click();
    await expect.poll(() => sidebarToggle.getAttribute('aria-expanded')).not.toBe(expanded);
    await sidebarToggle.click();
    await expect.poll(() => sidebarToggle.getAttribute('aria-expanded')).toBe(expanded);
    await this.openAndAssertCommandPalette();
    await this.page.getByTestId(TestIds.console.notificationsTrigger).click();
    await this.page.getByTestId(TestIds.console.notificationsPanel).waitFor({ state: 'visible' });
  }

  public async openAndAssertCommandPalette(): Promise<void> {
    await this.page.getByTestId(TestIds.console.commandTrigger).click();
    const palette = this.page.getByTestId(TestIds.console.commandPalette);
    await palette.waitFor({ state: 'visible' });
    const searchBox = palette.locator('.command-search-box');
    const searchInput = palette.getByTestId(TestIds.console.commandInput);
    const firstOption = palette.getByRole('option').first();
    await expect(searchBox.locator('.ui-icon')).toBeVisible();
    await expect(firstOption.locator('.command-icon')).toHaveAttribute('data-icon', 'home');
    const [paletteBounds, searchBounds, inputBounds, optionBounds, inputStyle] = await Promise.all([
      palette.boundingBox(),
      searchBox.boundingBox(),
      searchInput.boundingBox(),
      firstOption.boundingBox(),
      searchInput.evaluate((element) => {
        const style = getComputedStyle(element);
        return { borderLeftWidth: style.borderLeftWidth, boxShadow: style.boxShadow };
      }),
    ]);
    expect(paletteBounds).not.toBeNull();
    expect(searchBounds).not.toBeNull();
    expect(inputBounds).not.toBeNull();
    expect(optionBounds).not.toBeNull();
    expect(paletteBounds!.width).toBeGreaterThan(620);
    expect(Math.abs(searchBounds!.x - optionBounds!.x)).toBeLessThanOrEqual(1);
    expect(inputBounds!.x + inputBounds!.width).toBeLessThanOrEqual(searchBounds!.x + searchBounds!.width);
    expect(inputStyle).toEqual({ borderLeftWidth: '0px', boxShadow: 'none' });
    await this.page.keyboard.press('Escape');
    await this.page.getByTestId(TestIds.console.commandPalette).waitFor({ state: 'detached' });
  }
}
