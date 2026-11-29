interface DownloadEntry {
  kind: string;
  name: string;
  getFile(): Promise<File>;
}

interface DownloadFolder {
  values(): AsyncIterable<DownloadEntry>;
}

type FolderPicker = (options: { mode: 'read'; startIn: 'downloads' }) => Promise<DownloadFolder>;
const timeoutMs = 10 * 60_000;
const intervalMs = 1000;
const fileStamp = (file: File) => `${file.lastModified}:${file.size}`;

export function initializeAllyDownload(
  dialog: HTMLDialogElement,
  mask: string | null,
  readFile: (file: File) => Promise<string>,
  canStage: () => boolean,
  stageFile: (file: File) => void,
  signal?: AbortSignal,
): () => void {
  const panel = dialog.querySelector?.<HTMLElement>('#ally-download');
  const start = panel?.querySelector<HTMLButtonElement>('#ally-download-start');
  const stop = panel?.querySelector<HTMLButtonElement>('#ally-download-stop');
  const status = panel?.querySelector<HTMLElement>('#ally-download-status');
  if (!panel || !start || !stop || !status || !mask || !/^\d{4}$/.test(mask) || !window.isSecureContext) return () => {};
  const picker = (window as Window & { showDirectoryPicker?: FolderPicker }).showDirectoryPicker;
  if (!picker) return () => {};
  panel.hidden = false;
  let cancelRun: (() => void) | undefined;
  const clear = () => {
    cancelRun?.();
    status.textContent = '';
  };
  dialog.addEventListener('close', clear);
  signal?.addEventListener('abort', clear, { once: true });
  stop.addEventListener('click', clear);

  start.addEventListener('click', async () => {
    if (!canStage() || cancelRun) return;
    let timer: number | undefined;
    let stopped = false;
    const active = () => !stopped && canStage();
    const finish = (message = '') => {
      if (stopped) return;
      stopped = true;
      clearTimeout(timer);
      window.removeEventListener('focus', onFocus);
      cancelRun = undefined;
      start.disabled = false;
      stop.hidden = true;
      status.textContent = message;
    };
    let scan: (() => Promise<void>) | undefined;
    const onFocus = () => { void scan?.(); };
    cancelRun = finish;
    start.disabled = true;
    stop.hidden = false;
    status.textContent = 'Choose the folder where your browser will save the Ally QFX.';
    try {
      const folder = await picker.call(window, { mode: 'read', startIn: 'downloads' });
      if (!active()) { finish(); return; }
      const previous = new Map<string, string>();
      for await (const entry of folder.values()) {
        if (!active()) { finish(); return; }
        if (entry.kind === 'file' && /\.qfx$/i.test(entry.name)) previous.set(entry.name, fileStamp(await entry.getFile()));
      }
      if (!active()) { finish(); return; }
      const expires = Date.now() + timeoutMs;
      let scanning = false;
      const findCandidate = async (): Promise<File | undefined> => {
        let candidate: File | undefined;
        for await (const entry of folder.values()) {
          if (!active()) return;
          if (entry.kind !== 'file' || !/\.qfx$/i.test(entry.name)) continue;
          const file = await entry.getFile();
          if (!active()) return;
          if (previous.get(entry.name) === fileStamp(file)) continue;
          if (candidate) { finish('More than one new QFX was found. Choose the intended file manually.'); return; }
          candidate = file;
        }
        return candidate;
      };
      status.textContent = 'Watching for a new QFX. Open Ally and download it to this folder.';
      scan = async () => {
        if (!active()) { finish(); return; }
        if (scanning) return;
        if (Date.now() >= expires) { finish('Folder watching stopped. Choose the file manually or watch for another export.'); return; }
        scanning = true;
        clearTimeout(timer);
        try {
          const file = await findCandidate();
          if (!active()) { finish(); return; }
          if (!file) return;
          if (file.size > 4 * 1024 * 1024) { finish('The new QFX exceeds 4 MB.'); return; }
          const text = await readFile(file);
          if (!active()) { finish(); return; }
          const source = text.replace(/<!--[\s\S]*?-->/g, '').replace(/<STMTTRN\s*>[\s\S]*?<\/STMTTRN\s*>/gi, '');
          const statements = [...source.matchAll(/<(STMTRS|CCSTMTRS)\s*>([\s\S]*?)<\/\1\s*>/gi)];
          const banks = [...(statements[0]?.[2] ?? '').matchAll(/<(BANKACCTFROM|CCACCTFROM)\s*>([\s\S]*?)<\/\1\s*>/gi)];
          const accounts = [...(banks[0]?.[2] ?? '').matchAll(/<ACCTID\s*>\s*([\dXx*]+)\s*(?=<|$)/gi)];
          if (!/<OFX\s*>[\s\S]*<\/OFX\s*>/i.test(source) || statements.length !== 1 ||
            statements[0][1].toUpperCase() !== 'STMTRS' || banks.length !== 1 || banks[0][1].toUpperCase() !== 'BANKACCTFROM' ||
            accounts.length !== 1 || !accounts[0][1].endsWith(mask)) {
            finish('The new QFX doesn’t identify this account. Download the correct file or choose it manually.');
            return;
          }
          const latest = await findCandidate();
          if (!active()) { finish(); return; }
          if (!latest || latest.name !== file.name || fileStamp(latest) !== fileStamp(file)) return;
          stageFile(file);
          finish();
          status.textContent = `Found ${file.name}. The last four digits match, but Finance cannot verify the full account. Nothing has been uploaded.`;
        } catch {
          finish('Could not read the new QFX. Choose the downloaded file manually.');
        } finally {
          scanning = false;
          if (active()) timer = window.setTimeout(() => { void scan?.(); }, intervalMs);
        }
      };
      window.addEventListener('focus', onFocus);
      void scan();
    } catch (cause) {
      finish(cause instanceof DOMException && cause.name === 'AbortError' ? '' :
        'Could not open this folder. Try a dedicated download folder, or choose the file manually.');
    }
  });
  return clear;
}
