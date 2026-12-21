import { specMessage } from '../command.js';
import { Compiler, Scope, SkipRow, distinctNames, type Catalog, type Compiled, type Context, type Field } from './compile.js';
import type { FunctionHost } from './functions.js';
import { isKeyword, parse, parseExpr, tokens, type Assign, type Conflict, type Expr, type ResultColumn, type Select, type Statement, type Upsert } from './parse.js';
import { Database, Index, Table, same, weigh, type Item, type Row, type Trigger } from './tables.js';
import { SqlError, applyAffinity, compare, exactInt, keyOf, toInt, toText, type Value } from './values.js';

/** Runs SQL statements on databases in memory. It knows nothing of files or of the shell: `Limits` is all it asks for. */

export interface Limits {
  /** Called now and then with how much was done; throws when the time is up. */
  tick(steps: number): void;
  /** In bytes, for every engine that shares `budget`. */
  maxMemory: number;
  budget: { used: number };
  /** The longest text or blob. */
  maxLength: number;
}

/** A statement ready to run. `rows` runs it as they are read; one without results gives none. */
export interface Prepared { statement: Statement; columns: string[]; params: string[]; next: number; rows(params?: Value[]): Generator<Value[]> }

type Kind<K extends Statement['k']> = Extract<Statement, { k: K }>;
const VERSION = '3.45.1';
const MAX_TRIGGERS = 100, MAX_ATTACHED = 10;
const refused = (what: string, hint = '') => new SqlError(specMessage('sqlite3', 'denied', { what, hint }));
const word = (e: Expr) => e.k === 'col' && !e.table ? e.name : e.k === 'lit' && typeof e.v === 'string' ? e.v : null;
const sound = (d: Database) => { if (d.broken) throw d.broken; return d; };
const quoteName = (s: string) => `"${s.replaceAll('"', '""')}"`;
const bare = (s: string) => /^[A-Za-z_]\w*$/.test(s) && !isKeyword(s) ? s : quoteName(s);

export class Engine implements Catalog {
  readonly databases: Database[];
  readonly functions: FunctionHost;
  private undo: { back: () => void; bytes: number }[] = [];
  private undoing = false;
  private touched = new Set<Database>();
  private wasDirty: Database[] = []; // when the transaction began
  private open = false; // BEGIN or a savepoint is in force
  private savepoints: { name: string; at: number; began: boolean }[] = [];
  private memory = 0;
  private pinned = 0;
  private held = 0; // of it, what the statement holds only while it runs
  private now = Date.now();
  private changed = 0n;
  private total = 0n;
  private lastRowid = 0n;
  private foreignKeys = false;
  private recursiveTriggers = false;
  private checks: (() => void)[] = []; // foreign keys to look at when the statement ends
  private firing: Trigger[] = [];
  private readonly evaluators = new WeakMap<Expr, (row: Row) => Value>();
  private readonly pool = new BigInt64Array(512); // random numbers, drawn many at a time
  private drawn = this.pool.length;
  private readonly settings = new Map<string, Value>();

  constructor(readonly limits: Limits) {
    this.databases = [new Database('main', this), new Database('temp', this)];
    this.functions = {
      now: () => this.now,
      random: () => {
        if (this.drawn === this.pool.length) { crypto.getRandomValues(this.pool); this.drawn = 0; }
        return this.pool[this.drawn++];
      },
      maxLength: limits.maxLength,
      tick: n => limits.tick(n),
    };
  }

  tick(steps: number): void { this.limits.tick(steps); }
  charge(bytes: number): void { this.held += bytes; this.keep(bytes); }
  keep(bytes: number): void {
    this.memory += bytes;
    this.limits.budget.used += bytes;
    if (bytes > 0 && !this.undoing && this.limits.budget.used > this.limits.maxMemory) throw new SqlError('out of memory', 7);
  }
  /** Gives its share of the memory back; the engine is not used after this. */
  close(): void { this.limits.budget.used -= this.memory; this.memory = 0; }
  private remember(back: () => void, bytes = 130): void { this.undo.push({ back, bytes }); this.keep(bytes); }
  private forget(): void { for (const u of this.undo) this.keep(-u.bytes); this.undo = []; }

  // ---------- databases ----------

  get main(): Database { return this.databases[0]; }
  /** Puts a database's file in the place of `name`, or adds it. */
  attach(name: string, path: string | null, bytes: Uint8Array | null, readOnly: boolean): Database {
    const at = this.databases.findIndex(d => same(d.name, name)), replace = name === 'main';
    if (at >= 0 && !replace) throw new SqlError(`database ${name} is already in use`);
    if (this.databases.length >= MAX_ATTACHED + 2) throw new SqlError(`too many attached databases - max ${MAX_ATTACHED}`);
    const db = new Database(name, this, path, readOnly);
    if (bytes) {
      this.keep(bytes.length);
      try { db.load(bytes); } catch (e) { if (!(e instanceof SqlError) || e.code === 7 || e.code === 9) throw e; db.broken = e; db.items = []; }
    }
    if (replace) this.databases[0] = db; else this.databases.push(db);
    return db;
  }
  detach(name: string): void {
    const at = this.databases.findIndex(d => same(d.name, name));
    if (at < 0) throw new SqlError(`no such database: ${name}`);
    if (at < 2) throw new SqlError(`cannot detach database ${name}`);
    if (this.open) throw new SqlError('cannot DETACH database within transaction');
    this.databases.splice(at, 1);
  }
  database(name: string): Database { const d = this.databases.find(d => same(d.name, name)); if (!d) throw new SqlError(`unknown database ${name}`); return sound(d); }
  /** Whether no transaction is open. */
  get settled(): boolean { return !this.open; }

  /** temp first, then main, then the attached ones, as SQLite looks. */
  private search(schema?: string): Database[] {
    if (schema !== undefined) return this.databases.filter(d => same(d.name, schema)).map(sound);
    return [this.databases[1], this.databases[0], ...this.databases.slice(2)].map(sound);
  }

  resolve(schema: string | undefined, name: string): ReturnType<Catalog['resolve']> {
    if (/^sqlite_(temp_)?(schema|master)$/i.test(name)) {
      const database = /temp/i.test(name) ? this.databases[1] : schema === undefined ? this.main : this.database(schema), text = 'TEXT' as const;
      const fields: Field[] = [{ name: 'type', affinity: text }, { name: 'name', affinity: text }, { name: 'tbl_name', affinity: text }, { name: 'rootpage', affinity: 'INTEGER' }, { name: 'sql', affinity: text }, { name: 'rowid', affinity: 'INTEGER', hidden: true }];
      return { database, rows: { fields: fields.slice(0, 5), rows: () => database.items.map((i, n) => [i.type, i.name, i.tableName, i.type === 'view' || i.type === 'trigger' ? 0n : BigInt(n + 2), i.sql, BigInt(n + 1)]) } };
    }
    for (const database of this.search(schema)) for (const i of database.items) {
      if (i.type === 'table' && same(i.name, name)) return { database, table: i.table };
      if (i.type === 'view' && same(i.name, name)) return { database, view: i.view };
    }
    if (this.search(schema).some(d => d.frozen?.toLowerCase().startsWith(`virtual table ${name.toLowerCase()} `) || d.frozen?.toLowerCase().startsWith(`table ${name.toLowerCase()} `)))
      throw new SqlError(`${name} can't be read: this machine's SQLite doesn't know how it is made`);
    return null;
  }

  special(name: string): Value | undefined {
    return name === 'changes' ? this.changed : name === 'total_changes' ? this.total : name === 'last_insert_rowid' ? this.lastRowid : name === 'sqlite_version' ? VERSION : 'Topwater';
  }

