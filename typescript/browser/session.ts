// The page's handle on a shell running in a Web Worker. A JavaScript call can't be interrupted from inside (one
// catastrophic regex, one long synchronous loop), so if a call outlives its time limit plus a grace period the page
// terminates the worker and starts a new one from the snapshot taken after the last finished call.
import type { FromWorker, InitOptions, LibraryTree, PutResult, Snapshot, ToWorker } from './protocol.js';

export interface RunResult {
  stdout: string;
  stderr: string;
  exitCode: number;
  /** A bracketed note when a limit ended the call, e.g. "[stopped: ...]". */
  trailer?: string;
  /** True when the page had to terminate the worker. */
  hardStopped?: boolean;
}

export interface SessionOptions {
  /** URL of the bundled worker script (worker.js). */
  workerUrl: string | URL;
  /** Shell options (limits, user, hostname); maxCallDurationMs also sets when the page steps in. */
  shell?: InitOptions;
  /** Files to create in a new session: [absolute path, text or bytes]. */
  seed?: [string, string | Uint8Array][];
  /** How long past maxCallDurationMs the page waits before terminating the worker. Default 2000 ms. */
  graceMs?: number;
  /** Start from a whole machine in the snapshot zip format (a recording's turn, a saved shell) instead of `seed`. */
  snapshotZip?: Uint8Array;
  /** Start from the snapshot an earlier session's `onSnapshot` gave, instead of `seed`. */
  snapshot?: Snapshot;
  /** A store kept in memory and mounted live at `path`, in place of a real one. */
  library?: { path: string; tree: LibraryTree };
  /** Called with the library after every call (and at the start). */
  onLibrary?: (tree: LibraryTree) => void;
  /** Called after every call (and at the start) with the machine as it is now, or null when it is too big to copy. */
  onSnapshot?: (snapshot: Snapshot | null) => void;
  /** Called when a command in the shell runs `download FILE`. */
  onDownload?: (name: string, data: Uint8Array) => void;
  /** Called when a command in the shell runs `upload` or `upload --folder`: show the person a file picker. */
  onUpload?: (folder: boolean) => void;
}

interface Pending { resolve: (v: unknown) => void; onOutput?: (text: string, stream: 'stdout' | 'stderr') => void }

export class TopwaterSession {
  user = 'agent';
  hostname = 'topwater';
  home = '/home/agent';
  cwd = '/home/agent';
  private worker!: Worker;
  private snapshot: Snapshot | null = null;
  private library?: LibraryTree;
  private nextId = 1;
  private readonly pending = new Map<number, Pending>();
  private queue: Promise<unknown> = Promise.resolve();

  constructor(private readonly options: SessionOptions) {}

  /** Starts the worker; resolves once the shell is ready. */
  start(): Promise<void> { return this.spawn(this.options.snapshot); }

  /** Runs one command line. Calls run one at a time, in order. */
  run(command: string, onOutput?: (text: string, stream: 'stdout' | 'stderr') => void): Promise<RunResult> {
    return this.enqueue(() => this.runNow(command, onOutput));
  }

  /** Writes files under the home directory as the agent (binary-safe, making folders as needed); one result per file. */
  put(files: [name: string, data: Uint8Array][]): Promise<PutResult[]> {
    return this.enqueue(async () => {
      const id = this.nextId++;
      return (await this.request<{ results: PutResult[] }>(id, { t: 'put', id, files })).results;
    });
  }

  /** The worker is killed; the session ends. */
  dispose() { this.worker?.terminate(); }

  private enqueue<T>(fn: () => Promise<T>): Promise<T> {
    const p = this.queue.then(fn);
    this.queue = p.catch(() => undefined);
    return p;
  }

  private request<T>(id: number, msg: ToWorker, onOutput?: Pending['onOutput']): Promise<T> {
    return new Promise<T>(resolve => {
      this.pending.set(id, { resolve: resolve as (v: unknown) => void, onOutput });
      this.worker.postMessage(msg);
    });
  }

  private async runNow(command: string, onOutput?: Pending['onOutput']): Promise<RunResult> {
    const id = this.nextId++;
    const limit = this.options.shell?.maxCallDurationMs ?? 120_000;
    let streamed = '', streamedErr = '';
    let timer: ReturnType<typeof setTimeout> | undefined;
    const stopped = new Promise<RunResult>(resolve => {
      timer = setTimeout(() => resolve({ stdout: streamed, stderr: streamedErr, exitCode: 124, hardStopped: true, trailer: '' }), limit + (this.options.graceMs ?? 2000));
    });
    const done = this.request<RunResult>(id, { t: 'run', id, command }, (text, stream) => { if (stream === 'stdout') streamed += text; else streamedErr += text; onOutput?.(text, stream); });
    const result = await Promise.race([done, stopped]);
    clearTimeout(timer);
    if (!result.hardStopped) return result;
    this.pending.delete(id);
    this.worker.terminate();
    const restored = this.snapshot !== null;
    await this.spawn(this.snapshot ?? undefined);
    result.trailer = restored
      ? `[stopped: this call ran past the ${Math.round(limit / 1000)} s time limit and could not be interrupted, so the page restarted the shell; files and variables are as they were before this call]`
      : '[stopped: this call ran past the time limit and could not be interrupted, so the page restarted the shell; the session was reset]';
    return result;
  }

  private spawn(snapshot: Snapshot | undefined): Promise<void> {
    this.worker = new Worker(this.options.workerUrl, { type: 'module' });
    this.snapshot = null;
    return new Promise(resolve => {
      this.worker.onmessage = (e: MessageEvent<FromWorker>) => {
        const m = e.data;
        switch (m.t) {
          case 'ready': ({ user: this.user, hostname: this.hostname, home: this.home, cwd: this.cwd } = m); resolve(); break;
          case 'snapshot': this.snapshot = m.snapshot; this.options.onSnapshot?.(m.snapshot); break;
          case 'download': this.options.onDownload?.(m.name, m.data); break;
          case 'library': this.library = m.tree; this.options.onLibrary?.(m.tree); break;
          case 'upload': this.options.onUpload?.(m.folder); break;
          case 'out': this.pending.get(m.id)?.onOutput?.(m.text, m.stream); break;
          case 'done': this.cwd = m.cwd; this.settle(m.id, m); break;
          case 'put': this.settle(m.id, m); break;
        }
      };
      const options = this.options.shell ?? {}, snapshotZip = this.options.snapshotZip?.slice();
      const init: Extract<ToWorker, { t: 'init' }> = snapshot ? { t: 'init', options, snapshot, snapshotZip } : { t: 'init', options, seed: this.options.seed, snapshotZip };
      // after a hard stop the library is as the last finished call left it
      if (this.options.library) init.library = { path: this.options.library.path, tree: this.library ?? this.options.library.tree };
      this.worker.postMessage(init);
    });
  }

  private settle(id: number, value: unknown) {
    const p = this.pending.get(id);
    this.pending.delete(id);
    p?.resolve(value);
  }
}
