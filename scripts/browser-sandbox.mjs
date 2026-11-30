import { pathToFileURL } from 'node:url';
import { spawn } from 'node:child_process';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as pause } from 'node:timers/promises';

export function verifySandboxStatus(status) {
  const rows = status.split('\n').map(row => row.trim().split(/\t+/));
  for (const [label, expected] of [['Layer 1 Sandbox', 'Namespace'], ['PID namespaces', 'Yes'],
    ['Network namespaces', 'Yes'], ['Seccomp-BPF sandbox', 'Yes']]) {
    const matches = rows.filter(([name]) => name === label);
    if (matches.length !== 1 || matches[0][1] !== expected) {
      throw new Error(`Missing required Chromium sandbox protection: ${label}.`);
    }
  }
}

async function checkBrowser(executablePath) {
  if (typeof process.getuid !== 'function' || process.getuid() === 0) throw new Error('Chromium must run as an unprivileged user.');
  const profile = await mkdtemp(join(tmpdir(), 'finance-chromium-'));
  // Inherit the probe's process group so its supervisor can stop the whole tree.
  const browser = spawn(executablePath, [
    '--headless', '--disable-setuid-sandbox', '--disable-crashpad-for-testing',
    '--disable-background-networking', '--no-first-run', '--no-default-browser-check',
    `--user-data-dir=${profile}`, '--remote-debugging-pipe', 'about:blank',
  ], { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'] });
  const input = browser.stdio[3];
  const output = browser.stdio[4];
  const pending = new Map();
  let id = 0;
  let buffer = '';
  let stopped = false;
  function fail() {
    stopped = true;
    for (const request of pending.values()) request.reject(new Error('Chromium sandbox probe disconnected.'));
    pending.clear();
  }
  const exited = new Promise(resolve => {
    browser.once('error', () => { fail(); resolve(); });
    browser.once('exit', () => { fail(); resolve(); });
  });
  input.on('error', fail);
  output.on('error', fail);
  output.setEncoding('utf8');
  output.on('data', chunk => {
    buffer += chunk;
    if (buffer.length > 1024 * 1024) { fail(); return; }
    for (let end = buffer.indexOf('\0'); end >= 0; end = buffer.indexOf('\0')) {
      let message;
      try { message = JSON.parse(buffer.slice(0, end)); } catch { fail(); return; }
      buffer = buffer.slice(end + 1);
      const request = pending.get(message.id);
      if (!request) continue;
      pending.delete(message.id);
      if (message.error) request.reject(new Error('Chromium rejected the sandbox probe.'));
      else request.resolve(message.result);
    }
  });
  const send = (method, params, sessionId) => new Promise((resolve, reject) => {
    if (stopped) { reject(new Error('Chromium sandbox probe disconnected.')); return; }
    pending.set(++id, { resolve, reject });
    input.write(`${JSON.stringify({id, method, params, sessionId})}\0`);
  });
  const timeout = setTimeout(fail, 10_000);
  try {
    const {targetId} = await send('Target.createTarget', {url:'chrome://sandbox'});
    const {sessionId} = await send('Target.attachToTarget', {targetId, flatten:true});
    for (;;) {
      const {result} = await send('Runtime.evaluate', {expression:'document.body?.innerText', returnByValue:true}, sessionId);
      if (typeof result?.value === 'string' && result.value.includes('Seccomp-BPF sandbox')) {
        verifySandboxStatus(result.value);
        return;
      }
      await pause(100);
    }
  } finally {
    clearTimeout(timeout);
    browser.kill('SIGKILL');
    await exited;
    await rm(profile, {recursive:true, force:true});
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    await checkBrowser(process.argv[2] ?? '/usr/bin/chromium');
    console.log('PASS: unprivileged Chromium reports namespace and seccomp isolation.');
  } catch (error) {
    console.error(`FAIL: ${error.message}`);
    process.exitCode = 1;
  }
}