  evaluate(expr: Expr, row: Row, table: Table): Value {
    let f = this.evaluators.get(expr);
    if (!f) {
      const s = new Scope(null), c = new Compiler(this);
      if (row.length > 0) s.tables.push(this.tableScope(table));
      const { f: g } = c.compile(expr, s);
      f = r => { c.reset(); return g({ rows: [r], up: null, aggregates: [], windows: [] }); };
      this.evaluators.set(expr, f);
    }
    return f(row);
  }
  private tableScope(table: Table, alias = table.name) {
    return { alias, fields: table.columns.map((c): Field => ({ name: c.name, affinity: c.affinity, collation: c.collation })), rowid: !table.withoutRowid, shared: new Map<string, number>() };
  }

  // ---------- running ----------

  /** The first statement in the text from `at` on, or null when there is only space and comments. */
  prepare(sql: string, at = 0): Prepared | null {
    if (sql.length > this.limits.maxLength) throw new SqlError('statement too long', 18);
    this.now = Date.now();
    const { statement, params, next } = parse(sql, at);
    if (!statement) return null;
    const compiler = new Compiler(this);
    if (statement.k === 'select') {
      const query = compiler.select(statement.select, new Scope(null)), engine = this;
      return { statement, params, next, columns: query.fields.map(f => f.name), *rows(values = []) {
        compiler.params = values;
        engine.now = Date.now();
        try { yield* query.run(null); } finally { engine.release(); }
      } };
    }
    if (statement.k === 'pragma') { const p = this.pragma(statement); return { statement, params, next, columns: p.columns, *rows() { yield* p.run(); } }; }
    const run = this.writer(statement, compiler), engine = this;
    return { statement, params, next, columns: run.columns, *rows(values = []) {
      compiler.params = values;
      engine.now = Date.now();
      yield* engine.atomic(statement, run.run);
    } };
  }

  /** Runs statements that give no rows anybody wants. */
  exec(sql: string): void { for (let at = 0, p; (p = this.prepare(sql, at)); at = p.next) for (const _ of p.rows()) { /* run it */ } }
  /** The rows of a query of the program's own. */
  query(sql: string, ...params: Value[]): Value[][] { return [...this.prepare(sql)!.rows(params)]; }

  mark(): number { return this.held; }
  settle(mark: number): void { this.keep(mark - this.held); this.held = mark; }
  pin(bytes: number): void { this.held -= bytes; this.pinned += bytes; }
  private release(): void { this.keep(-this.held - this.pinned); this.held = this.pinned = 0; }
  /** Undoes an open transaction. */
  rollback(): void { this.rollbackTo(0); this.end(); }

  /** A statement does all of its work or none of it. */
  private atomic(s: Statement, run: () => Value[][]): Value[][] {
    const mark = this.undo.length, control = ['begin', 'commit', 'rollback', 'savepoint', 'release'].includes(s.k);
    const note = () => { if (this.undo.length > mark) for (const d of this.touched) d.dirty = true; };
    this.checks = [];
    this.touched.clear();
    try {
      const rows = run();
      for (const check of this.checks) check();
      if (!control) note();
      if (!this.open) this.forget();
      return rows;
    } catch (e) {
      const how = (e as { how?: string }).how;
      if (how === 'ROLLBACK' && this.open) this.rollback(); else if (how !== 'FAIL' || this.checks.length > 0) this.rollbackTo(mark); else note();
      if (!this.open) this.forget();
      throw e;
    } finally { this.checks = []; this.firing = []; this.release(); }
  }
  private rollbackTo(mark: number): void {
    this.undoing = true;
    try { while (this.undo.length > mark) { const u = this.undo.pop()!; u.back(); this.keep(-u.bytes); } } finally { this.undoing = false; }
    if (mark === 0 && this.open) for (const d of this.databases) d.dirty = this.wasDirty.includes(d);
  }
  private begin(): void { this.open = true; this.wasDirty = this.databases.filter(d => d.dirty); }
  private end(): void { this.open = false; this.savepoints = []; this.forget(); }

  private transaction(s: Statement): void {
    switch (s.k) {
      case 'begin': if (this.open) throw new SqlError('cannot start a transaction within a transaction'); this.begin(); return;
      case 'commit': if (!this.open) throw new SqlError('cannot commit - no transaction is active'); this.end(); return;
      case 'savepoint': this.savepoints.push({ name: s.name, at: this.undo.length, began: !this.open }); if (!this.open) this.begin(); return;
      case 'release': case 'rollback': {
        const name = s.k === 'release' ? s.name : s.to;
        if (name === undefined) { if (!this.open) throw new SqlError('cannot rollback - no transaction is active'); this.rollback(); return; }
        const at = this.savepoints.findLastIndex(p => same(p.name, name));
        if (at < 0) throw new SqlError(`no such savepoint: ${name}`);
        const point = this.savepoints[at];
        if (s.k === 'rollback') { this.rollbackTo(point.at); this.savepoints.length = at + 1; } else { this.savepoints.length = at; if (point.began) this.end(); }
      }
    }
  }

  private writable(d: Database): void {
    if (d.readOnly) throw new SqlError('attempt to write a readonly database', 8);
    if (d.frozen) throw new SqlError(`this database can only be read here: it holds something this machine's SQLite doesn't have, ${d.frozen}`, 8);
    this.touched.add(d);
  }

  private writer(s: Statement, c: Compiler): { columns: string[]; run: () => Value[][] } {
    const plain = (run: () => void) => ({ columns: [], run: () => { run(); return []; } });
    switch (s.k) {
      case 'insert': return this.insert(s, c, null);
      case 'update': return this.update(s, c, null);
      case 'delete': return this.delete(s, c, null);
      case 'table': return plain(() => this.createTable(s));
      case 'index': return plain(() => this.createIndex(s));
      case 'view': return plain(() => {
        const d = this.target(s.view.schema, s.temp);
        if (this.taken(d, s.view.name, s.exists)) return;
        this.ddl(d, () => d.items.push({ type: 'view', name: s.view.name, tableName: s.view.name, sql: s.sql, view: s }));
      });
      case 'trigger': return plain(() => this.createTrigger(s));
      case 'virtual': throw new SqlError(`no such module: ${s.module}`);
      case 'drop': return plain(() => this.drop(s));
      case 'alter': return plain(() => this.alter(s));
      case 'attach': {
        const { file } = s;
        if (file === '' || file === ':memory:') return plain(() => { this.attach(s.schema, null, null, false); });
        throw refused('attaching a database this way', "; use ATTACH 'file' AS name with the file name as a plain string, or .save FILE instead of VACUUM INTO");
      }
      case 'detach': return plain(() => this.detach(s.schema));
      case 'vacuum': if (s.into) throw refused('VACUUM INTO', '; use .save FILE'); return plain(() => { if (this.open) throw new SqlError('cannot VACUUM from within a transaction'); }); // the file is written whole and packed each time
      case 'analyze': return plain(() => {}); // there is no planner to read statistics
      default: return plain(() => this.transaction(s));
    }
  }

  // ---------- the schema ----------

  private target(schema: string | undefined, temp: boolean): Database {
    if (temp && schema !== undefined && !same(schema, 'temp')) throw new SqlError('temporary table name must be unqualified');
    return temp ? this.databases[1] : schema === undefined ? this.main : this.database(schema);
  }
  /** Whether the name is in use: an error, unless the statement says IF NOT EXISTS. */
  private taken(d: Database, name: string, fine: boolean): boolean {
    if (/^sqlite_/i.test(name)) throw new SqlError(`object name reserved for internal use: ${name}`);
    const found = d.items.find(i => i.type !== 'trigger' && same(i.name, name));
    if (found && !(fine && found.type !== 'index')) throw new SqlError(found.type === 'index' ? `there is already an index named ${name}` : `${found.type} ${name} already exists`);
    return found !== undefined;
  }
  /** Changes a schema so that it can be undone. */
  private ddl(d: Database, change: () => void): void {
    this.writable(d);
    const items = [...d.items], { info } = d, indexes = items.flatMap(i => i.type === 'table' ? [[i.table, [...i.table.indexes]] as [Table, Index[]]] : []);
    this.remember(() => { d.items = items; d.info = info; for (const [t, list] of indexes) t.indexes = list; });
    d.info = { ...info, schemaVersion: info.schemaVersion + 1 };
    change();
  }

