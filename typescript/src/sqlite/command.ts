import { specMessage, specOf, type CommandContext, type Writer } from '../command.js';
import { ShellError } from '../vfs.js';
import { SqliteDatabase, quoteIdentifier, type Memory } from './database.js';
import { Output, columns, literal, maybeQuote, unescape } from './output.js';
import { isComplete } from './parse.js';
import { RecordReader } from './records.js';
import { SqlError, type Value } from './values.js';

/**
 * The `sqlite3` command: the shell's options, SQL arguments, input with dot-commands and output modes, over a
 * SqliteDatabase. Follows the C# one (src/Topwater.Sqlite), and so the sqlite3 3.45.1 shell on Ubuntu 24.04
 * (tests/corpus/sqlite3.jsonl). What would reach the host goes through the machine (files, .shell) or is refused (.load).
 */

const NOMEM = 7, TIME = 9, CANTOPEN = 14, MAX_COLUMNS = 2000;
const MAX_READ_DEPTH = 20, MAX_COLUMN_NAME = 4096; // characters: a longer first-row field is not a name
const IMPORT_USAGE = '.import ?--csv? ?--skip N? ?--schema S? FILE TABLE';
// name, and how many letters of it are enough (.header works)
const DOTS: [string, number][] = [['backup', 3], ['bail', 3], ['databases', 2], ['dump', 2], ['echo', 2], ['exit', 2], ['headers', 3], ['help', 3], ['import', 2], ['indexes', 3], ['indices', 3],
  ['load', 2], ['mode', 2], ['nullvalue', 2], ['once', 2], ['open', 2], ['output', 2], ['print', 2], ['quit', 1], ['read', 2], ['save', 2], ['schema', 2], ['separator', 3], ['shell', 2], ['system', 2], ['tables', 2]];
const ATTACH = /^ATTACH\s+(?:DATABASE\s+)?'((?:[^']|'')*)'\s+AS\s+("(?:[^"]|"")+"|\[[^\]]+\]|`(?:[^`]|``)+`|[A-Za-z_][A-Za-z0-9_$]*)\s*(?:;|$)/i;

