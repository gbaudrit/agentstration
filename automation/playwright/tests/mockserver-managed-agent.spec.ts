import { authenticateConsole } from '../src/journeys/authenticate-console.journey.js';
import { ignoreCheckpoints } from '../src/journeys/journey.js';
import { ProductPages } from '../src/pages/product.pages.js';
import { expect, test } from '../src/fixtures/test.js';

const endpoint = process.env.AGENTSTRATION_PLAYWRIGHT_POC_OLLAMA_ENDPOINT;
const prompt = 'Return the MockServer browser fixture response.';
const answer = 'MockServer browser fixture complete.';

test.skip(!endpoint, 'Requires the dedicated local MockServer POC container.');
test.setTimeout(300_000);
test.use({ authenticationMode: 'Local', aiProvider: 'Managed', ollamaEndpoint: endpoint });

test.beforeAll(async ({ request }) => {
  const local = new URL(endpoint!);
  expect(local.protocol).toBe('http:');
  expect(local.hostname).toBe('127.0.0.1');
  expect(local.port).not.toBe('');
  expect(local.origin).toBe(local.href.replace(/\/$/, ''));
  const mode = await request.get(new URL('/mockserver/mode', local).href, { maxRedirects: 0 });
  expect(mode.ok()).toBe(true);
  expect(await mode.json()).toMatchObject({ mode: 'SIMULATE', proxyUnmatchedRequests: false });

  const json = (method: string, path: string, value: unknown) => ({
    httpRequest: { method, path },
    httpResponse: { statusCode: 200, headers: { 'Content-Type': ['application/json'] }, body: JSON.stringify(value) },
  });
  const register = await request.put(new URL('/mockserver/expectation', local).href, {
    maxRedirects: 0,
    data: [
      { httpRequest: { method: 'GET', path: '^/$' }, httpResponse: { statusCode: 200, body: 'Ollama fixture' } },
      json('GET', '/api/version', { version: '0.0.0-browser-fixture' }),
      json('GET', '/api/tags', { models: [{ name: 'qwen3:1.7b', model: 'qwen3:1.7b' }] }),
      json('POST', '/api/show', { capabilities: ['completion'] }),
      {
        httpRequest: { method: 'POST', path: '/api/chat' },
        httpLlmResponse: {
          provider: 'OLLAMA',
          model: 'qwen3:1.7b',
          conversationPredicates: { latestMessageContains: prompt },
          completion: { text: answer, streaming: false, usage: { inputTokens: 7, outputTokens: 3 } },
        },
        times: { remainingTimes: 1, unlimited: false },
      },
    ],
  });
  expect(register.ok(), await register.text()).toBe(true);
});

test('managed Agent displays a deterministic Ollama response from MockServer', async ({ page, product, request }) => {
  const pages = new ProductPages(page);
  await authenticateConsole({ ...product, pages, checkpoint: ignoreCheckpoints }, {});
  const runtime = pages.runtimeWorkerObservability;
  await runtime.ensureExecutionFixture(product.consoleUrl);
  const runId = await runtime.createRuntimeRun(product.consoleUrl, prompt);
  await runtime.expectRuntimeResult(runId, answer);

  const verified = await request.put(new URL('/mockserver/verify', endpoint).href, {
    maxRedirects: 0,
    data: { httpRequest: { method: 'POST', path: '/api/chat' }, times: { atLeast: 1, atMost: 1 } },
  });
  expect(verified.ok(), await verified.text()).toBe(true);
});
