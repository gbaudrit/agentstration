import { expect, type Page } from '@playwright/test';
import { TestIds } from '../contracts/test-ids.js';

export async function seedPortablePackSchema(page: Page, consoleUrl: string): Promise<string> {
  const name = 'pack-composer-portable-fixture';
  const shell = page.getByTestId(TestIds.console.shell);
  await expect(shell).toHaveAttribute('data-context-scope', /^\/workspaces\//);
  const scopeRef = (await shell.getAttribute('data-context-scope'))!;
  const headers = { 'X-Agentstration-Context': scopeRef };
  const query = `scopeRef=${encodeURIComponent(scopeRef)}&resourceNamespace=default`;
  const schema = `${consoleUrl}/api/schemas/${name}`;
  const existing = await page.request.get(`${schema}?${query}`, { headers });
  expect([200, 404], await existing.text()).toContain(existing.status());
  if (existing.status() === 404) {
    const created = await page.request.post(`${consoleUrl}/api/schemas`, {
      headers,
      data: {
        name, scopeRef, namespace: 'default',
        properties: {
          displayName: 'Portable Composer fixture',
          format: 'json-schema',
          dialect: 'https://json-schema.org/draft/2020-12/schema',
          content: { type: 'object', properties: { label: { type: 'string' } } },
        },
      },
    });
    expect(created.status(), await created.text()).toBe(201);
    const published = await page.request.post(`${schema}/versions?${query}`, {
      headers, data: { version: '1.0.0' },
    });
    expect(published.status(), await published.text()).toBe(201);
  }
  return name;
}
