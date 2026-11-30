import { pathToFileURL } from 'node:url';
import { spawn } from 'node:child_process';
import { mkdtemp, mkdir, readFile, rm } from 'node:fs/promises';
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

const sample = 'OFXHEADER:100\nVERSION:102\n\n<OFX><STMTRS><CURDEF>USD<BANKACCTFROM><ACCTID>00001234</BANKACCTFROM><BANKTRANLIST><STMTTRN><DTPOSTED>20261128<TRNAMT>-12.34<NAME>Sample grocery purchase<FITID>finance-browser-smoke</FITID></STMTTRN></BANKTRANLIST></STMTRS></OFX>';

async function checkBrowser(executablePath, sampleQfx) {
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
        break;
      }
      await pause(100);
    }
    if (sampleQfx) {
      const directory = join(profile, 'sample-download');
      await mkdir(directory);
      await send('Browser.setDownloadBehavior', {behavior:'allow', downloadPath:directory});
      const target = await send('Target.createTarget', {url:'about:blank'});
      const tab = await send('Target.attachToTarget', {targetId:target.targetId, flatten:true});
      const download = await send('Runtime.evaluate', {expression:`(() => {
        const link = document.createElement('a');
        link.href = URL.createObjectURL(new Blob([${JSON.stringify(sample)}], {type:'application/x-qfx'}));
        link.download = 'sample.qfx';
        document.body.append(link);
        link.click();
      })()`}, tab.sessionId);
      if (download.exceptionDetails) throw new Error('Synthetic download did not start.');
      let content;
      for (let attempt = 0; attempt < 30 && !stopped; attempt++) {
        try { content = await readFile(join(directory, 'sample.qfx'), 'utf8'); break; }
        catch (error) { if (error.code !== 'ENOENT') throw error; }
        await pause(100);
      }
      if (content !== sample) throw new Error('Synthetic download did not match the expected statement.');
      const { parseTransactionImport } = await import('../server-dist/transaction-import.js');
      const result = parseTransactionImport('sample.qfx', content, 'USD', undefined, { mask:'1234' });
      if (result.errors.length || result.total !== 1 || result.transactions[0]?.amount !== 12.34) {
        throw new Error('Finance did not parse the expected synthetic transaction.');
      }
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
    const sampleQfx = process.argv[2] === '--sample-qfx';
    await checkBrowser(process.argv[sampleQfx ? 3 : 2] ?? '/usr/bin/chromium', sampleQfx);
    console.log(sampleQfx ? 'PASS: unprivileged Chromium downloaded and parsed one synthetic transaction.' :
      'PASS: unprivileged Chromium reports namespace and seccomp isolation.');
  } catch (error) {
    console.error(`FAIL: ${error.message}`);
    process.exitCode = 1;
  }
}
