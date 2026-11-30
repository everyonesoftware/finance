import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { execFileSync, spawn } from 'node:child_process';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { createServer, request } from 'node:http';
import { createServer as createTlsServer } from 'node:https';
import { setDefaultCACertificates } from 'node:tls';
import { createServer as reserveServer } from 'node:net';
import { DatabaseSync } from 'node:sqlite';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { once } from 'node:events';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const dir = await mkdtemp(join(tmpdir(), 'finance-winui-'));
const reserve = reserveServer().listen(0, '127.0.0.1');
await once(reserve, 'listening');
const port = reserve.address().port;
await new Promise(resolve => reserve.close(resolve));
const backend = `http://127.0.0.1:${port}`;
const certFile = join(dir, 'localhost.pem');
const keyFile = join(dir, 'localhost.key');
execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
  '-subj', '/CN=Finance Windows fixture', '-addext', 'subjectAltName=IP:127.0.0.1', '-keyout', keyFile, '-out', certFile], { stdio: 'ignore' });
const cert = await readFile(certFile);
setDefaultCACertificates([cert.toString()]);
let identityChecks = 0;
let cacheableIdentityChecks = 0;
const tls = createTlsServer({ key: await readFile(keyFile), cert }, (req, res) => {
  const destination = new URL(req.url, backend);
  if (destination.pathname === '/api/auth/get-session' && req.headers.cookie) {
    identityChecks++;
    if (destination.searchParams.get('disableCookieCache') !== 'true') cacheableIdentityChecks++;
  }
  const upstream = request(destination, { method: req.method, headers: req.headers }, reply => {
    res.writeHead(reply.statusCode, reply.headers);
    reply.pipe(res);
  });
  upstream.on('error', () => res.destroy());
  req.pipe(upstream);
}).listen(0, '127.0.0.1');
await once(tls, 'listening');
const origin = `https://127.0.0.1:${tls.address().port}`;
const password = randomBytes(24).toString('hex');
const database = join(dir, 'fixture.sqlite');
const secret = randomBytes(32).toString('hex');
let server;
async function start(publicOrigin = origin) {
  server = spawn(process.execPath, ['--import', 'tsx', 'server/index.ts'], {
    cwd: root, stdio: 'inherit', env: { ...process.env, PORT: String(port), ORIGIN_URL: publicOrigin,
      DATABASE_PATH: database, BETTER_AUTH_SECRET: secret },
  });
  let ready = false;
  for (let attempt = 0; attempt < 80; attempt++) {
    if (server.exitCode !== null) break;
    if (await fetch(`${publicOrigin}/api/health`, { signal: AbortSignal.timeout(500) }).then(res => res.ok, () => false)) {
      ready = true;
      break;
    }
    await delay(125);
  }
  assert.ok(ready, 'disposable Finance server did not start');
}
async function stop() {
  if (!server || server.exitCode !== null || server.signalCode !== null) return;
  const stopped = once(server, 'close');
  server.kill();
  await stopped;
}

let leakedRequests = 0;
const control = createServer(async (req, res) => {
  try {
    const path = req.url;
    if (req.headers.cookie || req.method !== 'POST' || !['/age', '/expire', '/shorten', '/offline', '/online', '/block-delete', '/allow-delete'].includes(path)) {
      leakedRequests++;
      res.writeHead(400).end();
      return;
    }
    if (path === '/offline') await stop();
    else if (path === '/online') await start();
    else {
      const chunks = [];
      for await (const chunk of req) chunks.push(chunk);
      const id = Buffer.concat(chunks).toString('utf8');
      using db = new DatabaseSync(database);
      if (path === '/block-delete') db.exec('CREATE TRIGGER block_delete BEFORE DELETE ON session BEGIN SELECT RAISE(IGNORE); END');
      else if (path === '/allow-delete') db.exec('DROP TRIGGER block_delete');
      else {
        const seconds = path === '/age' ? 86400 : path === '/shorten' ? 7 * 86400 - 7200 : -60;
        const changed = db.prepare('UPDATE session SET expires_at = unixepoch() + ? WHERE id = ?').run(seconds, id);
        assert.equal(changed.changes, 1);
      }
    }
    res.writeHead(204).end();
  } catch { res.writeHead(500).end(); }
}).listen(0, '127.0.0.1');
try {
  await once(control, 'listening');
  await start();
  async function post(path, body, cookie) {
    const response = await fetch(`${origin}${path}`, { method: 'POST', redirect: 'error',
      headers: { origin, 'content-type': 'application/json', ...(cookie ? { cookie } : {}) }, body: JSON.stringify(body) });
    assert.ok(response.ok, `${path} returned HTTP ${response.status}`);
    return response;
  }
  for (const username of ['nativeowner', 'nativeother']) {
    await post('/api/auth/sign-up/email', { email: `${username}@example.test`, name: username, username, password });
  }
  const login = await post('/api/auth/sign-in/username', { username: 'nativeowner', password });
  const cookie = login.headers.getSetCookie().map(line => line.split(';', 1)[0]).join('; ');
  await post('/api/accounts', { name: 'Imported checking', institutionName: 'Fixture bank', type: 'depository',
    subtype: 'checking', currencyCode: 'USD', currentBalance: 174.39, balanceDate: '2024-01-01' }, cookie);
  await post('/api/real-estate', { address: 'Fixture property', latitude: 0, longitude: 0, amount: 250000 }, cookie);
  const controlOrigin = `http://127.0.0.1:${control.address().port}`;
  async function check(...target) {
    const checks = spawn('dotnet', ['run', '--project', 'apps/windows/validation/ApiChecks.csproj', '--', ...target], {
      cwd: root, stdio: 'inherit', env: { ...process.env, SSL_CERT_FILE: certFile, FINANCE_FIXTURE_PASSWORD: password },
    });
    const [status] = await once(checks, 'close');
    assert.equal(status, 0, 'Windows Finance API checks failed');
  }
  if (!process.argv.includes('--insecure-restore')) {
    await check(origin, controlOrigin);
    assert.ok(identityChecks > 0, 'expected authenticated HTTPS identity reads');
    assert.equal(cacheableIdentityChecks, 0, 'HTTPS identity verification must bypass the server cookie cache');
  }
  await check('--insecure-restore', controlOrigin);
  assert.equal(leakedRequests, 0, 'durable restore issued a request to an unapproved endpoint');
  if (!process.argv.includes('--insecure-restore')) {
    await stop();
    await start(backend);
    await check('--interactive-http', backend);
  }
} finally {
  await new Promise(resolve => control.close(resolve));
  await new Promise(resolve => tls.close(resolve));
  await stop();
  await rm(dir, { recursive: true, force: true });
}