  private createTable(s: Kind<'table'>): void {
    const d = this.target(s.table.schema, s.temp), { name } = s.table;
    if (this.taken(d, name, s.exists)) return;
    let { sql, def } = s, rows: Value[][] = [];
    if (s.as) {
      const q = new Compiler(this).select(s.as, new Scope(null));
      rows = [...q.run(null)];
      const types = { INTEGER: ' INT', REAL: ' REAL', NUMERIC: ' NUM', TEXT: ' TEXT', BLOB: '' };
      const columns = distinctNames(q.fields).map(f => `${bare(f.name)}${types[f.affinity ?? 'BLOB']}`);
      sql = `CREATE TABLE ${bare(name)}(${columns.join(',')})`;
    }
    // read again from the text that is kept, which is what the places in it refer to
    def = (parse(sql).statement as Kind<'table'>).def!;
    const table = new Table(name, def, this), probe = Array(table.columns.length + 1).fill(null);
    for (const k of def.checks) this.evaluate(k.expr, probe, table); // names are looked up now, not at the first insert
    this.ddl(d, () => { d.addTable(table, sql); if (table.auto && !d.table('sqlite_sequence')) d.addTable(new Table('sqlite_sequence', (parse('CREATE TABLE sqlite_sequence(name,seq)').statement as Kind<'table'>).def!, this), 'CREATE TABLE sqlite_sequence(name,seq)'); });
    rows.forEach((r, i) => this.put(table, [...r, BigInt(i + 1)]));
  }

  private createIndex(s: Kind<'index'>): void {
    const found = this.search(s.index.schema).find(x => x.table(s.table));
    const d = s.index.schema !== undefined ? this.database(s.index.schema) : found ?? this.main;
    if (!d.table(s.table)) throw new SqlError(`no such table: ${d.name}.${s.table}`);
    if (/^sqlite_/i.test(s.index.name)) throw new SqlError(`object name reserved for internal use: ${s.index.name}`);
    if (d.find('index', s.index.name)) { if (s.exists) return; throw new SqlError(`index ${s.index.name} already exists`); }
    if (d.table(s.index.name)) throw new SqlError(`there is already a table named ${s.index.name}`);
    this.ddl(d, () => {
      const index = d.addIndex(s.index.name, parse(s.sql).statement as Kind<'index'>, s.sql, s.table), probe = Array(index.table.columns.length + 1).fill(null);
      index.values(probe);
      index.covers(probe);
      if (index.unique) index.build();
    });
  }

  private createTrigger(s: Trigger): void {
    const found = this.search(s.trigger.schema).find(x => x.table(s.table) ?? x.find('view', s.table)), d = s.temp ? this.databases[1] : s.trigger.schema !== undefined ? this.database(s.trigger.schema) : found ?? this.main;
    if (!found) throw new SqlError(`no such table: ${d.name}.${s.table}`);
    if (d.find('trigger', s.trigger.name)) { if (s.exists) return; throw new SqlError(`trigger ${s.trigger.name} already exists`); }
    const view = found.find('view', s.table) !== undefined;
    if (view !== (s.time === 'INSTEAD')) throw new SqlError(view ? `cannot create ${s.time} trigger on view: ${s.table}` : `cannot create INSTEAD OF trigger on table: ${s.table}`);
    this.ddl(d, () => d.items.push({ type: 'trigger', name: s.trigger.name, tableName: s.table, sql: s.sql, trigger: s }));
  }

  private drop(s: Kind<'drop'>): void {
    const d = this.search(s.what.schema).find(x => x.find(s.type, s.what.name)), item = d?.find(s.type, s.what.name);
    if (!d || !item) {
      const other = this.search(s.what.schema).find(x => x.find(s.type === 'table' ? 'view' : 'table', s.what.name));
      if (other && (s.type === 'table' || s.type === 'view')) throw new SqlError(`use DROP ${s.type === 'table' ? 'VIEW' : 'TABLE'} to delete ${s.type === 'table' ? 'view' : 'table'} ${s.what.name}`);
      if (s.exists) return;
      throw new SqlError(`no such ${s.type}: ${s.what.schema ? s.what.schema + '.' : ''}${s.what.name}`);
    }
    if (item.type === 'index' && item.sql === null) throw new SqlError('index associated with UNIQUE or PRIMARY KEY constraint cannot be dropped');
    if (item.type === 'table' && /^sqlite_(?!stat)/i.test(item.name)) throw new SqlError(`table ${item.name} may not be dropped`);
    if (item.type === 'table' && this.foreignKeys) for (const row of [...item.table.sorted()]) { this.take(item.table, row); this.parentGone(d, item.table, row, null); }
    this.ddl(d, () => {
      d.items = d.items.filter(i => i !== item && !((s.type === 'table' || s.type === 'view') && same(i.tableName, item.name)));
      if (item.type === 'index') item.index.table.indexes = item.index.table.indexes.filter(i => i !== item.index);
      const sequence = item.type === 'table' && item.table.auto ? d.table('sqlite_sequence') : undefined;
      if (sequence) for (const row of [...sequence.sorted()]) if (row[0] === item.name) this.take(sequence, row);
    });
  }

