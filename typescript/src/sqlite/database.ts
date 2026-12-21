import { specMessage, type CommandContext } from '../command.js';
import { ShellError, VirtualFileSystem } from '../vfs.js';
import { Engine, type Prepared } from './engine.js';
import { SqlError, toText, type Value } from './values.js';

/**
 * One connection whose databases are machine files held in memory: each file is read when it is opened and written back
 * when the connection closes, only if it changed. The rules are C#'s (src/Topwater.Sqlite/SqliteDatabase.cs, docs/sqlite.md).
 */

const TICKS = 2000; // steps between looks at the clock

export const quoteIdentifier = (name: string) => `"${name.replaceAll('"', '""')}"`;
const same = (a: Uint8Array | null, b: Uint8Array | null) => a === null || b === null ? a === b : a.length === b.length && a.every((v, i) => v === b[i]);
const lower = (s: string) => s.toLowerCase();

/** What a connection needs of a command. */
export type Host = Pick<CommandContext, 'fs' | 'resolvePath' | 'stderr' | 'shell' | 'remainingMs'>;
export interface Memory { maxMemoryMb: number; budget: { used: number } }

interface DbFile { schema: string; path: string; original: Uint8Array | null; readOnly: boolean } // original: null when the file did not exist

export class SqliteDatabase {
  readonly engine: Engine;
  private files: DbFile[] = [];
  private closed = false;
  private steps = 0;

  private constructor(private readonly host: Host, memory: Memory, private readonly readOnly: boolean) {
    this.engine = new Engine({ tick: n => { if ((this.steps += n) >= TICKS) { this.steps = 0; this.check(); } }, maxMemory: memory.maxMemoryMb * 1024 * 1024, budget: memory.budget, maxLength: host.shell.options.maxStringBytes });
  }

  /** Opens `file`, a machine path, or a database only in memory (null, '' or ':memory:'). Gives an error message when it can't. */
  static open(host: Host, memory: Memory, file: string | null, readOnly: boolean): SqliteDatabase | string {
    const db = new SqliteDatabase(host, memory, readOnly);
    let error: string | null = null, ok = false;
    try { if (file !== null && file !== '' && file !== ':memory:') error = db.load('main', file, readOnly); ok = error === null; } finally { if (!ok) db.close(false); }
    return error ?? db;
  }

  /** Stops the query when the call's time is up. */
  check(): void { if (this.host.remainingMs() <= 0) throw new SqlError(specMessage('sqlite3', 'timeLimit'), 9); }

  // ---------- statements ----------

  prepare(sql: string, at = 0): Prepared | null { return this.engine.prepare(sql, at); }
  /** The rows of a query of the command's own, as text. */
  query(sql: string, ...values: Value[]): (string | null)[][] { return this.engine.query(sql, ...values).map(r => r.map(v => v === null ? null : toText(v))); }

  /** Runs a statement; a file that DETACH drops is saved first. */
  *run(p: Prepared): Generator<Value[]> {
    const { statement: s } = p, file = s.k === 'detach' ? this.fileOf(s.schema) : undefined;
    if (file && this.settled) this.save(file);
    yield* p.rows();
    if (file) this.files = this.files.filter(f => f !== file);
  }

  // ---------- files ----------

  schemas(): string[] { return this.engine.databases.filter((d, i) => i !== 1 || d.items.length > 0).map(d => d.name); }
  private fileOf(schema: string) { return this.files.find(f => lower(f.schema) === lower(schema)); }
  pathOf(schema: string): string | null { return this.fileOf(schema)?.path ?? null; }
  isReadOnly(schema: string): boolean { return this.fileOf(schema)?.readOnly === true; }
  /** Whether no transaction is open. */
  get settled(): boolean { return this.engine.settled; }

  /** Attaches a machine file. Returns the error, or null. */
  attach(file: string, schema: string): string | null { return this.load(schema, file, this.readOnly); }

  private load(schema: string, file: string, readOnly: boolean): string | null {
    const { fs } = this.host, path = this.host.resolvePath(file), unable = specMessage('sqlite3', 'cannotOpenDatabase', { file });
    let bytes: Uint8Array | null = null;
    try {
      if (fs.isDirectory(path)) return unable;
      if (fs.exists(path)) { bytes = fs.readBytes(path); readOnly ||= !fs.canWrite(path); } else {
        const parent = VirtualFileSystem.getParent(path);
        if (readOnly || !fs.isDirectory(parent) || !fs.canWrite(parent)) return unable;
      }
    } catch (e) { if (e instanceof ShellError) return unable; throw e; }
    this.engine.attach(schema, path, bytes, readOnly);
    this.files.push({ schema, path, original: bytes, readOnly });
    return null;
  }

  /** A schema's database as a file; empty when nothing was ever made in it. */
  serialize(schema: string): Uint8Array { return this.engine.database(schema).save(this.engine.limits.maxMemory); }

  /** Writes changed files back now (before `.shell`), unless a transaction is open. */
  saveAll(): void { if (this.settled) for (const f of this.files) this.save(f); }

  /** Loads the files again that changed in the machine meanwhile (after `.shell`). */
  reloadChanged(): void {
    if (!this.settled) return;
    for (const f of [...this.files]) {
      const now = this.host.fs.isFile(f.path) ? this.host.fs.readBytes(f.path) : null;
      if (now === null || same(now, f.original)) continue; // gone: keep what this connection has
      this.files = this.files.filter(o => o !== f);
      if (f.schema !== 'main') this.engine.detach(f.schema);
      this.load(f.schema, f.path, f.readOnly);
    }
  }

  private save(f: DbFile): void {
    const { fs, stderr } = this.host, database = this.engine.databases.find(d => lower(d.name) === lower(f.schema))!;
    if (f.readOnly || (f.original !== null && !database.dirty)) return;
    const failed = (reason: string) => stderr.write(specMessage('sqlite3', 'writeFailed', { file: f.path, reason }) + '\n');
    try {
      const now = this.serialize(f.schema), current = fs.isFile(f.path) ? fs.readBytes(f.path) : null;
      if (!same(current, f.original)) { stderr.write(specMessage('sqlite3', 'changedMeanwhile', { file: f.path }) + '\n'); return; }
      fs.writeBytes(f.path, now);
      f.original = now;
      database.dirty = false;
    } catch (e) {
      if (!(e instanceof ShellError || e instanceof SqlError)) throw e;
      failed(e.message);
    }
  }

  /** Rolls back an unfinished transaction, saves the changed files unless told not to, and lets the memory go. */
  close(save = true): void {
    if (this.closed) return;
    this.closed = true;
    try {
      if (!save) return;
      if (!this.settled) this.engine.rollback();
      for (const f of this.files) this.save(f);
    } finally { this.engine.close(); }
  }
}
