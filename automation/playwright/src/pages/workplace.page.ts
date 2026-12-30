import { revealCollectionAction } from './collection-actions.js';
import { expect, type Locator, type Page } from '@playwright/test';
import { TestIds } from '../contracts/test-ids.js';
import { CopyFeedbackByLocale, type SupportedTestLocale } from '../locales/expected-text.js';

export interface WorkplaceRouteContext {
  workspaceName: string;
  dashboardName: string;
}

export interface WorkplaceConversation {
  conversationId: string;
  taskId?: string;
}

export class WorkplacePage {
  public constructor(private readonly page: Page) {}

  public async openRoot(workplaceUrl: string): Promise<WorkplaceRouteContext> {
    await this.open(`${workplaceUrl}/`);
    await this.page.waitForURL(url => /^\/w\/[^/]+\/d\/[^/]+$/.test(url.pathname));
    await this.home.waitFor({ state: 'visible' });
    return routeContext(this.page.url());
  }

  public async openWorkspace(workplaceUrl: string, workspaceName: string): Promise<WorkplaceRouteContext> {
    await this.open(`${workplaceUrl}/w/${encodeURIComponent(workspaceName)}`);
    await this.page.waitForURL(url => url.pathname.startsWith(`/w/${encodeURIComponent(workspaceName)}/d/`));
    await this.home.waitFor({ state: 'visible' });
    return routeContext(this.page.url());
  }

  public async openDashboard(workplaceUrl: string, context: WorkplaceRouteContext): Promise<void> {
    await this.open(`${workplaceUrl}${dashboardPath(context)}`);
    await this.home.waitFor({ state: 'visible' });
  }

  public async openEntry(
    workplaceUrl: string,
    context: WorkplaceRouteContext,
    entryNamespace: string,
    entryName: string,
  ): Promise<void> {
    await this.open(`${workplaceUrl}${dashboardPath(context)}/start/${encodeURIComponent(entryNamespace)}/${encodeURIComponent(entryName)}`);
    await this.page.locator(
      `[data-testid="${TestIds.workplace.entryStart}"][data-entry-id="${attributeValue(entryName)}"][data-entry-namespace="${attributeValue(entryNamespace)}"]`,
    ).waitFor({ state: 'visible' });
  }

  public async submitPrompt(content: string): Promise<WorkplaceConversation> {
    await this.page.locator(`[data-testid="${TestIds.workplace.promptForm}"][data-interactive="true"]`).waitFor({ state: 'visible' });
    const promptInput = this.page.getByTestId(TestIds.workplace.promptInput);
    await promptInput.fill(content);
    await expect(promptInput).toHaveValue(content);
    await expect(this.page.getByTestId(TestIds.workplace.promptSubmit)).toBeEnabled();
    await Promise.all([
      this.page.waitForURL(url => /\/conversations\/[0-9a-f-]{36}$/i.test(url.pathname)),
      this.page.getByTestId(TestIds.workplace.promptSubmit).click(),
    ]);
    await this.interaction.waitFor({ state: 'visible' });
    const conversationId = lastPathSegment(this.page.url());
    const inlineTask = this.page.getByTestId(TestIds.workplace.inlineTask);
    const taskId = await inlineTask.count() > 0 ? await inlineTask.first().getAttribute('data-task-id') : null;
    return { conversationId, ...(taskId ? { taskId } : {}) };
  }

  public async submitForm(fieldName: string, content: string): Promise<WorkplaceConversation> {
    await this.page.locator(`[data-testid="${TestIds.workplace.formForm}"][data-interactive="true"]`).waitFor({ state: 'visible' });
    const field = this.page.locator(
      `[data-testid="${TestIds.workplace.formInput}"][data-field-name="${attributeValue(fieldName)}"]`,
    );
    const input = field.locator('input, textarea, select');
    await input.fill(content);
    await expect(input).toHaveValue(content);
    await Promise.all([
      this.page.waitForURL(url => /\/conversations\/[0-9a-f-]{36}$/i.test(url.pathname)),
      this.page.getByTestId(TestIds.workplace.formSubmit).click(),
    ]);
    await this.interaction.waitFor({ state: 'visible' });
    return { conversationId: lastPathSegment(this.page.url()) };
  }

  public async waitForAgentResponse(): Promise<void> {
    await this.page.locator(
      `[data-testid="${TestIds.workplace.conversationMessage}"][data-message-role="agentstration"]`,
    ).or(this.page.getByTestId(TestIds.workplace.assistantResponse)).last().waitFor({ state: 'visible' });
  }

  public async waitForInlineTask(): Promise<string> {
    const task = this.page.getByTestId(TestIds.workplace.inlineTask).first();
    await task.waitFor({ state: 'visible' });
    const taskId = await task.getAttribute('data-task-id');
    if (!taskId) throw new Error('The Workplace task card does not expose its task identifier.');
    return taskId;
  }