  private alter(s: Kind<'alter'>): void {
    const d = this.search(s.table.schema).find(x => x.table(s.table.name)), table = d?.table(s.table.name);
    if (!d || !table) throw new SqlError(this.search(s.table.schema).some(x => x.find('view', s.table.name)) ? `cannot alter view ${s.table.name}` : `no such table: ${s.table.name}`);
    if (/^sqlite_/i.test(table.name)) throw new SqlError(`table ${table.name} may not be altered`);
    const item = d.find('table', table.name)!, old = table.name;
    /** The views and triggers whose text has a name in it would have to be rewritten; that is left to the author. */
    const unused = (name: string) => {
      for (const i of d.items) if ((i.type === 'view' || i.type === 'trigger') && [...tokens(i.sql, 0)].some(t => (t.t === 'id' || t.t === 'quoted') && same(t.v, name))) throw new SqlError(`${i.type} ${i.name} uses ${name}: drop it first, and create it again after`);
    };
    const define = (sql: string) => (parse(sql).statement as Kind<'table'>).def!;
    /** Puts new SQL and, when they change, new rows in place of the table's. `texts`: the new SQL of its other schema lines. */
    const change = (name: string, sql: string, rows: ((r: Row) => Row) | null, texts = new Map<Item, string>()) => {
      const def = define(sql);
      this.ddl(d, () => {
        this.remember(table.reshape(name, def, rows));
        const automatic = table.indexes.filter(i => i.origin !== 'c');
        table.indexes = [...automatic];
        d.items = d.items.flatMap((i): Item[] => {
          if (i === item) return [{ ...item, name, tableName: name, sql }, ...automatic.map((index): Item => ({ type: 'index', name: index.name, tableName: name, sql: null, index }))];
          if (!same(i.tableName, old) || (i.type === 'index' && i.sql === null)) return [i];
          const text = texts.get(i) ?? i.sql;
          return i.type === 'trigger' ? [{ ...i, tableName: name, sql: text!, trigger: parse(text!).statement as Trigger }] : [{ ...i, tableName: name, sql: text } as Item];
        });
        const mine = d.items.filter(i => i.type === 'index' && i.sql !== null && same(i.tableName, name));
        d.items = d.items.filter(i => !mine.includes(i));
        for (const i of mine) try { d.addIndex(i.name, parse(i.sql!).statement as Kind<'index'>, i.sql!, name); } catch (e) { throw e instanceof SqlError && s.drop !== undefined ? new SqlError(`error in index ${i.name} after drop column: ${e.message}`) : e; }
      });
    };
    /** Replaces words of an SQL text. */
    const reword = (sql: string, which: (t: { v: string; start: number; end: number }, before: string) => boolean, by: string) => {
      let out = '', at = 0, before = '';
      for (const t of tokens(sql, 0)) { if ((t.t === 'id' || t.t === 'quoted' || t.t === 'str') && which(t, before)) { out += sql.slice(at, t.start) + (s.rename === undefined ? bare(by) : quoteName(by)); at = t.end; } before = t.up; }
      return out + sql.slice(at);
    };
    if (s.rename !== undefined) {
      const to = s.rename;
      if (!same(to, old)) this.taken(d, to, false);
      unused(old);
      const texts = new Map(d.items.filter(i => i.sql !== null && i.type !== 'table' && same(i.tableName, old)).map(i => [i, reword(i.sql!, (t, before) => before === 'ON' && same(t.v, old), to)] as const));
      let first = true;
      const refer = (sql: string) => reword(sql, (t, before) => before === 'REFERENCES' && same(t.v, old), to);
      change(to, refer(reword(item.sql, (t, before) => { const hit = first && before === 'TABLE' && same(t.v, old); first &&= !hit; return hit; }, to)), null, texts);
      for (const i of [...d.items]) if (i.type === 'table' && i.table !== table && i.table.foreign.some(f => same(f.ref.table, old))) {
        const sql = refer(i.sql), other = i.table;
        this.remember(other.reshape(other.name, define(sql), null));
        d.items = d.items.map(o => o === i ? { ...i, sql } : o);
      }
      const row = table.auto ? d.table('sqlite_sequence')?.sorted().find(r => r[0] === old) : undefined;
      if (row) { const q = d.table('sqlite_sequence')!; this.take(q, row); this.put(q, [to, ...row.slice(1)]); }
      return;
    }
    if (s.column) {
      const { from, to } = s.column, at = table.columns.findIndex(c => same(c.name, from));
      if (at < 0) throw new SqlError(`no such column: "${from}"`);
      if (table.columns.some((c, i) => i !== at && same(c.name, to))) throw new SqlError(`duplicate column name: ${to}`);
      unused(from);
      if (d.items.some(i => i.type === 'table' && i.table.foreign.some(f => same(f.ref.table, old) && f.ref.columns?.some(c => same(c, from))))) throw new SqlError(`a foreign key refers to ${old}.${from}: make the tables again instead`);
      const own = (sql: string) => reword(sql, (t, before) => before !== 'TABLE' && before !== 'INDEX' && before !== 'ON' && before !== 'REFERENCES' && same(t.v, from), to);
      change(old, own(item.sql), null, new Map(d.items.filter(i => i.type === 'index' && i.sql !== null && same(i.tableName, old)).map(i => [i, own(i.sql!)])));
      return;
    }
    const n = table.columns.length;
    if (s.add) {
      const { def, text } = s.add, c = def.columns[0], value = c.default ? applyAffinity(this.evaluate(c.default.expr, [], table), new Table('t', def, this).columns[0].affinity) : null;
      if (table.columns.some(o => same(o.name, c.name))) throw new SqlError(`duplicate column name: ${c.name}`);
      if (c.primary) throw new SqlError('Cannot add a PRIMARY KEY column');
      if (c.unique) throw new SqlError('Cannot add a UNIQUE column');
      if (c.notNull && value === null) throw new SqlError('Cannot add a NOT NULL column with default value NULL');
      if (c.default && c.default.expr.k !== 'lit' && !(c.default.expr.k === 'un' && c.default.expr.a.k === 'lit')) throw new SqlError('Cannot add a column with non-constant default');
      const { columns, close } = table.def, end = columns.at(-1)!.end;
      // before the table's own constraints
      change(old, item.sql.slice(0, end) + ', ' + text + item.sql.slice(Math.min(end, close)), r => [...r.slice(0, n), value, r[n]]);
      return;
    }
    const at = table.columns.findIndex(c => same(c.name, s.drop!));
    if (at < 0) throw new SqlError(`no such column: "${s.drop}"`);
    if (table.primary.includes(at)) throw new SqlError(`cannot drop PRIMARY KEY column: "${table.columns[at].name}"`);
    if (table.columns[at].def?.unique) throw new SqlError(`cannot drop UNIQUE column: "${table.columns[at].name}"`);
    if (n === 1) throw new SqlError(`cannot drop column "${table.columns[at].name}": no other columns exist`);
    unused(table.columns[at].name);
    const { columns } = table.def, [from, to] = at + 1 < n ? [columns[at].start, columns[at + 1].start] : [columns[at - 1].end, columns[at].end];
    // when a constraint or an index still names the column, the text no longer makes a table
    change(old, item.sql.slice(0, from) + item.sql.slice(to), r => r.filter((_, i) => i !== at));
    for (const k of table.def.checks) this.evaluate(k.expr, Array(n).fill(null), table);
  }

  // ---------- rows ----------

  private put(t: Table, row: Row): void { t.put(row); this.remember(() => t.remove(row.at(-1) as bigint)); }
  private take(t: Table, row: Row): void { t.remove(row.at(-1) as bigint); this.remember(() => t.put(row), 130 + weigh(row)); }

  /** Makes a row fit to be stored: affinities, types, NOT NULL and CHECK. Null when the conflict rule leaves it out. */
  private fit(t: Table, row: Row, conflict: Conflict | null): Row | null {
    t.columns.forEach((c, i) => {
      if (i !== t.ipk) row[i] = applyAffinity(row[i], c.affinity);
      if (t.def.strict && row[i] !== null) {
        const v = row[i], type = c.type.toUpperCase(), has = typeof v === 'bigint' ? 'INT' : typeof v === 'number' ? 'REAL' : typeof v === 'string' ? 'TEXT' : 'BLOB';
        if (type !== 'ANY' && has !== (type === 'INTEGER' ? 'INT' : type)) throw new SqlError(`cannot store ${has} value in ${type} column ${t.name}.${c.name}`, 19);
      }
    });
    for (let i = 0; i < t.columns.length; i++) {
      if (row[i] !== null || !t.notNull(i) || i === t.ipk) continue;
      const { def } = t.columns[i], how = conflict ?? def?.notNull ?? 'ABORT';
      if (how === 'REPLACE' && def?.default) row[i] = applyAffinity(this.evaluate(def.default.expr, [], t), t.columns[i].affinity);
      if (row[i] !== null) continue;
      if (how === 'IGNORE') return null;
      throw this.conflict(new SqlError(`NOT NULL constraint failed: ${t.name}.${t.columns[i].name}`, 19), how);
    }
    for (const k of t.def.checks) {
      const v = this.evaluate(k.expr, row, t);
      if (v === null || (v !== 0n && v !== 0 && (typeof v !== 'string' || toInt(v) !== 0n || Number(v) !== 0))) continue;
      if (conflict === 'IGNORE') return null;
      throw this.conflict(new SqlError(`CHECK constraint failed: ${k.name ?? k.text}`, 19), conflict === 'REPLACE' ? 'ABORT' : conflict ?? 'ABORT');
    }
    return row;
  }
  private conflict(e: SqlError, how: Conflict): SqlError { return Object.assign(e, { how }); }

  /** The rows that a new row clashes with, and by what. */
  private *clashes(t: Table, row: Row, but: bigint | null): Generator<{ row: Row; index: Index | null; how: Conflict }> {
    const id = row.at(-1) as bigint, { def } = t;
    if (!t.withoutRowid && id !== but && t.get(id)) yield { row: t.get(id)!, index: null, how: (t.ipk >= 0 ? def.columns[t.ipk].primary?.conflict ?? def.uniques.find(u => u.primary)?.conflict : null) ?? 'ABORT' };
    for (const index of t.indexes) {
      if (!index.unique) continue;
      const other = index.clash(row);
      if (other === undefined || other === but) continue;
      const own = index.origin === 'c' ? 'ABORT' : index.columns.length === 1 ? def.columns[index.columns[0].at].unique ?? def.columns[index.columns[0].at].primary?.conflict : undefined;
      yield { row: t.get(other)!, index, how: own ?? def.uniques.find(u => u.columns.length === index.columns.length && u.columns.every((c, i) => same(word(c.expr) ?? '', t.columns[index.columns[i].at]?.name ?? '')))?.conflict ?? 'ABORT' };
    }
  }
  private clashError(t: Table, index: Index | null): SqlError { return index ? index.failed() : new SqlError(`UNIQUE constraint failed: ${t.name}.${t.ipk >= 0 ? t.columns[t.ipk].name : 'rowid'}`, 19); }

