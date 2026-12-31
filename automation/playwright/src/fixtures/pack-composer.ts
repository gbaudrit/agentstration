import { expect, type Page } from '@playwright/test';
import { TestIds } from '../contracts/test-ids.js';

export async function seedPortablePackParameter(page: Page, consoleUrl: string): Promise<{ name: string; scopeRef: string }> {
  const name = 'pack-composer-portable-parameter';
  const shell = page.getByTestId(TestIds.console.shell);
  await expect(shell).toHaveAttribute('data-context-scope', /^\/workspaces\//);
  const scopeRef = (await shell.getAttribute('data-context-scope'))!;
  const headers = { 'X-Agentstration-Context': scopeRef };
  const endpoint = `${consoleUrl}/api/parameters`;
  const exact = `${endpoint}/${name}?scopeRef=${encodeURIComponent(scopeRef)}`;
  const existing = await page.request.get(exact, { headers });
  expect([200, 404], await existing.text()).toContain(existing.status());
  if (existing.status() === 404) {
    const created = await page.request.post(endpoint, {
      headers,
      data: { name, scopeRef, properties: { displayName: 'Portable Composer fixture', valueType: 'string', value: 'sample' } },
    });
    expect([201, 409], await created.text()).toContain(created.status());
    if (created.status() === 409) {
      const competing = await page.request.get(exact, { headers });
      await expect(competing).toBeOK();
      expect((await competing.json()).definition?.value).toBe('sample');
    }
  }
  return { name, scopeRef };
}
