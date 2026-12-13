// tpwtr.com/~: one machine per browser. It runs in this tab and is saved in IndexedDB after every call, so an agent that
// drives a browser finds its files again. There is no server: nothing leaves the browser.
import type { PutResult, Snapshot } from '../protocol.js';
import { TopwaterSession, type RunResult } from '../session.js';
import { save, terminal, transfers } from './terminal.js';

const status = document.getElementById('saved')!, resetBtn = document.getElementById('reset')!;

// ---- one record in IndexedDB: the machine ----
const db = new Promise<IDBDatabase>((resolve, reject) => {
  const r = indexedDB.open('topwater', 1);
  r.onupgradeneeded = () => r.result.createObjectStore('machines');
  r.onsuccess = () => resolve(r.result);
  r.onerror = () => reject(r.error);
});
async function store<T>(mode: IDBTransactionMode, act: (s: IDBObjectStore) => IDBRequest<T>): Promise<T> {
  const t = (await db).transaction('machines', mode), r = act(t.objectStore('machines'));
  return new Promise((resolve, reject) => { t.oncomplete = () => resolve(r.result); t.onerror = t.onabort = () => reject(t.error); });
}

async function open() {
  let saved: Snapshot | undefined, works = true;
  try { saved = await store<Snapshot | undefined>('readonly', s => s.get('~')); } catch { works = false; } // private windows may refuse storage

  let erased = false, settle = () => {};
  let written = new Promise<void>(r => { settle = r; });
  const session = new TopwaterSession({
    workerUrl: new URL('worker.js', import.meta.url),
    // under the 32 MB a snapshot may hold, so a machine that works can always be saved
    shell: { maxCallDurationMs: 30_000, maxFileSystemBytes: 24 << 20 },
    snapshot: saved,
    onDownload: save,
    onUpload: folder => io.pick(folder),
    onSnapshot: async snapshot => {
      const done = settle;
      if (!erased) {
        try {
          if (!works || !snapshot) throw new Error();
          await store('readwrite', s => s.put(snapshot, '~'));
          status.textContent = 'Saved in this browser';
        } catch { status.textContent = 'Not saved: this machine is gone when the tab closes'; }
      }
      done();
    },
  });
  const ui = terminal(session, document.getElementById('window')!), io = transfers(session, ui);

  let queue: Promise<unknown> = Promise.resolve();
  const busy = () => document.getElementById('term')!.dataset.busy === 'true';
  /** Runs `act` when nothing else does, and waits until the machine it leaves is saved (`act` says if it changed it). */
  function inTurn<T>(act: () => Promise<T | undefined>): Promise<T | undefined> {
    const p = queue.then(async () => {
      while (busy()) await new Promise(f => setTimeout(f, 20)); // something typed in the terminal is still running
      written = new Promise(f => { settle = f; });
      const r = await act();
      if (r) await written;
      return r;
    });
    queue = p.catch(() => undefined);
    return p;
  }
  // an empty line, or `clear`, runs nothing
  const run = async (command: string): Promise<RunResult> => await inTurn(() => ui.runCommand(command)) ?? { stdout: '', stderr: '', exitCode: 0 };
  async function upload(files: Record<string, string | BlobPart>): Promise<PutResult[]> {
    const list = Object.entries(files).map(([name, data]): [string, Blob] => [name, new Blob([data])]);
    let refused: PutResult[] = []; // when none was written there is nothing to wait for
    return await inTurn(async () => { const r = await io.upload(list); if (r.some(x => x.path)) return r; refused = r; return undefined; }) ?? refused;
  }
  const download = (path: string) => run(`download '${path.replace(/'/g, `'\\''`)}'`);
  async function reset() {
    erased = true;
    session.dispose();
    if (works) await store('readwrite', s => s.delete('~'));
    location.reload();
  }
  (window as unknown as { topwater: object }).topwater = { run, upload, download, reset };

  // two clicks rather than a dialog, which would freeze an agent's browser
  resetBtn.addEventListener('click', () => {
    if (resetBtn.dataset.sure) { void reset(); return; }
    resetBtn.dataset.sure = 'yes'; resetBtn.textContent = 'Erase everything?';
    setTimeout(() => { delete resetBtn.dataset.sure; resetBtn.textContent = 'Start over'; }, 4000);
  });

  ui.line(saved ? 'Welcome back. This is your machine, as you left it.' : 'This is a new machine, and it is yours. Type `help` to see what it can do, `upload` to bring files in, `download` to take them out.', 'dim');
  await session.start();
  ui.refreshPrompt(); ui.setBusy(false); ui.input.focus();
}

// one tab at a time: two would overwrite each other's files
void navigator.locks.request('topwater-machine', { ifAvailable: true }, async lock => {
  if (lock) { await open(); await new Promise(() => {}); }
}).then(() => {
  status.textContent = 'Open in another tab. Close that one to use your machine here.';
  return navigator.locks.request('topwater-machine', async () => { await open(); await new Promise(() => {}); });
}).catch(e => { status.textContent = `Could not start: ${(e as Error).message}`; });