  /** The rowid for a value of the INTEGER PRIMARY KEY column. */
  private rowid(d: Database, t: Table, v: Value): bigint {
    if (v !== null) {
      const n = applyAffinity(v, 'INTEGER'), id = typeof n === 'number' ? exactInt(n) : n;
      if (typeof id !== 'bigint') throw new SqlError('datatype mismatch', 20);
      return id;
    }
    let max = t.maxId;
    if (t.auto) { const seq = d.table('sqlite_sequence')?.sorted().find(r => r[0] === t.name)?.[1]; if (typeof seq === 'bigint' && seq > max) max = seq; }
    if (max < (1n << 63n) - 1n) return max < 0n && !t.auto ? (max + 1n || 1n) : max + 1n;
    if (!t.auto) for (let i = 0; i < 100; i++) { const id = BigInt.asUintN(62, this.functions.random()) + 1n; if (!t.get(id)) return id; }
    throw new SqlError('database or disk is full', 13);
  }
  private sequence(d: Database, t: Table, id: bigint): void {
    const q = t.auto ? d.table('sqlite_sequence') : undefined;
    if (!q) return;
    const row = q.sorted().find(r => r[0] === t.name);
    if (row && typeof row[1] === 'bigint' && row[1] >= id) return;
    if (row) { this.take(q, row); this.put(q, [t.name, id, row[2]]); } else this.put(q, [t.name, id, q.maxId + 1n]);
  }

  // ---------- INSERT ----------

  private returning(list: ResultColumn[] | undefined, c: Compiler, t: ReturnType<Engine['tableScope']>): { columns: string[]; row: ((r: Row) => Value[]) | null } {
    if (!list) return { columns: [], row: null };
    const s = new Scope(null);
    s.tables.push(t);
    const columns = c.columns(list, s), all = columns.map(x => c.output(x, s).f);
    return { columns: columns.map(x => x.name), row: r => all.map(f => f({ rows: [r], up: null, aggregates: [], windows: [] })) };
  }

  /** The table or view a statement changes. */
  private changing(name: { schema?: string; name: string }, c: Compiler) {
    const schema = name.schema ?? c.home, found = this.resolve(schema, name.name);
    if (!found) throw new SqlError(`no such table: ${schema ? schema + '.' : ''}${name.name}`);
    if (found.rows) throw new SqlError(`table ${name.name} may not be modified`);
    if (found.table && /^sqlite_(?!sequence|stat)/i.test(found.table.name)) throw new SqlError(`table ${name.name} may not be modified`);
    return found;
  }
  private viewScope(view: { columns?: string[]; select: Select }, alias: string, d: Database) {
    return { alias, fields: new Compiler(this).view(view, d.name, alias).fields, rowid: false, shared: new Map<string, number>() };
  }

  private insert(s: Kind<'insert'>, c: Compiler, up: Scope | null): { columns: string[]; run: (x?: Context | null) => Value[][] } {
    const { table, database, view } = this.changing(s.into, c), name = s.into.name, scope = table ? this.tableScope(table, s.alias ?? table.name) : this.viewScope(view!, s.alias ?? name, database), width = scope.fields.length;
    if (!table && !this.triggers(database, name, 'INSERT', 'INSTEAD').length) throw new SqlError(`cannot modify ${name} because it is a view`);
    const into = s.columns?.map(n => {
      const at = scope.fields.findIndex(f => same(f.name, n));
      if (at < 0 && !(table && scope.rowid && /^(rowid|oid|_rowid_)$/i.test(n))) throw new SqlError(`table ${name} has no column named ${n}`);
      return at < 0 ? width : at;
    });
    const query = s.select && c.select(s.with.length > 0 ? { ...s.select, with: [...s.with, ...s.select.with], recursive: true } : s.select, new Scope(up)), count = into?.length ?? width;
    if (query && query.fields.length !== count) throw new SqlError(into ? `${query.fields.length} values for ${count} columns` : `table ${name} has ${width} columns but ${query.fields.length} values were supplied`);
    const defaults = table && table.columns.map(k => k.def?.default ? c.compile(k.def.default.expr, new Scope(null)).f : null), empty: Context = { rows: [], up: null, aggregates: [], windows: [] };
    const upserts = table ? s.upserts.map(u => this.upsert(u, table, s.alias ?? table.name, c, up)) : [], out = this.returning(s.returning, c, scope);
    return { columns: out.columns, run: (x = null) => {
      if (table) this.writable(database);
      if (!up) this.changed = 0n;
      const rows: Value[][] = query ? [...query.run(x)] : [[]], results: Value[][] = [];
      for (const values of rows) {
        this.tick(1);
        const row: Row = Array(width + 1).fill(null), given = new Set(query ? into ?? row.keys() : []);
        values.forEach((v, i) => { if (!into) row[i] = v; else if (into.indexOf(into[i]) === i) row[into[i]] = v; });
        for (let i = 0; i < width; i++) if (!given.has(i) && defaults?.[i]) row[i] = defaults[i]!(empty);
        try {
          if (!table) { this.fire(database, name, 'INSERT', 'INSTEAD', null, row, null, x); this.count(up); continue; }
          const stored = this.insertRow(database, table, row, s.conflict, upserts, up, x);
          if (stored && out.row) results.push(out.row(stored));
        } catch (e) { if (!(e instanceof SkipRow)) throw e; }
      }
      return results;
    } };
  }
  private count(up: Scope | null): void { this.total++; if (!up) this.changed++; }

  private insertRow(d: Database, t: Table, row: Row, conflict: Conflict | null, upserts: ReturnType<Engine['upsert']>[], up: Scope | null, x: Context | null): Row | null {
    const n = t.columns.length, given = t.ipk >= 0 && row[t.ipk] !== null ? row[t.ipk] : row[n];
    const before = this.triggers(d, t.name, 'INSERT', 'BEFORE');
    if (before.length > 0) { const seen = [...row]; seen[n] = given ?? -1n; if (t.ipk >= 0) seen[t.ipk] = seen[n]; this.fire(d, t.name, 'INSERT', 'BEFORE', null, seen, null, x); }
    const id = this.rowid(d, t, given);
    row[n] = id;
    if (t.ipk >= 0) row[t.ipk] = id;
    const fitted = this.fit(t, row, conflict);
    if (!fitted) return null;
    for (const clash of [...this.clashes(t, row, null)]) {
      const u = upserts.find(u => u.matches(clash.index));
      if (u) return u.run ? u.run(clash.row, row, x) : null;
      const how = conflict ?? clash.how;
      if (how === 'IGNORE') return null;
      if (how !== 'REPLACE') throw this.conflict(this.clashError(t, clash.index), how);
      if (t.get(clash.row.at(-1) as bigint) !== clash.row) continue; // one row can clash twice
      const recursive = this.recursiveTriggers;
      if (recursive) this.fire(d, t.name, 'DELETE', 'BEFORE', clash.row, null, null, x);
      this.take(t, clash.row);
      this.parentGone(d, t, clash.row, null);
      if (recursive) this.fire(d, t.name, 'DELETE', 'AFTER', clash.row, null, null, x);
    }
    this.put(t, row);
    this.sequence(d, t, id);
    if (!t.withoutRowid) this.lastRowid = id;
    this.count(up);
    this.childAdded(d, t, row);
    this.fire(d, t.name, 'INSERT', 'AFTER', null, row, null, x);
    return row;
  }