  public async assertConversationThreadFits(): Promise<void> {
    const thread = this.conversationThread;
    await expect(thread.getByTestId(TestIds.workplace.inlineTask).first()).toBeVisible();
    await expect.poll(() => thread.evaluate(container => {
      const bounds = container.getBoundingClientRect();
      const overflowing = Array.from(container.querySelectorAll(
        '.inline-task-card, .inline-task-link, .inline-task-card code, .inline-task-card summary, .message-body p, .assistant-response p',
      )).filter(element => {
        const rect = element.getBoundingClientRect();
        return rect.left < bounds.left - 1 || rect.right > bounds.right + 1
          || element.scrollWidth > element.clientWidth + 1;
      });
      return {
        outsideViewport: bounds.left < -1 || bounds.right > innerWidth + 1,
        overflow: container.scrollWidth > container.clientWidth + 1,
        clipped: overflowing.map(element => element.className || element.tagName),
      };
    })).toEqual({ outsideViewport: false, overflow: false, clipped: [] });
  }

  public async openConversation(workplaceUrl: string, context: WorkplaceRouteContext, conversationId: string): Promise<void> {
    await this.open(`${workplaceUrl}${dashboardPath(context)}/conversations/${encodeURIComponent(conversationId)}`);
    await this.interaction.waitFor({ state: 'visible' });
  }

  public async openActivity(workplaceUrl: string, workspaceName: string): Promise<void> {
    await this.open(`${workplaceUrl}/w/${encodeURIComponent(workspaceName)}/tasks`);
    await this.page.getByTestId(TestIds.workplace.activity).waitFor({ state: 'visible' });
  }

  public async showTasks(): Promise<void> {
    await this.page.getByTestId(TestIds.workplace.tasksTab).click();
    await this.page.getByTestId(TestIds.workplace.tasksTab).waitFor({ state: 'visible' });
  }

  public async waitForConversation(conversationId: string): Promise<void> {
    await this.conversationLink(conversationId).waitFor({ state: 'visible' });
  }

  private conversationLink(conversationId: string): Locator {
    return this.page.locator(
      `[data-testid="${TestIds.workplace.conversationCard}"][data-conversation-id="${attributeValue(conversationId)}"]`,
    );
  }

  public async assertLightConversationCard(conversationId: string): Promise<void> {
    const card = this.page.locator('.conversation-list-card').filter({ has: this.conversationLink(conversationId) });
    await this.assertLightSurfaceContrast(card, ['.resource-name-link', '.copyable-value code', 'small']);
  }

  public async assertHomeFits(): Promise<void> {
    await expect.poll(() => this.home.evaluate(() => document.documentElement.scrollWidth - innerWidth))
      .toBeLessThanOrEqual(1);
  }

  public async assertLightHomeEntry(): Promise<void> {
    await this.assertLightSurfaceContrast(this.shell, [
      '.primary-entry-content .entry-heading .collection-name-heading strong',
      '.primary-entry-content .entry-heading p',
    ]);
  }

  public async assertLightConversationProgress(): Promise<void> {
    await this.assertLightSurfaceContrast(this.shell, ['.timeline-activity strong']);
    await this.assertLightSurfaceContrast(this.interaction.locator('.interaction-header'), ['h2', '.interaction-context']);
  }

  public async assertLightTaskDetails(): Promise<void> {
    await this.assertLightSurfaceContrast(this.shell, ['.task-page-heading h1', '.mobile-task-focus > p']);
    await this.assertLightSurfaceContrast(this.page.locator('.task-detail-primary .detail-panel').first(), [
      '.detail-heading h2',
      '.progress-step strong',
    ]);
  }

  private async assertLightSurfaceContrast(container: Locator, selectors: string[]): Promise<void> {
    for (const selector of selectors) await expect(container.locator(selector).first()).toBeVisible();
    await expect(container).toHaveCSS('background-image', 'none');
    const contrast = await container.evaluate((element, targets) => {
      // Normalize both rgb() and color-mix() results to the same sRGB space.
      const canvas = document.createElement('canvas');
      canvas.width = canvas.height = 1;
      const pixel = canvas.getContext('2d', { willReadFrequently: true })!;
      function luminance(color: string): number {
        pixel.clearRect(0, 0, 1, 1);
        pixel.fillStyle = color;
        pixel.fillRect(0, 0, 1, 1);
        const rgba = pixel.getImageData(0, 0, 1, 1).data;
        if (rgba[3] !== 255) throw new Error('Expected an opaque color, received ' + color);
        const [r, g, b] = Array.from(rgba.slice(0, 3), channel => {
          const value = channel / 255;
          return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
        });
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
      }
      const surface = luminance(getComputedStyle(element).backgroundColor);
      return targets.map(selector => {
        const text = luminance(getComputedStyle(element.querySelector(selector)!).color);
        return { selector, ratio: (Math.max(surface, text) + 0.05) / (Math.min(surface, text) + 0.05) };
      });
    }, selectors);
    for (const { selector, ratio } of contrast) {
      expect(ratio, selector).toBeGreaterThanOrEqual(4.5);
    }
  }

