import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";

interface BrowserRuntimeCheckOptions {
  env?: NodeJS.ProcessEnv;
  probe?: string;
  log?: (message: string) => void;
  timeoutMs?: number;
}

export function startBrowserRuntimeCheck({
  env = process.env,
  probe = fileURLToPath(new URL("../scripts/browser-sandbox.mjs", import.meta.url)),
  log = console.info,
  timeoutMs = 20_000,
}: BrowserRuntimeCheckOptions = {}): { completed: Promise<void>; stop: () => void } {
  if (env.FINANCE_BROWSER_CHECK !== "1" || process.platform !== "linux") return { completed: Promise.resolve(), stop: () => {} };
  let stopping = false;
  let finished = false;
  log("[finance browser] Checking Chromium sandbox.");
  const child = spawn(process.execPath, [probe], {
    ...(process.getuid?.() === 0 ? { uid: 1000, gid: 1000 } : {}),
    env: { PATH: "/usr/local/bin:/usr/bin:/bin", HOME: "/tmp", TMPDIR: "/tmp" },
    stdio: "ignore",
    detached: true,
  });
  const killGroup = () => {
    if (!child.pid) return;
    try { process.kill(-child.pid, "SIGKILL"); }
    catch (error) { if ((error as NodeJS.ErrnoException).code !== "ESRCH") throw error; }
  };
  let timedOut = false;
  const timer = setTimeout(() => { timedOut = true; killGroup(); }, timeoutMs);
  const completed = new Promise<void>(resolve => {
    const finish = (success: boolean) => {
      if (finished) return;
      finished = true;
      clearTimeout(timer);
      killGroup();
      if (!stopping) {
        log(!success || timedOut ? "[finance browser] FAIL: Chromium sandbox not verified. Bank browser unavailable." :
          "[finance browser] PASS: Chromium sandbox verified. No bank was contacted.");
      }
      resolve();
    };
    child.once("error", () => finish(false));
    child.once("exit", code => finish(code === 0));
  });
  return { completed, stop: () => { if (!finished) { stopping = true; killGroup(); } } };
}