  /** ON CONFLICT ... DO: which clashes it is for, and what it does. */
  private upsert(u: Upsert, t: Table, alias: string, c: Compiler, up: Scope | null) {
    let target: Index | 'rowid' | null = null;
    if (u.target) {
      const names = u.target.map(k => { const w = word(k.expr); return w === null ? -2 : t.columns.findIndex(o => same(o.name, w)); });
      if (names.length === 1 && t.ipk >= 0 && names[0] === t.ipk) target = 'rowid';
      else target = t.indexes.find(i => i.unique && i.columns.length === names.length && i.columns.every(k => k.at === -2 ? names.includes(-2) : names.includes(k.at)) && (i.where === undefined || u.where !== undefined)) ?? null;
      if (!target) throw new SqlError('ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint');
    }
    const matches = (index: Index | null) => target === null || (target === 'rowid' ? index === null : index === target);
    if (!u.set) return { matches, run: null };
    const s = new Scope(up);
    s.tables.push(this.tableScope(t, alias), { ...this.tableScope(t, 'excluded'), rowid: false });
    // a name on its own is the row that is there
    for (const f of s.tables[1].fields) s.tables[1].shared.set(f.name.toLowerCase(), 0);
    const set = this.assignments(u.set, t.name, s.tables[0], c, s), where = u.setWhere && c.compile(u.setWhere, s).f;
    const d = this.databases.find(o => o.table(t.name) === t)!;
    return { matches, run: (old: Row, now: Row, x: Context | null): Row | null => {
      const y: Context = { rows: [old, now], up: x, aggregates: [], windows: [] };
      const w = where ? where(y) : 1n;
      if (w === null || w === 0n || w === 0) return null;
      return this.updateRow(d, t, old, set.values(old, y), set.changed, null, up, x);
    } };
  }

  // ---------- UPDATE and DELETE ----------

  private assignments(list: Assign[], name: string, t: { fields: Field[]; rowid: boolean }, c: Compiler, s: Scope) {
    const place = (n: string) => { const at = t.fields.findIndex(f => same(f.name, n)); if (at < 0 && !(t.rowid && /^(rowid|oid|_rowid_)$/i.test(n))) throw new SqlError(`no such column: ${n}`); return at < 0 ? t.fields.length : at; };
    const parts = list.map(({ columns, expr }) => {
      const at = columns.map(place);
      if (at.length === 1) { const { f } = c.compile(expr, s); return { at, values: (x: Context) => [f(x)] }; }
      if (expr.k === 'row' && expr.items.length === at.length) { const fs = expr.items.map(i => c.compile(i, s).f); return { at, values: (x: Context) => fs.map(f => f(x)) }; }
      if (expr.k !== 'sub') throw new SqlError(`${at.length} columns assigned ${expr.k === 'row' ? expr.items.length : 1} values`);
      const inner = new Scope(s), q = c.select(expr.select, inner);
      if (q.fields.length !== at.length) throw new SqlError(`${at.length} columns assigned ${q.fields.length} values`);
      return { at, values: (x: Context) => { for (const r of q.run(x)) return r; return at.map(() => null); } };
    });
    return { changed: parts.flatMap(p => p.at), values: (old: Row, x: Context): Row => { const row = [...old]; for (const p of parts) p.values(x).forEach((v, i) => { row[p.at[i]] = v; }); return row; } };
  }

  /** A query that finds the rows to change, each with the rows of the other tables: the expressions run on those. */
  private finder(s: Kind<'update'> | Kind<'delete'>, c: Compiler, up: Scope | null) {
    const from = [{ schema: s.table.schema, name: s.table.name, alias: s.alias, join: 'inner' as const, natural: false }, ...s.k === 'update' ? s.from : []], found: Row[][] = [];
    const scope = new Scope(up, null), core = { distinct: false, columns: [{ text: '1', expr: parseExpr('1') }], from, where: s.where, group: [], windows: new Map() };
    let holder: Scope | null = null;
    // the query's own scope, taken while it is made: SET is compiled in it, and the rows are read from its context
    const grab: Expr = { k: 'lit', v: 1n, start: 0, end: 0, depth: 1 }, compile = c.compile.bind(c);
    c.compile = (e, inner) => { if (e !== grab) return compile(e, inner); holder = inner; return { f: x => { found.push(x.rows.slice()); return 1n; } }; };
    core.columns[0].expr = grab;
    const q = c.select({ with: s.with, recursive: s.recursive, cores: [core], ops: [], order: s.order, limit: s.limit, offset: s.offset }, scope);
    c.compile = compile;
    return { scope: holder! as Scope, rows: (x: Context | null): Row[][] => {
      found.length = 0;
      const all: Row[][] = [];
      if (s.limit && s.order.length > 0) { // every row is seen before they are sorted: find them again by what was sorted
        throw new SqlError('ORDER BY with LIMIT on UPDATE and DELETE is not available: use WHERE rowid IN (SELECT ...)');
      }
      for (const _ of q.run(x)) { this.charge(16 * from.length); all.push(found.pop()!); }
      return all;
    } };
  }

  private update(s: Kind<'update'>, c: Compiler, up: Scope | null): { columns: string[]; run: (x?: Context | null) => Value[][] } {
    const { table, database, view } = this.changing(s.table, c), { name } = s.table, find = this.finder(s, c, up), target = find.scope.tables[0];
    if (!table && (!view || !this.triggers(database, name, 'UPDATE', 'INSTEAD').length)) throw new SqlError(`cannot modify ${name} because it is a view`);
    const set = this.assignments(s.set, name, target, c, find.scope), out = this.returning(s.returning, c, table ? this.tableScope(table, s.alias ?? table.name) : target);
    return { columns: out.columns, run: (x = null) => {
      if (table) this.writable(database);
      if (!up) this.changed = 0n;
      const results: Value[][] = [], seen = new Set<Value>();
      for (const rows of find.rows(x)) {
        this.tick(1);
        const old = rows[0], y: Context = { rows, up: x, aggregates: [], windows: [] };
        try {
          if (!table) { this.fire(database, name, 'UPDATE', 'INSTEAD', old, set.values(old, y), set.changed, x); this.count(up); continue; }
          const id = old.at(-1)!;
          if (seen.has(id) || table.get(id as bigint) !== old) continue; // matched twice, or a trigger or REPLACE got there first
          seen.add(id);
          const now = this.updateRow(database, table, old, set.values(old, y), set.changed, s.conflict, up, x);
          if (now && out.row) results.push(out.row(now));
        } catch (e) { if (!(e instanceof SkipRow)) throw e; }
      }
      return results;
    } };
  }

  private updateRow(d: Database, t: Table, old: Row, row: Row, changed: number[], conflict: Conflict | null, up: Scope | null, x: Context | null): Row | null {
    const n = t.columns.length, was = old[n] as bigint;
    if (t.ipk >= 0 && changed.includes(t.ipk)) row[n] = row[t.ipk];
    if (row[n] === null) throw new SqlError('datatype mismatch', 20);
    row[n] = this.rowid(d, t, row[n]);
    if (t.ipk >= 0) row[t.ipk] = row[n];
    this.fire(d, t.name, 'UPDATE', 'BEFORE', old, row, changed, x);
    if (t.get(was) !== old) return null;
    if (!this.fit(t, row, conflict)) return null;
    for (const clash of [...this.clashes(t, row, was)]) {
      const how = conflict ?? clash.how;
      if (how === 'IGNORE') return null;
      if (how !== 'REPLACE') throw this.conflict(this.clashError(t, clash.index), how);
      if (t.get(clash.row.at(-1) as bigint) !== clash.row) continue;
      this.take(t, clash.row);
      this.parentGone(d, t, clash.row, null);
    }
    this.take(t, old);
    this.put(t, row);
    this.count(up);
    this.childAdded(d, t, row);
    this.parentGone(d, t, old, row);
    this.fire(d, t.name, 'UPDATE', 'AFTER', old, row, changed, x);
    return row;
  }

