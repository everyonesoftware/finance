import assert from 'node:assert/strict';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { startBrowserRuntimeCheck } from '../server/browser-runtime-check.ts';

const executable = process.env.FINANCE_TEST_CHROMIUM;
test('the image probe downloads a synthetic QFX in sandboxed Chromium and parses it', { skip: !executable }, async () => {
  const { stdout } = await promisify(execFile)(process.execPath, ['scripts/browser-sandbox.mjs', '--sample-qfx', executable], { timeout: 20_000 });
  assert.match(stdout, /^PASS: unprivileged Chromium downloaded and parsed one synthetic transaction\.$/m);
});

test('the startup integration passes the sample flag and reports a distinct result', {
  skip: process.platform !== 'linux' || process.getuid?.() === 0,
}, async t => {
  const dir = await mkdtemp(join(tmpdir(), 'finance-qfx-test-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const probe = join(dir, 'probe.mjs');
  await writeFile(probe, 'process.exit(process.argv[2] === "--sample-qfx" ? 0 : 1);');
  const logs = [];
  await startBrowserRuntimeCheck({ env: { FINANCE_BROWSER_CHECK: 'sample-qfx' }, probe, log: line => logs.push(line) }).completed;
  assert.deepEqual(logs, ['[finance browser] Checking Chromium sandbox.', '[finance browser] PASS: Synthetic QFX download and parsing verified. No bank was contacted.']);
});
