import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import { verifySandboxStatus } from '../scripts/browser-sandbox.mjs';

const dockerfile = await readFile(new URL('../Dockerfile', import.meta.url), 'utf8');

test('the Finance image packages Chromium and its offline sandbox check without changing startup', () => {
  const runtime = dockerfile.split(/FROM node:22-alpine AS app\n/)[1];
  assert.match(runtime, /^RUN apk add --no-cache chromium \\$/m);
  assert.match(runtime, /find \/usr\/lib -name chrome-sandbox -type f -delete/);
  assert.match(runtime, /^COPY .*browser-sandbox\.mjs \.\/scripts\/browser-sandbox\.mjs$/m);
  assert.match(runtime, /^CMD \["npm", "run", "start:api"\]$/m);
  assert.doesNotMatch(runtime, /--no-sandbox|--remote-debugging-port/);
});

test('sandbox verification rejects missing, disabled, and ambiguous protections', () => {
  const rows = ['Layer 1 Sandbox\tNamespace', 'PID namespaces\tYes', 'Network namespaces\tYes', 'Seccomp-BPF sandbox\tYes'];
  assert.doesNotThrow(() => verifySandboxStatus(rows.join('\n')));
  for (const row of rows) {
    assert.throws(() => verifySandboxStatus(rows.filter(value => value !== row).join('\n')), /Missing required/);
    assert.throws(() => verifySandboxStatus([...rows, row].join('\n')), /Missing required/);
    assert.throws(() => verifySandboxStatus(rows.map(value => value === row ? `${value.split('\t')[0]}\tNo` : value).join('\n')), /Missing required/);
  }
});