  private delete(s: Kind<'delete'>, c: Compiler, up: Scope | null): { columns: string[]; run: (x?: Context | null) => Value[][] } {
    const { table, database, view } = this.changing(s.table, c), { name } = s.table, find = this.finder(s, c, up);
    if (!table && (!view || !this.triggers(database, name, 'DELETE', 'INSTEAD').length)) throw new SqlError(`cannot modify ${name} because it is a view`);
    const out = this.returning(s.returning, c, find.scope.tables[0]);
    return { columns: out.columns, run: (x = null) => {
      if (table) this.writable(database);
      if (!up) this.changed = 0n;
      const results: Value[][] = [];
      for (const [old] of find.rows(x)) {
        this.tick(1);
        try {
          if (!table) { this.fire(database, name, 'DELETE', 'INSTEAD', old, null, null, x); this.count(up); continue; }
          this.fire(database, table.name, 'DELETE', 'BEFORE', old, null, null, x);
          if (table.get(old.at(-1) as bigint) !== old) continue;
          if (out.row) results.push(out.row(old));
          this.take(table, old);
          this.count(up);
          this.parentGone(database, table, old, null);
          this.fire(database, table.name, 'DELETE', 'AFTER', old, null, null, x);
        } catch (e) { if (!(e instanceof SkipRow)) throw e; }
      }
      return results;
    } };
  }

  // ---------- triggers ----------

  private triggers(d: Database, name: string, event: Trigger['event'], time: Trigger['time']): Trigger[] {
    return [d, this.databases[1]].flatMap((o, i, all) => i === 1 && all[0] === o ? [] : o.items.flatMap(t => t.type === 'trigger' && same(t.tableName, name) && t.trigger.event === event && t.trigger.time === time ? [t.trigger] : []));
  }

  private readonly programs = new WeakMap<Trigger, { fields: Field[]; when: Compiled['f'] | null; steps: { compiler: Compiler; run: (x: Context | null) => unknown }[] }>();

  private fire(d: Database, name: string, event: Trigger['event'], time: Trigger['time'], old: Row | null, now: Row | null, changed: number[] | null, _x: Context | null): void {
    for (const t of this.triggers(d, name, event, time)) {
      if (this.firing.includes(t) && !this.recursiveTriggers) continue;
      if (this.firing.length >= MAX_TRIGGERS) throw new SqlError('too many levels of trigger recursion');
      const found = this.resolve(d.name, name)!, table = found.table ? this.tableScope(found.table) : this.viewScope(found.view!, name, d);
      if (t.of && changed && !t.of.some(c => changed.some(i => table.fields[i] && same(table.fields[i].name, c)))) continue;
      // compiled for each firing: a trigger that runs inside itself needs its own state. shortcut: slow for triggers on very large inserts
      const s = new Scope(null), none = Array(table.fields.length + 1).fill(null);
      if (now) s.tables.push({ ...table, alias: 'new' });
      if (old) s.tables.push({ ...table, alias: 'old' });
      const x: Context = { rows: [now, old].filter(r => r !== null).map(r => r ?? none), up: null, aggregates: [], windows: [] };
      if (t.when) { const w = new Compiler(this).compile(t.when, s).f(x); if (w === null || w === 0n || w === 0) continue; }
      const home = this.databases[1].items.some(i => i.type === 'trigger' && i.trigger === t) ? undefined : d.name;
      const kept = [this.changed, this.lastRowid] as const;
      this.firing.push(t);
      try {
        for (const step of t.body) {
          const c = new Compiler(this);
          c.home = home;
          if (step.k === 'select') for (const _ of c.select(step.select, new Scope(s)).run(x)) { /* for what it does, such as RAISE */ }
          else if (step.k === 'insert') this.insert(t.time && step, c, s).run(x);
          else if (step.k === 'update') this.update(step, c, s).run(x);
          else if (step.k === 'delete') this.delete(step, c, s).run(x);
        }
      } finally { this.firing.pop(); [this.changed, this.lastRowid] = kept; }
    }
  }

  // ---------- foreign keys (after PRAGMA foreign_keys=ON) ----------
  // shortcut: a DEFERRED key is looked at when the statement ends, not when the transaction does

  private parentOf(d: Database, f: Table['foreign'][number]): { table: Table; at: number[] } | null {
    const table = d.table(f.ref.table);
    if (!table) return null;
    const at = f.ref.columns ? f.ref.columns.map(n => table.columns.findIndex(c => same(c.name, n))) : table.primary;
    if (at.length !== f.columns.length || at.includes(-1)) throw new SqlError(`foreign key mismatch - "${this.childName(d, f)}" referencing "${f.ref.table}"`);
    return { table, at };
  }
  private childName(d: Database, f: Table['foreign'][number]): string { return d.items.find(i => i.type === 'table' && i.table.foreign.includes(f))?.name ?? ''; }
  private rowsWith(t: Table, at: number[], values: Value[]): Row[] {
    return t.equal(at[0], t.columns[at[0]].collation, applyAffinity(values[0], t.columns[at[0]].affinity)).filter(r => at.every((a, i) => r[a] !== null && compare(r[a], applyAffinity(values[i], t.columns[a].affinity), t.columns[a].collation) === 0));
  }
  private childAdded(d: Database, t: Table, row: Row): void {
    if (!this.foreignKeys) return;
    for (const f of t.foreign) {
      const values = f.columns.map(c => row[c]);
      if (values.includes(null)) continue;
      this.checks.push(() => {
        if (t.get(row.at(-1) as bigint) !== row) return; // changed again since
        const parent = this.parentOf(d, f);
        if (!parent || this.rowsWith(parent.table, parent.at, values).length === 0) throw new SqlError('FOREIGN KEY constraint failed', 19);
      });
    }
  }
  /** A row that others may refer to was deleted, or changed into `now`. */
  private parentGone(d: Database, t: Table, old: Row, now: Row | null): void {
    if (!this.foreignKeys) return;
    if (this.firing.length + this.cascades > MAX_TRIGGERS) throw new SqlError('too many levels of trigger recursion');
    for (const i of [...d.items]) if (i.type === 'table') for (const f of i.table.foreign) {
      if (!same(f.ref.table, t.name)) continue;
      const parent = this.parentOf(d, f)!, values = parent.at.map(a => old[a]);
      if (values.includes(null) || (now && parent.at.every(a => keyOf(old[a]) === keyOf(now[a])))) continue;
      const child = i.table, action = now ? f.ref.onUpdate : f.ref.onDelete, rows = this.rowsWith(child, f.columns, values).filter(r => r !== now);
      this.tick(rows.length);
      if (action === 'RESTRICT' && rows.length > 0) throw new SqlError('FOREIGN KEY constraint failed', 19);
      if (action === 'NO ACTION' || action === 'RESTRICT') {
        if (rows.length > 0) this.checks.push(() => { if (this.rowsWith(child, f.columns, values).length > 0 && this.rowsWith(t, parent.at, values).length === 0) throw new SqlError('FOREIGN KEY constraint failed', 19); });
        continue;
      }
      this.cascades++;
      try {
        for (const row of rows) {
          if (child.get(row.at(-1) as bigint) !== row) continue;
          if (action === 'CASCADE' && !now) { this.fire(d, child.name, 'DELETE', 'BEFORE', row, null, null, null); this.take(child, row); this.parentGone(d, child, row, null); this.fire(d, child.name, 'DELETE', 'AFTER', row, null, null, null); continue; }
          const next = [...row];
          f.columns.forEach((c, k) => { const def = child.columns[c].def?.default; next[c] = action === 'CASCADE' ? now![parent.at[k]] : action === 'SET DEFAULT' && def ? this.evaluate(def.expr, [], child) : null; });
          this.updateRow(d, child, row, next, f.columns, null, new Scope(null), null);
        }
      } finally { this.cascades--; }
    }
  }
  private cascades = 0;

  // ---------- PRAGMA ----------

  pragmaTable(name: string, args: Value[]): { fields: Field[]; rows: Row[] } | null {
    if (!TABLES.has(name)) return null;
    const p = this.pragma({ k: 'pragma', name, value: args[0] === undefined || args[0] === null ? undefined : toText(args[0]), schema: args[1] === undefined || args[1] === null ? undefined : toText(args[1]) });
    return { fields: p.columns.map(n => ({ name: n })), rows: p.run() };
  }

