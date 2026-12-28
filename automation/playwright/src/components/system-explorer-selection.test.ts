import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { test } from 'node:test';
import { repositoryRoot } from '../fixtures/repository.js';

const source = await fs.readFile(path.join(repositoryRoot, 'src/Agentstration.Console.Components/wwwroot/system-explorer-selection.js'), 'utf8');
const { observeSelection } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

class HtmlElement {
  isConnected = true;
  focusCalls: unknown[] = [];
  focus(options: unknown) { this.focusCalls.push(options); }
}

function inspect(activeElement: HtmlElement) {
  const document: { activeElement: unknown } = { activeElement };
  Object.assign(globalThis, { document, HTMLElement: HtmlElement });
  let closed = false;
  const close = { focus() { document.activeElement = close; }, click() { closed = true; } };
  const inspector = Object.assign(new EventTarget(), {
    querySelector: (selector: string) => selector === '[data-selection-close]' ? close : null,
    closest: () => null,
  });
  const observer = observeSelection(inspector);
  assert.equal(document.activeElement, close);
  const escape = Object.assign(new Event('keydown', { cancelable: true }), { key: 'Escape' });
  inspector.dispatchEvent(escape);
  assert.ok(escape.defaultPrevented && closed);
  return observer;
}

test('Escape restores the focused diagram target inside nested shadow roots without scrolling', () => {
  const calls: unknown[] = [];
  const target = { isConnected: true, focus: (options: unknown) => calls.push(options) };
  const host = Object.assign(new HtmlElement(), { shadowRoot: { activeElement: { shadowRoot: { activeElement: target } } } });
  inspect(host).dispose();
  assert.deepEqual(host.focusCalls, []);
  assert.deepEqual(calls, [{ preventScroll: true }]);
});

test('Escape restores a list trigger only while it remains connected', () => {
  const row = new HtmlElement();
  inspect(row).dispose();
  assert.deepEqual(row.focusCalls, [{ preventScroll: true }]);
  const observer = inspect(row);
  row.isConnected = false;
  observer.dispose();
  assert.deepEqual(row.focusCalls, [{ preventScroll: true }]);
});
