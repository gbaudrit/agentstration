import assert from 'node:assert/strict';
import { getEventListeners } from 'node:events';
import fs from 'node:fs/promises';
import path from 'node:path';
import { test } from 'node:test';
import { repositoryRoot } from '../fixtures/repository.js';

const source = await fs.readFile(path.join(repositoryRoot, 'src/Agentstration.Console.Components/wwwroot/app.js'), 'utf8');
const window = Object.assign(new EventTarget(), {
  agentstrationDataSources: {} as { bindMappingFocus(editor: EventTarget): void },
  navigation: new EventTarget(), location: { href: 'https://example.test/dataset#content' },
});
const delegated = new EventTarget();
Object.assign(globalThis, { window, document: delegated });
await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

function environment(picker = false) {
  const calls: FocusOptions[] = [];
  const checkbox = {
    matches: (selector: string) => selector === 'input[type="checkbox"][data-field-path]',
    focus: (options: FocusOptions) => calls.push(options),
  };
  const parent = {};
  const editor = Object.assign(new EventTarget(), {
    disabled: false, isConnected: true, parentElement: parent,
    hasAttribute: (name: string): boolean => name === 'data-preview-enabled',
    contains(element: unknown) { return element === (picker ? this : checkbox); },
    value: 'acquisition', marked: true,
    matches(selector: string) { return selector === 'select[data-preserve-preview-focus]' && this.marked; },
    closest: () => null, focus: checkbox.focus,
  });
  const control = picker ? editor : checkbox;
  const document = Object.assign(new EventTarget(), { body: {}, activeElement: control as object });
  let notify: ((records: Partial<MutationRecord>[]) => void) | undefined;
  let removal: typeof notify;
  class Observer {
    constructor(private callback: NonNullable<typeof notify>) {}
    observe(element: unknown, options: MutationObserverInit) {
      if (element === parent && options.childList) { removal = this.callback; return; }
      assert.equal(element, editor);
      assert.deepEqual(options.attributeFilter, ['disabled']);
      notify = this.callback;
    }
    disconnect() { notify = removal = undefined; }
  }
  Object.assign(globalThis, { document, MutationObserver: Observer });
  if (!picker) window.agentstrationDataSources.bindMappingFocus(editor);

  function change(preview = true) {
    const event = new Event('change');
    Object.defineProperty(event, 'target', { value: control });
    (picker ? delegated : editor).dispatchEvent(event);
    if (!preview) return;
    editor.disabled = true;
    document.activeElement = document.body;
    notify?.([{ attributeName: 'disabled' }]);
  }
  function finish() { editor.disabled = false; notify?.([{ attributeName: 'disabled' }]); }
  function remove() { editor.isConnected = false; removal?.([{ type: 'childList' }]); }
  function assertReleased() {
    assert.equal(notify, undefined);
    assert.equal(removal, undefined);
    for (const event of ['hashchange', 'popstate', 'pagehide'])
      assert.equal(getEventListeners(window, event).length, 0, event);
    assert.equal(getEventListeners(window.navigation, 'navigate').length, 0);
    for (const event of ['focusin', 'keydown', 'pointerdown'])
      assert.equal(getEventListeners(document, event).length, 0, event);
  }
  return { calls, document, editor, change, finish, remove, assertReleased };
}

test('mapping preview restores the active checkbox once after the editor unlocks', () => {
  const view = environment();
  view.change();
  assert.equal(view.calls.length, 0);
  view.finish();
  view.finish();
  assert.deepEqual(view.calls, [{ preventScroll: true }]);
  view.assertReleased();
});

test('mapping preview respects keyboard, pointer and focus changes even if focus returns to the body', () => {
  for (const action of ['keydown', 'pointerdown', 'focusin']) {
    const view = environment();
    view.change();
    view.document.dispatchEvent(new Event(action));
    view.finish();
    assert.equal(view.calls.length, 0, action);
    view.assertReleased();
  }
});

test('mapping preview ignores an unfocused checkbox or one removed by the new selection', () => {
  const view = environment();
  view.document.activeElement = view.document.body;
  view.change();
  view.finish();
  assert.equal(view.calls.length, 0);

  const replaced = environment();
  replaced.change();
  replaced.editor.contains = () => false;
  replaced.finish();
  assert.equal(replaced.calls.length, 0);
});

test('mapping changes without a possible preview never install focus tracking', () => {
  const view = environment();
  view.editor.hasAttribute = () => false;
  view.change(false);
  view.assertReleased();
});

test('removing the locked mapping editor releases focus tracking without user input', () => {
  const view = environment();
  view.change();
  view.remove();
  view.assertReleased();
  assert.equal(view.calls.length, 0);
});

test('a retained acquisition read restores the focused picker exactly once after unlocking', () => {
  const view = environment(true);
  view.change();
  assert.equal(view.calls.length, 0);
  view.finish();
  view.finish();
  assert.deepEqual(view.calls, [{ preventScroll: true }]);
  view.assertReleased();
});

test('acquisition reads release focus tracking on interaction, navigation or removal', () => {
  for (const action of ['keydown', 'pointerdown', 'focusin', 'hashchange', 'popstate', 'pagehide', 'navigate', 'remove']) {
    const view = environment(true);
    view.change();
    if (action === 'remove') view.remove();
    else if (action === 'navigate') window.navigation.dispatchEvent(new Event(action));
    else if (['hashchange', 'popstate', 'pagehide'].includes(action)) window.dispatchEvent(new Event(action));
    else view.document.dispatchEvent(new Event(action));
    view.finish();
    assert.equal(view.calls.length, 0, action);
    view.assertReleased();
  }
});

test('clearing an acquisition, updating an unfocused picker or changing other selects does not arm restoration', () => {
  for (const action of ['clear', 'unfocused', 'unmarked']) {
    const view = environment(true);
    if (action === 'clear') view.editor.value = '';
    if (action === 'unfocused') view.document.activeElement = view.document.body;
    if (action === 'unmarked') view.editor.marked = false;
    view.change(false);
    view.assertReleased();
  }
});
