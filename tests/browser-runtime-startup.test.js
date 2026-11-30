import assert from 'node:assert/strict';
import { mkdtemp, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';

import { startBrowserRuntimeCheck } from '../server/browser-runtime-check.ts';

test('browser runtime check is opt-in and reports only fixed messages', {skip: process.platform !== 'linux' || process.getuid?.() === 0}, async t => {
  const dir = await mkdtemp(join(tmpdir(), 'finance-browser-log-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const probe = join(dir, 'probe.mjs');
  await writeFile(probe, 'console.error("private subprocess output"); process.exit(Number(Boolean(process.env.FINANCE_TEST_PRIVATE)));');
  const env = { FINANCE_TEST_PRIVATE: 'fake secret for fixture' };
  const logs = [];
  const log = message => logs.push(message);
  await startBrowserRuntimeCheck({ env, probe, log }).completed;
  assert.deepEqual(logs, []);
  env.FINANCE_BROWSER_CHECK = '1';
  await startBrowserRuntimeCheck({ env, probe, log }).completed;
  assert.deepEqual(logs, ['[finance browser] Checking Chromium sandbox.', '[finance browser] PASS: Chromium sandbox verified. No bank was contacted.']);
  await writeFile(probe, 'console.error("private subprocess output"); process.exit(1);');
  logs.length = 0;
  await startBrowserRuntimeCheck({ env, probe, log }).completed;
  assert.deepEqual(logs, ['[finance browser] Checking Chromium sandbox.', '[finance browser] FAIL: Chromium sandbox not verified. Bank browser unavailable.']);
});

test('timeout kills a probe that ignores SIGTERM and its child process', { skip: process.platform !== 'linux' || process.getuid?.() === 0 }, async t => {
  const dir = await mkdtemp(join(tmpdir(), 'finance-browser-timeout-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const probe = join(dir, 'probe.mjs');
  await writeFile(probe, `import {spawn} from 'node:child_process';
    import {writeFileSync} from 'node:fs';
    const child = spawn(process.execPath, ['-e', 'process.on("SIGTERM", () => {}); setInterval(() => {}, 1000)']);
    process.on('SIGTERM', () => {});
    writeFileSync(${JSON.stringify(join(dir, 'pids'))}, JSON.stringify([process.pid, child.pid]));
    setInterval(() => {}, 1000);`);
  const logs = [];
  const run = startBrowserRuntimeCheck({ env: {FINANCE_BROWSER_CHECK:'1'}, probe, timeoutMs: 500, log: message => logs.push(message) });
  t.after(run.stop);
  await run.completed;
  assert.match(logs[1], /FAIL/);
  const {readFile} = await import('node:fs/promises');
  const ids = JSON.parse(await readFile(join(dir, 'pids'), 'utf8'));
  for (const pid of ids) {
    for (let tries = 0; tries < 20; tries++) {
      const status = await readFile(`/proc/${pid}/status`, 'utf8').catch(e => e.code === 'ENOENT' ? '' : Promise.reject(e));
      if (!status || /^State:\s+Z/m.test(status)) break;
      assert.ok(tries < 19, `process ${pid} is still running`);
      await new Promise(resolve => setTimeout(resolve, 25));
    }
  }
});