  /** Only what is listed: an unknown pragma is an error, so that nobody relies on one that does nothing. */
  private pragma(s: Kind<'pragma'>): { columns: string[]; run: () => Value[][] } {
    const { name, value } = s, d = () => s.schema === undefined ? this.main : this.database(s.schema), flag = value !== undefined && /^(on|yes|true|[1-9]\d*)$/i.test(value);
    const one = (v: () => Value) => ({ columns: [name], run: () => [[v()]] }), none = (f: () => void = () => {}) => ({ columns: [], run: () => { f(); return []; } });
    const table = () => { for (const o of this.search(s.schema)) { const t = value === undefined ? undefined : o.table(value); if (t) return { d: o, t }; } return null; };
    const column = (t: Table, i: number): Value[] => {
      const c = t.columns[i], pk = t.primary.indexOf(i);
      return [BigInt(i), c.name, /^(any|blob|int|integer|real|text)$/i.test(c.type) ? c.type.toUpperCase() : c.type, t.notNull(i) ? 1n : 0n, c.def?.default?.text.replace(/^\(([^]*)\)$/, '$1') ?? null, BigInt(pk + 1)];
    };
    switch (name) {
      case 'table_info': case 'table_xinfo': {
        const extra = name === 'table_xinfo';
        return { columns: ['cid', 'name', 'type', 'notnull', 'dflt_value', 'pk', ...extra ? ['hidden'] : []], run: () => {
          const found = table(), tail = extra ? [0n] : [];
          if (found) return found.t.columns.map((_, i) => [...column(found.t, i), ...tail]);
          const at = value === undefined ? null : this.resolve(s.schema, value);
          return at?.view ? this.viewScope(at.view, value!, at.database).fields.map((f, i) => [BigInt(i), f.name, f.affinity ?? '', 0n, null, 0n, ...tail]) : [];
        } };
      }
      case 'table_list': return { columns: ['schema', 'name', 'type', 'ncol', 'wr', 'strict'], run: () => this.databases.flatMap(o => o.items.flatMap((i): Value[][] => (value !== undefined && !same(value, i.name)) || (i.type !== 'table' && i.type !== 'view') ? [] : [[o.name, i.name, i.type, BigInt(i.type === 'table' ? i.table.columns.length : this.viewScope(i.view, i.name, o).fields.length), i.type === 'table' && i.table.withoutRowid ? 1n : 0n, i.type === 'table' && i.table.def.strict ? 1n : 0n]])) };
      case 'index_list': return { columns: ['seq', 'name', 'unique', 'origin', 'partial'], run: () => (table()?.t.indexes ?? []).toReversed().map((x, i) => [BigInt(i), x.name, x.unique ? 1n : 0n, x.origin, x.where ? 1n : 0n]) };
      case 'index_info': case 'index_xinfo': return { columns: ['seqno', 'cid', 'name', ...name === 'index_xinfo' ? ['desc', 'coll', 'key'] : []], run: () => {
        const x = this.search(s.schema).map(o => value === undefined ? undefined : o.find('index', value)).find(i => i)?.index;
        const line = (at: number, i: number): Value[] => [BigInt(i), BigInt(at), at >= 0 ? x!.table.columns[at].name : null];
        return x ? [...x.columns.map((c, i) => [...line(c.at, i), ...name === 'index_xinfo' ? [c.desc ? 1n : 0n, c.collation, 1n] : []]), ...name === 'index_xinfo' ? [[...line(-1, x.columns.length), 0n, 'BINARY', 0n]] : []] : [];
      } };
      case 'foreign_key_list': return { columns: ['id', 'seq', 'table', 'from', 'to', 'on_update', 'on_delete', 'match'], run: () => { const t = table()?.t; return t ? t.foreign.toReversed().flatMap((f, id) => f.columns.map((c, i): Value[] => [BigInt(id), BigInt(i), f.ref.table, t.columns[c].name, f.ref.columns?.[i] ?? null, f.ref.onUpdate, f.ref.onDelete, 'NONE'])) : []; } };
      case 'foreign_key_check': return { columns: ['table', 'rowid', 'parent', 'fkid'], run: () => d().items.flatMap(i => i.type !== 'table' || (value !== undefined && !same(value, i.name)) ? [] : i.table.foreign.toReversed().flatMap((f, id) => {
        const parent = this.parentOf(d(), f);
        return i.table.sorted().flatMap((r): Value[][] => { this.tick(1); const values = f.columns.map(c => r[c]); return values.includes(null) || (parent && this.rowsWith(parent.table, parent.at, values).length > 0) ? [] : [[i.name, i.table.withoutRowid ? null : r.at(-1)!, f.ref.table, BigInt(id)]]; });
      })) };
      case 'database_list': return { columns: ['seq', 'name', 'file'], run: () => this.databases.flatMap((o, i) => i === 1 && o.items.length === 0 ? [] : [[BigInt(i), o.name, o.path ?? '']]) };
      case 'collation_list': return { columns: ['seq', 'name'], run: () => ['RTRIM', 'NOCASE', 'BINARY'].map((n, i) => [BigInt(i), n]) };
      case 'integrity_check': case 'quick_check': return one(() => { for (const o of this.databases) for (const i of o.items) if (i.type === 'table') i.table.sorted(); return 'ok'; }); // reading every row is the check
      case 'foreign_keys': return value === undefined ? one(() => this.foreignKeys ? 1n : 0n) : none(() => { if (!this.open) this.foreignKeys = flag; });
      case 'recursive_triggers': return value === undefined ? one(() => this.recursiveTriggers ? 1n : 0n) : none(() => { this.recursiveTriggers = flag; });
      case 'user_version': case 'application_id': {
        const key = name === 'user_version' ? 'userVersion' : 'applicationId';
        return value === undefined ? one(() => BigInt(d().info[key])) : none(() => { const o = d(), { info } = o; this.writable(o); if (this.open) this.remember(() => { o.info = info; }); o.info = { ...info, [key]: Number(BigInt.asIntN(32, toInt(value))) }; o.dirty = true; });
      }
      case 'schema_version': if (value === undefined) return one(() => BigInt(d().info.schemaVersion)); break;
      case 'page_size': return value === undefined ? one(() => BigInt(d().info.pageSize)) : none(() => { const n = Number(value), o = d(); if (o.items.length === 0 && n >= 512 && n <= 65536 && Number.isInteger(Math.log2(n))) o.info = { ...o.info, pageSize: n }; });
      case 'page_count': if (value === undefined) return one(() => { const o = d(); return BigInt(o.save(this.limits.maxMemory).length / o.info.pageSize); }); break;
      case 'freelist_count': if (value === undefined) return one(() => 0n); break;
      case 'encoding': return value === undefined ? one(() => 'UTF-8') : none();
      case 'journal_mode':
        // the database is in memory and its file is written whole, whatever the mode
        if (value === undefined || /^(delete|truncate|persist|memory|off)$/i.test(value)) return one(() => { if (value !== undefined) this.settings.set(name, value.toLowerCase()); return this.settings.get(name) ?? 'delete'; });
        break;
      case 'synchronous': case 'cache_size': case 'busy_timeout': case 'temp_store': case 'locking_mode': case 'auto_vacuum': case 'secure_delete': case 'analysis_limit': case 'automatic_index':
        // about disks, other processes and speed: nothing here to set, and no result depends on it
        if (value === undefined) return one(() => this.settings.get(name) ?? ({ synchronous: 2n, cache_size: -2000n, temp_store: 2n, locking_mode: 'normal', automatic_index: 1n } as Record<string, Value>)[name] ?? 0n);
        return none();
      case 'wal_checkpoint': return { columns: ['busy', 'log', 'checkpointed'], run: () => [[0n, -1n, -1n]] };
      case 'optimize': case 'incremental_vacuum': case 'shrink_memory': return none();
    }
    throw refused(`PRAGMA ${name}${value === undefined ? '' : '=...'}`);
  }
}

// the pragmas that are also tables, such as pragma_table_info('t')
const TABLES = new Set('table_info table_xinfo table_list index_list index_info index_xinfo foreign_key_list foreign_key_check database_list collation_list user_version application_id foreign_keys page_size page_count'.split(' '));