const msg = (key: string, values: Record<string, string> = {}) => specMessage('sqlite3', key, values);
const isBlank = (line: string) => { const t = line.trim(); return t === '' || t.startsWith('--'); };
const unquote = (s: string) => s[0] === '"' ? s.slice(1, -1).replaceAll('""', '"') : s[0] === '`' ? s.slice(1, -1).replaceAll('``', '`') : s[0] === '[' ? s.slice(1, -1) : s;
const boolean = (s: string) => /^(on|yes|true|1)$/i.test(s) ? true : /^(off|no|false|0)$/i.test(s) ? false : null;
// a table whose stored name is quoted is shown with IF NOT EXISTS, as the shell does, so a dump can be replayed
const schemaText = (sql: string) => /^CREATE TABLE ['"]/.test(sql) ? 'CREATE TABLE IF NOT EXISTS ' + sql.slice(13) : sql;

/** Splits a dot-command into words: 'single' quotes keep text as it is, "double" quotes take backslash escapes. */
function tokenize(s: string): string[] {
  return Array.from(s.matchAll(/'([^']*)'?|"((?:\\[^]|[^"\\])*)"?|(\S+)/g), m => m[1] ?? (m[2] !== undefined ? unescape(m[2]) : m[3]));
}

/** Collects output for a machine file and writes it there a megabyte at a time. */
class MachineFile implements Writer {
  private text = '';
  constructor(private readonly ctx: CommandContext, private readonly path: string) {}
  write(text: string): void { if ((this.text += text).length >= 1 << 20) this.flush(); }
  flush(): void { const t = this.text; this.text = ''; if (t) this.ctx.fs.appendText(this.path, t); }
}

export class SqliteCommand {
  private readonly out = new Output();
  private db!: SqliteDatabase;
  private bail = false;
  private echo = false;
  private quit = false;
  private failed = false;
  private exitCode: number | null = null;
  private argCode = 1;
  private readDepth = 0;
  private file: MachineFile | null = null;
  private once = 0; // .once: dot-commands left before the file closes (in input, the next SQL closes it)

  private constructor(private readonly ctx: CommandContext, private readonly memory: Memory) {}

  static async run(ctx: CommandContext, memory: Memory): Promise<number> {
    const command = new SqliteCommand(ctx, memory);
    let save = true;
    try { return await command.main(); } catch (e) {
      if (!(e instanceof SqlError || e instanceof RangeError)) throw e;
      if (e instanceof RangeError) save = false; // the engine itself broke down (its stack ran out): nothing it holds can be trusted
      ctx.checkTime();
      command.error(msg('dotError', { message: command.reason(e) }));
      return 1;
    } finally { command.shutdown(save); }
  }

  /** An error in words for the agent. */
  private reason(e: Error): string { return e instanceof SqlError ? e.code === NOMEM ? msg('memoryLimit', { limit: String(this.memory.maxMemoryMb) }) : e.message : 'the SQL is nested too deeply'; }

  private get writer(): Writer { return this.file ?? this.ctx.stdout; }
  private error(text: string): void { this.ctx.stderr.write(text + '\n'); }
  private fail(key: string, values: Record<string, string> = {}): false { this.error(msg(key, values)); return false; }

  private async main(): Promise<number> {
    const { args } = this.ctx, sql: string[] = [], first: string[] = [];
    let file: string | null = null, readOnly = false, done = false;
    for (let i = 0; i < args.length; i++) {
      const a = args[i];
      if (!done && a === '--') { done = true; continue; }
      if (done || a.length < 2 || a[0] !== '-') { if (file === null) file = a; else sql.push(a); continue; }
      const o = a.startsWith('--') ? a.slice(1) : a;
      switch (o) {
        case '-bail': this.bail = true; break;
        case '-batch': case '-interactive': break;
        case '-echo': this.echo = true; break;
        case '-readonly': readOnly = true; break;
        case '-header': this.out.setHeaders(true); break;
        case '-noheader': this.out.setHeaders(false); break;
        case '-cmd': case '-newline': case '-nullvalue': case '-separator': {
          if (i + 1 >= args.length) { this.fail('missingArgument', { option: o }); return 1; }
          const v = args[++i];
          if (o === '-cmd') first.push(v); else if (o === '-newline') this.out.rowSeparator = v; else if (o === '-nullvalue') this.out.nullValue = v; else this.out.columnSeparator = v;
          break;
        }
        case '-version': return this.version();
        case '-help': this.ctx.stderr.write(specOf('sqlite3').help ?? ''); return 1;
        default: if (!/^-(box|column|csv|json|line|list|markdown|quote|table|tabs)$/.test(o)) { this.fail('unknownOption', { option: a }); return 1; } this.out.setMode(o.slice(1), false);
      }
    }
    if (!this.connect(file, readOnly)) return 1;
    for (const c of [...first, ...sql]) {
      if (!(c.startsWith('.') ? await this.dot(c) : this.runSql(c, 0, true))) return this.exitCode ?? this.argCode;
      if (this.quit) return this.exitCode ?? 0;
    }
    if (sql.length === 0) await this.process(this.ctx.stdinText);
    return this.exitCode ?? (this.failed ? 1 : 0);
  }

  private connect(file: string | null, readOnly: boolean): boolean {
    const db = SqliteDatabase.open(this.ctx, this.memory, file, readOnly);
    if (typeof db === 'string') { this.error(db); return false; }
    this.db = db;
    return true;
  }

  private version(): number {
    if (!this.connect(null, false)) return 1;
    this.ctx.stdout.write(this.db.query("SELECT sqlite_version() || ' ' || sqlite_source_id()")[0][0] + '\n');
    return 0;
  }

  private shutdown(save: boolean): void { try { this.closeFile(); } finally { this.db?.close(save); } }
  private closeFile(): void { const f = this.file; this.file = null; this.once = 0; f?.flush(); }

  // ---------- input ----------

  /** Reads input as the shell reads standard input and `.read` files: dot-commands on lines of their own, SQL gathered until it is complete. */
  private async process(text: string): Promise<boolean> {
    let ok = true, sql = '', start = 0;
    const lines = text.split('\n');
    if (text.endsWith('\n')) lines.pop();
    const chunk = () => { if (!this.runSql(sql, start, false)) { ok = false; this.failed = true; this.quit ||= this.bail; } sql = ''; };
    for (let i = 0; i < lines.length && !this.quit; i++) {
      const line = lines[i];
      if (i % 1000 === 0) this.ctx.checkTime();
      if (sql === '') {
        if (line.startsWith('.')) {
          if (this.echo) this.writer.write(line + '\n');
          if (!await this.dot(line)) { ok = false; this.failed = true; this.quit ||= this.bail; }
          continue;
        }
        if (line.startsWith('#') || isBlank(line)) continue;
        start = i + 1;
        sql = line;
      } else sql += '\n' + line;
      if (line.includes(';')) { this.ctx.checkTime(); if (isComplete(sql)) chunk(); }
    }
    if (sql !== '' && !this.quit) chunk();
    return ok;
  }

  /** Runs SQL and prints its results. `line`: where in the input it started; `argument`: it came from the command line, which words errors differently. */
  private runSql(sql: string, line: number, argument: boolean): boolean {
    if (this.echo) this.writer.write(sql + '\n');
    const { db } = this;
    try {
      for (let at = 0; ;) {
        while (/\s/.test(sql[at] ?? '')) at++;
        if (at >= sql.length) return true;
        // ATTACH 'file' goes through the machine
        const m = /^attach$/i.test(sql.slice(at, at + 6)) ? ATTACH.exec(sql.slice(at)) : null;
        let prepare = true;
        try {
          db.check();
          if (m && m[1] !== '' && m[1] !== ':memory:') {
            const failed = db.attach(m[1].replaceAll("''", "'"), unquote(m[2]));
            if (failed !== null) return this.sqlError(new SqlError(failed.replace(/^Error: /, ''), CANTOPEN), true, line, argument);
            at += m[0].length;
            continue;
          }
          const p = db.prepare(sql, at);
          if (!p) return true;
          // what is wrong with a change of the schema, SQLite finds when it prepares it
          prepare = ['table', 'index', 'view', 'trigger', 'drop', 'alter'].includes(p.statement.k);
          this.out.run(p.columns, db.run(p), this.writer, r => this.real(r), this.ctx.shell);
          at = p.next;
        } catch (e) {
          if (!(e instanceof SqlError)) throw e;
          return this.sqlError(e, prepare && e.code === 1, line, argument);
        }
      }
    } finally { if (this.once > 0 && !argument) this.closeFile(); }
  }

  private sqlError(e: SqlError, prepare: boolean, line: number, argument: boolean): false {
    this.stopIfOver(e);
    const message = this.reason(e), code = String(e.code), at = String(line);
    this.error(argument ? (prepare ? msg('prepareError', { message }) : msg('stepError', { message, code })) : prepare ? msg('parseError', { line: at, message }) : msg('runtimeError', { line: at, message, code }));
    this.argCode = prepare ? 1 : e.code;
    return false;
  }

  /** Ends the command when the call's time is up (the shell says so) or its memory is. */
  private stopIfOver(e: SqlError): void {
    this.ctx.checkTime();
    if (e.code === NOMEM || e.code === TIME) { this.quit = true; this.exitCode = 1; }
  }

  /** A REAL as quote and JSON modes print it: "2.0", "Inf", else with 20 significant digits. */
  private real(r: number): string {
    if (!Number.isFinite(r)) return r > 0 ? 'Inf' : '-Inf';
    if (Math.abs(r) < 9.2e18 && r === Math.floor(r)) return `${BigInt(r)}.0`;
    return this.db.query("SELECT printf('%!.20g', ?1)", r)[0][0]!;
  }

  // ---------- dot-commands ----------

  private async dot(line: string): Promise<boolean> {
    try { return await this.dotCommand(line); } catch (e) {
      if (!(e instanceof SqlError)) throw e;
      this.stopIfOver(e);
      return this.fail('dotError', { message: this.reason(e) });
    } finally {
      if (this.once > 0 && --this.once === 0) this.closeFile(); // the shell counts .once down after each dot-command, itself included
    }
  }

  private async dotCommand(line: string): Promise<boolean> {
    const args = tokenize(line.slice(1)), { out, writer } = this;
    if (args.length === 0) return true;
    const dot = DOTS.find(([name, least]) => args[0].length >= least && name.startsWith(args[0]))?.[0];
    const usage = (text: string) => this.fail('dotUsage', { usage: text });
    switch (dot) {
      case 'quit': this.quit = true; return true;
      case 'exit': this.quit = true; this.exitCode = /^[+-]?\d{1,9}$/.test(args[1] ?? '') ? Number(args[1]) : 0; return true;
      case 'headers': case 'bail': case 'echo': {
        if (args.length !== 2) return usage(`.${dot} on|off`);
        const on = boolean(args[1]);
        if (on === null) this.fail('notBoolean', { value: args[1] });
        if (dot === 'headers') out.setHeaders(on === true); else this[dot] = on === true;
        return true;
      }
      case 'mode':
        if (args.length === 1) { writer.write(`current output mode: ${out.mode}\n`); return true; }
        return out.setMode(args[1], true) || this.fail('badMode');
      case 'separator':
        if (args.length < 2 || args.length > 3) return usage('.separator COL ?ROW?');
        out.columnSeparator = unescape(args[1]);
        if (args.length === 3) out.rowSeparator = unescape(args[2]);
        return true;
      case 'nullvalue':
        if (args.length !== 2) return usage('.nullvalue STRING');
        out.nullValue = unescape(args[1]);
        return true;
      case 'print': writer.write(args.slice(1).join(' ') + '\n'); return true;
      case 'tables': case 'indexes': case 'indices': return this.names(dot === 'tables', args[1]);
      case 'schema': return this.schema(args[1]);
      case 'databases': writer.write(this.db.schemas().map(s => `${s}: ${this.db.pathOf(s) ?? '""'} ${this.db.isReadOnly(s) ? 'r/o' : 'r/w'}\n`).join('')); return true;
      case 'dump': return this.dump(args.slice(1));
      case 'import': return this.import(args);
      case 'read': return args.length === 2 ? await this.read(args[1]) : usage('.read FILE');
      case 'output': case 'once': return this.output(dot, args);
      case 'open': return this.open(args);
      case 'save': case 'backup': return args.length === 2 || args.length === 3 ? this.save(args) : usage(`.${args[0]} ?DB? FILE`);
      case 'shell': case 'system': return args.length > 1 ? await this.system(args) : usage(`.${args[0]} CMD ARGS...`);
      case 'load': return this.fail('notAvailable', { command: 'load', reason: 'an extension would run host code' });
      case 'help': writer.write(msg('dotHelp') + '\n'); return true;
      default: return this.fail('unknownDot', { command: args[0] });
    }
  }

  private names(tables: boolean, pattern?: string): boolean {
    const names = this.db.schemas().flatMap(schema => {
      const where = tables ? "type IN ('table','view') AND name NOT LIKE 'sqlite_%'" : "type='index'", like = pattern === undefined ? '' : ` AND ${tables ? 'name' : 'tbl_name'} LIKE ?1`;
      return this.db.query(`SELECT name FROM ${quoteIdentifier(schema)}.sqlite_schema WHERE ${where}${like}`, ...pattern === undefined ? [] : [pattern]).map(r => (schema === 'main' ? '' : `${schema}.`) + r[0]);
    });
    columns(this.writer, names.sort());
    return true;
  }

  private schema(pattern?: string): boolean {
    for (const schema of this.db.schemas()) {
      const like = pattern === undefined ? '' : ' AND name LIKE ?1';
      for (const [sql, type, name] of this.db.query(`SELECT sql, type, name FROM ${quoteIdentifier(schema)}.sqlite_schema WHERE sql IS NOT NULL${like} ORDER BY rowid`, ...pattern === undefined ? [] : [pattern])) {
        const view = type === 'view' ? `\n/* ${maybeQuote(name!)}(${this.db.query('SELECT name FROM pragma_table_info(?1, ?2)', name!, schema).map(c => maybeQuote(c[0]!)).join(',')}) */` : '';
        this.writer.write(`${schemaText(sql!)}${view};\n`);
      }
    }
    return true;
  }

  /** The main database as SQL: tables with their rows, then indexes, triggers and views. */
  private dump(patterns: string[]): boolean {
    const filter = patterns.length === 0 ? '' : ` AND (${patterns.map((_, i) => `tbl_name LIKE ?${i + 1}`).join(' OR ')})`, w = this.writer;
    w.write('PRAGMA foreign_keys=OFF;\nBEGIN TRANSACTION;\n');
    for (const [name, sql] of this.db.query(`SELECT name, sql FROM sqlite_schema WHERE sql IS NOT NULL AND type='table'${filter} ORDER BY name='sqlite_sequence', rowid`, ...patterns)) {
      if (name === 'sqlite_sequence') w.write('DELETE FROM sqlite_sequence;\n');
      else if (name!.startsWith('sqlite_')) continue; // shortcut: ANALYZE's results are left out
      else w.write(schemaText(sql!) + ';\n');
      this.dumpRows(name!);
    }
    for (const [sql] of this.db.query(`SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL AND type IN ('index','trigger','view')${filter} ORDER BY rowid`, ...patterns)) w.write(sql + ';\n');
    w.write('COMMIT;\n');
    return true;
  }

  private dumpRows(table: string): void {
    const p = this.db.prepare(`SELECT * FROM ${quoteIdentifier(table)}`)!, quoted = maybeQuote(table);
    const real = (r: number) => Number.isFinite(r) ? this.real(r) : r > 0 ? '9.0e+999' : '-9.0e+999';
    for (const row of p.rows()) this.writer.write(`INSERT INTO ${quoted} VALUES(${row.map(v => literal(v, real, true)).join(',')});\n`);
  }

  private machineFile(file: string): string | null {
    try { return this.ctx.fs.readText(this.ctx.resolvePath(file)); } catch (e) {
      if (!(e instanceof ShellError)) throw e;
      this.fail('cannotOpenFile', { file });
      return null;
    }
  }

  private async read(file: string): Promise<boolean> {
    if (this.readDepth >= MAX_READ_DEPTH) return this.fail('readTooDeep', { depth: String(MAX_READ_DEPTH) });
    const text = this.machineFile(file);
    if (text === null) return false;
    this.readDepth++;
    try { return await this.process(text); } finally { this.readDepth--; }
  }

  private output(dot: string, args: string[]): boolean {
    this.closeFile();
    if (args.length === 1 || (dot === 'output' && args[1] === 'stdout')) return dot === 'output' || this.fail('dotUsage', { usage: '.once FILE' });
    const path = this.ctx.resolvePath(args[1]);
    try { this.ctx.fs.writeText(path, ''); } catch (e) { // created or emptied now, as the shell does
      if (!(e instanceof ShellError)) throw e;
      return this.fail('cannotOpenFile', { file: args[1] });
    }
    this.file = new MachineFile(this.ctx, path);
    this.once = dot === 'once' ? 2 : 0;
    return true;
  }

  private open(args: string[]): boolean {
    let file: string | null = null, fresh = false, readOnly = false;
    for (const a of args.slice(1)) {
      if (a === '--new') fresh = true;
      else if (a === '--readonly') readOnly = true;
      else if (a.startsWith('-') || file !== null) return this.fail('dotUsage', { usage: '.open ?--new? ?--readonly? ?FILE?' });
      else file = a;
    }
    this.db.close();
    if (fresh && file !== null) try { this.ctx.fs.writeBytes(this.ctx.resolvePath(file), new Uint8Array(0)); } catch (e) { if (!(e instanceof ShellError)) throw e; } // connect reports it
    if (this.connect(file, readOnly)) return true;
    if (!this.connect(null, false)) { this.quit = true; this.exitCode = 1; }
    return false;
  }

  private save(args: string[]): boolean {
    const schema = args.length === 3 ? args[1] : 'main', file = args.at(-1)!;
    if (!this.db.schemas().some(s => s.toLowerCase() === schema.toLowerCase())) return this.fail('unknownDatabase', { name: schema });
    try { this.ctx.fs.writeBytes(this.ctx.resolvePath(file), this.db.serialize(schema)); return true; } catch (e) {
      if (!(e instanceof ShellError)) throw e;
      return this.fail('writeFailed', { file, reason: e.message });
    }
  }

  /** Runs a command line in this machine's bash. The databases are saved first and loaded again afterwards, so both see the same files. */
  private async system(args: string[]): Promise<boolean> {
    this.file?.flush();
    this.db.saveAll();
    const code = await this.ctx.invoke(['bash', '-c', args.slice(1).map(a => a.includes(' ') ? `"${a}"` : a).join(' ')]);
    this.db.reloadChanged();
    if (code !== 0) this.fail('systemReturns', { code: String(code) });
    return true;
  }

  // ---------- .import ----------

  private import(args: string[]): boolean {
    let file: string | null = null, table: string | null = null, schema: string | null = null, csv = false, ascii = false, skip = 0;
    for (let i = 1; i < args.length; i++) {
      const a = args[i];
      if (a === '--csv') csv = true;
      else if (a === '--ascii') ascii = true;
      else if (a === '-v') continue;
      else if (a === '--schema' && i + 1 < args.length) schema = args[++i];
      else if (a === '--skip' && /^\d{1,9}$/.test(args[i + 1] ?? '')) skip = Number(args[++i]);
      else if (a.startsWith('-') || table !== null) return this.fail('dotUsage', { usage: IMPORT_USAGE });
      else if (file === null) file = a; else table = a;
    }
    if (file === null || table === null) return this.fail('dotUsage', { usage: IMPORT_USAGE });
    const text = this.machineFile(file);
    if (text === null) return false;
    csv ||= !ascii && this.out.mode === 'csv';
    const reader = new RecordReader(text, csv, ascii ? '\x1f' : this.out.columnSeparator, ascii ? '\x1e' : '\n', () => this.ctx.checkTime());
    reader.maxFields = 1;
    for (let k = 0; k < skip && reader.next(); k++) { /* skipped */ }

    const { db } = this, target = (schema === null ? '' : quoteIdentifier(schema) + '.') + quoteIdentifier(table);
    let count = 0;
    try { count = db.prepare(`SELECT * FROM ${target}`)!.columns.length; } catch (e) { if (!(e instanceof SqlError)) throw e; } // no such table: made below
    if (count === 0) {
      reader.maxFields = MAX_COLUMNS + 1; // one more than a table may have: enough to report a first row that is too wide
      if (!reader.next()) return true;
      if (reader.fields.some(f => f.length > MAX_COLUMN_NAME)) return this.fail('importLongName', { file, limit: String(MAX_COLUMN_NAME) });
      count = reader.fields.length;
      if (!this.runSql(`CREATE TABLE ${target}(\n${reader.fields.map(n => quoteIdentifier(n) + ' TEXT').join(', ')})`, 0, true)) return false;
    }
    reader.maxFields = count + 1;
    const insert = db.prepare(`INSERT INTO ${target} VALUES(${Array(count).fill('?').join(',')})`)!;
    // in one transaction; an unfinished import is rolled back when the connection closes
    const begun = db.settled;
    if (begun) db.engine.exec('BEGIN');
    let ok = true;
    while (ok && reader.next()) {
      const line = String(reader.line), values: Value[] = reader.fields.slice(0, count);
      if (reader.count !== count) this.fail(reader.count > count ? 'importExtra' : 'importShort', { file, line, expected: String(count), found: String(reader.count) });
      while (values.length < count) values.push(null);
      try { for (const _ of insert.rows(values)) { /* run it */ } } catch (e) {
        if (!(e instanceof SqlError)) throw e;
        this.stopIfOver(e);
        if (this.quit) { this.fail('dotError', { message: this.reason(e) }); ok = false; } else this.fail('importFailed', { file, line, message: e.message });
      }
    }
    if (begun) db.engine.exec(ok ? 'COMMIT' : 'ROLLBACK');
    return ok;
  }
}
