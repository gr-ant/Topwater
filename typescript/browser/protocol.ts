// Messages between the page (session.ts) and the Web Worker that runs the shell (worker.ts).
import type { ShellOptions } from '../src/index.js';

/** Files, modes and shell variables: enough to start a fresh worker where the last finished call left off. */
export interface Snapshot {
  /** [path, 'd' | 'f', mode, owner, mtime, bytes (files only)], parents before children. */
  entries: [string, 'd' | 'f', number, string, number, Uint8Array?][];
  cwd: string;
  env: [string, string][];
  aliases: [string, string][];
  /** Function definitions as bash source (`name () { ...; }`). */
  functions: string[];
  history: string[];
}

export interface InitOptions extends Partial<Omit<ShellOptions, 'fileSystem'>> {}

/** Every path in a mounted library and its content (null: a folder), parents before children. */
export type LibraryTree = Record<string, Uint8Array | null>;

/** What became of one file: where it is now, or why it isn't. */
export interface PutResult { name: string; path?: string; error?: string }

export type ToWorker =
  | { t: 'init'; options: InitOptions; seed?: [path: string, content: string | Uint8Array][]; snapshot?: Snapshot;
      /** files to show at `path` as a live mount, kept in memory: a stand-in for SharePoint and the like */
      library?: { path: string; tree: LibraryTree };
      /** a whole machine as a .topwater file (docs/snapshots-and-recordings.md) to start from; `snapshot` then applies on top */
      snapshotZip?: Uint8Array }
  | { t: 'run'; id: number; command: string }
  /** names are paths under the home directory: `notes.txt`, `docs/plan.md` */
  | { t: 'put'; id: number; files: [name: string, data: Uint8Array][] };

export type FromWorker =
  | { t: 'ready'; user: string; hostname: string; home: string; cwd: string }
  | { t: 'out'; id: number; text: string; stream: 'stdout' | 'stderr' }
  | { t: 'done'; id: number; stdout: string; stderr: string; exitCode: number; trailer?: string; cwd: string }
  | { t: 'put'; id: number; results: PutResult[] }
  | { t: 'upload'; folder: boolean }
  | { t: 'library'; tree: LibraryTree }
  | { t: 'download'; name: string; data: Uint8Array }
  | { t: 'snapshot'; snapshot: Snapshot | null };