  private taskLink(taskId: string): Locator {
    return this.page.locator(
      `[data-testid="${TestIds.workplace.taskCard}"][data-task-id="${attributeValue(taskId)}"]`,
    );
  }

  public async waitForTask(taskId: string): Promise<void> {
    await this.taskLink(taskId).waitFor({ state: 'visible' });
  }

  public async assertTaskCardsFit(): Promise<void> {
    const cards = this.page.locator('.task-list-card');
    await expect(cards.first()).toBeVisible();
    await expect.poll(() => cards.evaluateAll(items => items.length > 0 && items.every(card => {
      const bounds = card.getBoundingClientRect();
      const fits = (element: Element) => {
        const box = element.getBoundingClientRect();
        return box.width > 0 && box.left >= bounds.left - 1 && box.right <= bounds.right + 1;
      };
      const copy = card.querySelector('.copy-value');
      const feedback = card.querySelector('.copy-feedback');
      return copy && fits(copy) && (!feedback || fits(feedback));
    }))).toBe(true);
    expect(await this.page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(
      await this.page.evaluate(() => window.innerWidth),
    );
  }

  public async assertTaskCopyRecovery(taskId: string, locale: SupportedTestLocale, theme: 'light' | 'dark'): Promise<void> {
    const text = CopyFeedbackByLocale[locale];
    const filter = this.page.locator('#task-status');
    await filter.selectOption('Completed');
    await expect(this.page.locator('#tasks-panel .field-clear')).toBeVisible();
    await expect(filter).toHaveValue('Completed');
    const card = this.page.locator('.task-list-card').filter({ has: this.taskLink(taskId) });
    const code = card.locator('.copyable-value code');
    const copy = card.locator('.copy-value');
    const feedback = card.locator('.copy-feedback');
    await expect(code).toHaveText(taskId);
    await this.assertTaskCardsFit();

    const context = this.page.context();
    await context.clearPermissions();
    try {
      await context.grantPermissions([], { origin: new URL(this.page.url()).origin });
      await copy.press('Enter');
      await expect(feedback).toHaveText(text.denied);
      if (theme === 'light') {
        await this.assertLightSurfaceContrast(card, ['.copyable-value code', '.copy-feedback']);
      }
      await expect(code).toBeVisible();
      await this.assertTaskCardsFit();
      await code.focus();
      await expect(code).toBeFocused();
      expect(await code.evaluate(el => el.clientWidth > 0 && el.scrollWidth <= el.clientWidth && el.scrollHeight <= el.clientHeight)).toBe(true);
      await code.selectText();
      expect(await this.page.evaluate(() => getSelection()?.toString())).toBe(taskId);
      await this.assertTaskCardsFit();
    } finally {
      await context.clearPermissions();
      await context.grantPermissions(['clipboard-read', 'clipboard-write']);
    }

    // Both locales use the same task. A previous copy must not satisfy this retry.
    await this.page.evaluate(() => navigator.clipboard.writeText(''));
    await copy.click();
    await expect(feedback).toHaveText(text.copied);
    await expect.poll(() => this.page.evaluate(() => navigator.clipboard.readText())).toBe(taskId);
    await this.assertTaskCardsFit();
  }

  public async openTask(workplaceUrl: string, workspaceName: string, taskId: string): Promise<void> {
    await this.open(`${workplaceUrl}/w/${encodeURIComponent(workspaceName)}/tasks/${encodeURIComponent(taskId)}`);
    await this.page.locator(
      `[data-testid="${TestIds.workplace.taskDetails}"][data-task-id="${attributeValue(taskId)}"]`,
    ).waitFor({ state: 'visible' });
  }

  public async openNotifications(workplaceUrl: string, workspaceName: string): Promise<void> {
    await this.open(`${workplaceUrl}/w/${encodeURIComponent(workspaceName)}/notifications`);
    await this.page.getByTestId(TestIds.workplace.notifications).waitFor({ state: 'visible' });
  }

  public async assertCompactNotification(): Promise<void> {
    const row = this.page.getByTestId(TestIds.workplace.notification).and(this.page.locator('[data-read="false"]')).first();
    await expect(row).toBeVisible();
    const code = row.locator('.copyable-value code');
    const id = await row.getAttribute('data-notification-id');
    if (!id) throw new Error('Expected the notification identifier.');
    await expect(code).toHaveText(id);
    const fits = () => row.evaluate(element => {
      const row = element.getBoundingClientRect();
      return row.left >= -1 && row.right <= innerWidth + 1
        && element.scrollWidth <= element.clientWidth + 1
        && Array.from(element.querySelectorAll('code, .copy-value, summary')).every(control => {
          const box = control.getBoundingClientRect();
          return box.width > 0 && box.left >= row.left - 1 && box.right <= row.right + 1;
        });
    });
    const shortened = () => code.evaluate(value => value.scrollWidth > value.clientWidth + 1);
    const actionPosition = () => row.locator('summary').evaluate(button => {
      const row = button.closest('article')!.getBoundingClientRect();
      const bounds = button.getBoundingClientRect();
      return { x: bounds.left - row.left, y: bounds.top - row.top };
    });
    await expect.poll(fits).toBe(true);
    await expect(code).toHaveCSS('text-overflow', 'ellipsis');
    await expect.poll(shortened).toBe(true);
    const compactPosition = await actionPosition();
    await code.focus();
    await expect(code).toBeFocused();
    await expect.poll(shortened).toBe(false);
    await expect.poll(fits).toBe(true);
    // A tap on Actions must still land when the identifier loses focus.
    expect(await actionPosition()).toEqual(compactPosition);
    await code.blur();
    await expect.poll(shortened).toBe(true);
  }

  public async markFirstNotificationRead(): Promise<void> {
    const unread = this.page.locator(
      `[data-testid="${TestIds.workplace.notification}"][data-read="false"]`,
    ).first();
    await unread.waitFor({ state: 'visible' });
    const notificationId = await unread.getAttribute('data-notification-id');
    await revealCollectionAction(unread.getByTestId(TestIds.workplace.markRead));
    await unread.getByTestId(TestIds.workplace.markRead).click();
    if (notificationId) {
      await this.page.locator(
        `[data-testid="${TestIds.workplace.notification}"][data-notification-id="${attributeValue(notificationId)}"][data-read="true"]`,
      ).waitFor({ state: 'visible' });
    }
  }

  public async toggleTheme(): Promise<void> {
    const shell = this.shell;
    const wasDark = await shell.evaluate(element => element.classList.contains('theme-dark'));
    await this.page.getByTestId(TestIds.workplace.themeToggle).click();
    await this.page.locator(
      `[data-testid="${TestIds.workplace.shell}"].theme-${wasDark ? 'light' : 'dark'}`,
    ).waitFor({ state: 'visible' });
  }

  public get shell(): Locator { return this.page.getByTestId(TestIds.workplace.shell); }
  public get home(): Locator { return this.page.getByTestId(TestIds.workplace.home); }
  public get interaction(): Locator { return this.page.getByTestId(TestIds.workplace.interaction); }
  public get conversationThread(): Locator { return this.page.getByTestId(TestIds.workplace.conversationThread); }
  public get mobileAppBar(): Locator { return this.page.getByTestId(TestIds.workplace.mobileAppBar); }
  public get recentConversations(): Locator { return this.page.getByTestId(TestIds.workplace.recentConversation); }

  public recentConversation(conversationId: string): Locator {
    return this.page.locator(
      `[data-testid="${TestIds.workplace.recentConversation}"][data-conversation-id="${attributeValue(conversationId)}"]`,
    );
  }

  private async open(url: string): Promise<void> {
    const response = await this.page.goto(url, { waitUntil: 'domcontentloaded' });
    if (!response?.ok()) throw new Error(`Workplace page '${url}' returned HTTP ${response?.status() ?? 'no response'}.`);
    await this.shell.waitFor({ state: 'visible' });
  }
}

function dashboardPath(context: WorkplaceRouteContext): string {
  return `/w/${encodeURIComponent(context.workspaceName)}/d/${encodeURIComponent(context.dashboardName)}`;
}

function routeContext(url: string): WorkplaceRouteContext {
  const segments = new URL(url).pathname.split('/').filter(Boolean);
  if (segments.length < 4 || segments[0] !== 'w' || segments[2] !== 'd') {
    throw new Error(`Expected a canonical Workplace dashboard URL, received '${url}'.`);
  }
  return { workspaceName: decodeURIComponent(segments[1]!), dashboardName: decodeURIComponent(segments[3]!) };
}

function lastPathSegment(url: string): string {
  const value = new URL(url).pathname.split('/').filter(Boolean).at(-1);
  if (!value) throw new Error(`The URL '${url}' does not contain a resource identifier.`);
  return decodeURIComponent(value);
}

function attributeValue(value: string): string {
  if (!/^[a-zA-Z0-9_.:/-]+$/.test(value)) throw new Error(`Unsupported identifier '${value}' in a browser locator.`);
  return value;
}
