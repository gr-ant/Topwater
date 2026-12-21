import { DatabaseFile, writeDatabase, type SchemaRow } from './file.js';
import { parse, type ColumnDef, type Expr, type Reference, type Statement, type TableDef } from './parse.js';
import { SqlError, affinityOf, applyAffinity, compare, keyOf, type Affinity, type Collation, type Value } from './values.js';

/** Tables and indexes in memory, and how they come from and go to a database file. */

/** A row's values, and after them its rowid. */
export type Row = Value[];
export interface Column { name: string; type: string; affinity: Affinity; collation: Collation; def?: ColumnDef }
export interface IndexColumn { at: number; expr?: Expr; collation: Collation; desc: boolean } // at: the column, -1 for the rowid, -2 for an expression
/** Computes an index's expression, or a partial index's condition, for a row; the engine gives it, since it compiles expressions. */
export type Evaluate = (expr: Expr, row: Row, table: Table) => Value;

/** What the engine keeps account of. */
export interface Meter {
  tick(steps: number): void;
  /** Memory that is let go when the statement ends. */
  charge(bytes: number): void;
  /** Memory that stays, for the rows themselves; negative when some goes. */
  keep(bytes: number): void;
  evaluate: Evaluate;
}

export const same = (a: string, b: string) => a === b || a.toLowerCase() === b.toLowerCase();
/** About how much memory a row takes, as measured in Node 22. */
export function weigh(row: readonly Value[]): number {
  let n = 120;
  for (const v of row) n += typeof v === 'string' ? 24 + 2 * v.length : v instanceof Uint8Array ? 64 + v.length : 16;
  return n;
}

export class Index {
  /** Rowids by key, for a unique index; made when first needed. */
  private keys: Map<string, bigint> | null = null;
  constructor(readonly name: string, readonly table: Table, readonly columns: IndexColumn[], readonly unique: boolean, readonly origin: 'c' | 'u' | 'pk', readonly where?: Expr) {}

  values(row: Row): Value[] { return this.columns.map(c => c.at >= 0 ? row[c.at] : c.at === -1 ? row.at(-1)! : this.table.meter.evaluate(c.expr!, row, this.table)); }
  covers(row: Row): boolean { const v = this.where && this.table.meter.evaluate(this.where, row, this.table); return this.where === undefined || (v !== null && v !== 0n && v !== 0); }

  /** The row's key, or null when it can't clash: it has a NULL, or isn't in a partial index. */
  private key(row: Row): string | null {
    if (!this.covers(row)) return null;
    let key = '';
    for (const [i, v] of this.values(row).entries()) { if (v === null) return null; key += keyOf(v, this.columns[i].collation) + ','; }
    return key;
  }

  private all(): Map<string, bigint> {
    if (!this.keys) {
      this.keys = new Map();
      for (const row of this.table.sorted()) { this.table.meter.tick(1); this.add(row); }
    }
    return this.keys;
  }
  /** The rowid of another row with the same key. */
  clash(row: Row): bigint | undefined { const key = this.key(row); return key === null ? undefined : this.all().get(key); }
  /** Refuses rows that are already there twice, when an index is made for a table with rows. */
  build(): void {
    this.keys = new Map();
    for (const row of this.table.sorted()) {
      this.table.meter.tick(1);
      const key = this.key(row);
      if (key !== null && this.keys.has(key)) throw this.failed();
      if (key !== null) { this.table.meter.keep(64 + key.length); this.keys.set(key, row.at(-1) as bigint); }
    }
  }
  add(row: Row): void { if (!this.keys) return; const key = this.key(row); if (key !== null) { this.table.meter.keep(64 + key.length); this.keys.set(key, row.at(-1) as bigint); } }
  remove(row: Row): void { if (!this.keys) return; const key = this.key(row); if (key !== null && this.keys.get(key) === row.at(-1)) { this.table.meter.keep(-64 - key.length); this.keys.delete(key); } }
  failed(): SqlError {
    const { table } = this;
    return new SqlError(`UNIQUE constraint failed: ${this.columns.some(c => c.at === -2) ? `index '${this.name}'` : this.columns.map(c => `${table.name}.${c.at < 0 ? 'rowid' : table.columns[c.at].name}`).join(', ')}`, 19);
  }
}

export class Table {
  columns: Column[] = [];
  /** The column that is the rowid (INTEGER PRIMARY KEY), or -1. */
  ipk = -1;
  indexes: Index[] = [];
  /** The primary key's columns, in a WITHOUT ROWID table. */
  key: IndexColumn[] = [];
  foreign: { columns: number[]; ref: Reference }[] = [];
  auto = false;
  version = 0;
  private stored = new Map<bigint, Row>();
  private order: Row[] | null = [];
  private pending: (() => Iterable<Row>) | null = null;
  private lookups = new Map<string, { version: number; rows: Map<string, Row[]>; cost: number }>();

  constructor(public name: string, public def: TableDef, readonly meter: Meter) { this.describe(); }

  /** Works out the columns and the indexes that the constraints make. */
  describe(): void {
    const { def } = this;
    if (def.columns.length > 2000) throw new SqlError(`too many columns on ${this.name}`);
    this.columns = def.columns.map(c => ({ name: c.name, type: c.type, affinity: affinityOf(c.type), collation: c.collate ?? 'BINARY', def: c }));
    if (def.strict) for (const c of this.columns) {
      if (!/^(INT|INTEGER|REAL|TEXT|BLOB|ANY)$/i.test(c.type)) throw new SqlError(c.type ? `unknown datatype for ${this.name}.${c.name}: "${c.type}"` : `missing datatype for ${this.name}.${c.name}`);
      if (/^any$/i.test(c.type)) c.affinity = 'BLOB';
    }
    const at = (name: string) => { const i = this.columns.findIndex(c => same(c.name, name)); if (i < 0) throw new SqlError(`table ${this.name} has no column named ${name}`); return i; };
    const constraints: { columns: IndexColumn[]; primary: boolean }[] = [];
    def.columns.forEach((c, i) => {
      const one = (desc: boolean) => [{ at: i, collation: this.columns[i].collation, desc }];
      if (c.primary) {
        if (/^integer$/i.test(c.type) && !c.primary.desc && !def.withoutRowid) { this.ipk = i; this.auto = c.primary.auto; } else {
          if (c.primary.auto) throw new SqlError(def.withoutRowid ? 'AUTOINCREMENT not allowed on WITHOUT ROWID tables' : 'AUTOINCREMENT is only allowed on an INTEGER PRIMARY KEY');
          constraints.push({ columns: one(c.primary.desc), primary: true });
        }
      }
      if (c.unique) constraints.push({ columns: one(false), primary: false });
    });
    for (const u of def.uniques) {
      const columns = u.columns.map(({ expr, collate, desc }): IndexColumn => {
        const name = expr.k === 'col' && !expr.table ? expr.name : expr.k === 'lit' && typeof expr.v === 'string' ? expr.v : null;
        if (name === null) throw new SqlError('expressions prohibited in PRIMARY KEY and UNIQUE constraints');
        const i = at(name);
        return { at: i, collation: collate ?? this.columns[i].collation, desc };
      });
      if (u.primary && columns.length === 1 && /^integer$/i.test(this.columns[columns[0].at].type) && !def.withoutRowid) this.ipk = columns[0].at;
      else constraints.push({ columns, primary: u.primary });
    }
    if (def.withoutRowid) {
      const pk = constraints.find(c => c.primary);
      if (!pk) throw new SqlError(`PRIMARY KEY missing on table ${this.name}`);
      this.key = pk.columns.filter((c, i) => pk.columns.findIndex(o => o.at === c.at) === i);
    }
    this.indexes = [];
    for (const { columns, primary } of constraints) {
      const known = this.indexes.find(x => x.columns.length === columns.length && x.columns.every((c, i) => c.at === columns[i].at && c.collation === columns[i].collation));
      if (!known) this.indexes.push(new Index(`sqlite_autoindex_${this.name}_${this.indexes.length + 1}`, this, columns, true, primary ? 'pk' : 'u'));
    }
    this.foreign = def.foreign.map(f => ({ columns: f.columns.map(at), ref: f.ref }));
  }

  get withoutRowid(): boolean { return this.def.withoutRowid; }
  /** The columns of the primary key, in its order. */
  get primary(): number[] { return this.ipk >= 0 ? [this.ipk] : this.indexes.find(i => i.origin === 'pk')?.columns.map(c => c.at) ?? []; }
  notNull(i: number): boolean { return this.columns[i].def?.notNull !== undefined || (this.withoutRowid && this.key.some(k => k.at === i)); }

  // ---------- rows ----------

  /** Rows that are read when somebody first asks for them. */
  later(read: () => Iterable<Row>): void { this.pending = read; }
  private get rows(): Map<bigint, Row> {
    if (this.pending) {
      const read = this.pending;
      this.pending = null;
      for (const row of read()) { this.meter.keep(weigh(row)); this.stored.set(row.at(-1) as bigint, row); }
      this.order = null;
    }
    return this.stored;
  }
  get size(): number { return this.rows.size; }
  get(id: bigint): Row | undefined { return this.rows.get(id); }

  /** The rows in rowid order, or by primary key in a table without rowids. The list must not be changed. */
  sorted(): readonly Row[] {
    const { rows } = this;
    if (!this.order) {
      this.meter.tick(rows.size);
      const all = [...rows.values()];
      if (this.withoutRowid) all.sort((a, b) => compareKeys(this.key, this.key.map(k => a[k.at]), this.key.map(k => b[k.at])));
      else if (all.some((r, i) => i > 0 && r.at(-1)! < all[i - 1].at(-1)!)) all.sort((a, b) => a.at(-1)! < b.at(-1)! ? -1 : 1);
      this.order = all;
    }
    return this.order;
  }

  get maxId(): bigint { return this.withoutRowid ? BigInt(this.nextHidden++) : this.sorted().at(-1)?.at(-1) as bigint ?? 0n; }
  private nextHidden = 1;

  /** Adds a row; the caller has made sure that nothing clashes. */
  put(row: Row): void {
    const id = row.at(-1) as bigint, { rows } = this, last = this.order?.at(-1);
    this.meter.keep(weigh(row));
    rows.set(id, row);
    for (const i of this.indexes) if (i.unique) i.add(row);
    // a list that somebody is going through is not touched
    if (this.order && !this.withoutRowid && (!last || id > (last.at(-1) as bigint)) && this.version === this.appended) this.order.push(row); else this.order = null;
    this.appended = ++this.version;
  }
  private appended = 0;

  remove(id: bigint): Row {
    const row = this.rows.get(id)!;
    for (const i of this.indexes) if (i.unique) i.remove(row);
    this.rows.delete(id);
    this.meter.keep(-weigh(row));
    this.order = null;
    this.appended = ++this.version;
    return row;
  }

  /** The rows whose column equals the value, by an index made on the spot. `at`: a column, or -1 for the rowid. */
  equal(at: number, collation: Collation, v: Value): readonly Row[] {
    if (v === null) return [];
    if (at === -1 || at === this.ipk) {
      const id = typeof v === 'number' ? (Number.isInteger(v) && Math.abs(v) < 2 ** 63 ? BigInt(v) : null) : v, row = typeof id === 'bigint' ? this.get(id) : undefined;
      return row ? [row] : [];
    }
    const name = at + collation;
    let found = this.lookups.get(name);
    if (!found || found.version !== this.version) {
      const cost = 100 * this.size;
      this.meter.keep(cost - (found?.cost ?? 0));
      this.lookups.set(name, found = { version: this.version, rows: group(this.sorted(), at, collation, this.meter), cost });
    }
    return found.rows.get(keyOf(v, collation)) ?? [];
  }

  /** Replaces the table's shape and rows (ALTER TABLE). Returns what puts the old ones back. */
  reshape(name: string, def: TableDef, change: ((row: Row) => Row) | null): () => void {
    const { rows } = this, before = { name: this.name, def: this.def, columns: this.columns, ipk: this.ipk, indexes: this.indexes, key: this.key, foreign: this.foreign, stored: rows, order: this.order };
    this.name = name;
    this.def = def;
    const made = this.indexes.filter(i => i.origin === 'c');
    this.describe();
    this.indexes.push(...made);
    if (change) {
      this.stored = new Map();
      for (const [id, row] of rows) { this.meter.tick(1); const now = change(row); this.meter.keep(weigh(now) - weigh(row)); this.stored.set(id, now); }
      this.order = null;
    }
    this.version++;
    return () => { Object.assign(this, before); this.order = null; this.version++; };
  }
}

/** Rows by the value of one column. */
export function group(rows: readonly Row[], at: number, collation: Collation, meter: Meter): Map<string, Row[]> {
  const all = new Map<string, Row[]>();
  meter.tick(rows.length);
  for (const row of rows) {
    const v = row[at];
    if (v === null) continue;
    const key = keyOf(v, collation), list = all.get(key);
    if (list) list.push(row); else all.set(key, [row]);
  }
  return all;
}

export function compareKeys(columns: readonly { collation: Collation; desc: boolean }[], a: readonly Value[], b: readonly Value[]): number {
  for (let i = 0; i < columns.length; i++) {
    const c = compare(a[i], b[i], columns[i].collation);
    if (c !== 0) return columns[i].desc ? -c : c;
  }
  return 0;
}

export type View = Extract<Statement, { k: 'view' }>;
export type Trigger = Extract<Statement, { k: 'trigger' }>;
/** One line of sqlite_schema. */
export type Item = { type: 'table'; name: string; tableName: string; sql: string; table: Table } | { type: 'index'; name: string; tableName: string; sql: string | null; index: Index }
  | { type: 'view'; name: string; tableName: string; sql: string; view: View } | { type: 'trigger'; name: string; tableName: string; sql: string; trigger: Trigger };

/** One database: `main`, `temp` or an attached one. */
export class Database {
  items: Item[] = [];
  info = { pageSize: 4096, userVersion: 0, applicationId: 0, schemaVersion: 0, changeCounter: 0, encoding: 1 };
  /** Changed since it was read or saved. */
  dirty = false;
  /** Why it can't be read at all; said when somebody first asks for something in it, as SQLite does. */
  broken: SqlError | null = null;
  /** Why nothing may be written: it holds something this engine doesn't know. */
  frozen: string | null = null;

  constructor(readonly name: string, readonly meter: Meter, readonly path: string | null = null, public readOnly = false) {}

  find<T extends Item['type']>(type: T, name: string): Extract<Item, { type: T }> | undefined { return this.items.find(i => i.type === type && same(i.name, name)) as never; }
  table(name: string): Table | undefined { return this.find('table', name)?.table; }

  /** The schema's lines for a table: itself and the indexes its constraints make. */
  addTable(table: Table, sql: string): void {
    this.items.push({ type: 'table', name: table.name, tableName: table.name, sql, table });
    // a table without rowids is its own primary key index, but the schema names it all the same
    for (const index of table.indexes) this.items.push({ type: 'index', name: index.name, tableName: table.name, sql: null, index });
  }

  /** Reads a database file. Rows are read when a query needs them. */
  load(bytes: Uint8Array): void {
    if (bytes.length === 0) return;
    const file = new DatabaseFile(bytes, () => this.meter.tick(50)), seen = new Set<string>();
    this.info = { ...file.info };
    for (const { values } of file.table(1)) {
      const [type, name, tableName, root, sql] = values;
      if (typeof type !== 'string' || typeof name !== 'string' || typeof tableName !== 'string' || (sql !== null && sql !== undefined && typeof sql !== 'string')) throw corrupt();
      if (!sql) continue; // an index that a constraint makes: made again from the table
      if (seen.has(`${type} ${name.toLowerCase()}`)) throw corrupt();
      seen.add(`${type} ${name.toLowerCase()}`);
      const page = typeof root === 'bigint' ? Number(root) : 0;
      let s: Statement | null;
      try { s = parse(sql).statement; } catch (e) {
        if (!(e instanceof SqlError)) throw e;
        this.frozen ??= `${type} ${name} (${e.message})`;
        continue;
      }
      if (type === 'table' && s?.k === 'table' && s.def) {
        const table = new Table(name, s.def, this.meter);
        table.later(() => read(file, page, table, this.meter));
        this.addTable(table, sql);
      } else if (type === 'index' && s?.k === 'index') this.addIndex(name, s, sql, tableName);
      else if (type === 'view' && s?.k === 'view') this.items.push({ type, name, tableName, sql, view: s });
      else if (type === 'trigger' && s?.k === 'trigger') this.items.push({ type, name, tableName, sql, trigger: s });
      else if (s?.k === 'virtual') this.frozen ??= `virtual table ${name} (${s.module})`;
      else throw corrupt();
    }
  }

  addIndex(name: string, s: Extract<Statement, { k: 'index' }>, sql: string, tableName: string): Index {
    const table = this.table(tableName);
    if (!table) throw new SqlError(`no such table: ${this.name}.${tableName}`);
    const columns = s.columns.map(({ expr, collate, desc }): IndexColumn => {
      const word = expr.k === 'col' && !expr.table ? expr.name : expr.k === 'lit' && typeof expr.v === 'string' ? expr.v : null;
      if (word === null) return { at: -2, expr, collation: collate ?? 'BINARY', desc };
      const at = table.columns.findIndex(c => same(c.name, word));
      if (at < 0 && !/^(rowid|oid|_rowid_)$/i.test(word)) throw new SqlError(`no such column: ${word}`);
      return { at, collation: collate ?? (at < 0 ? 'BINARY' : table.columns[at].collation), desc };
    });
    const index = new Index(name, table, columns, s.unique, 'c', s.where);
    this.items.push({ type: 'index', name, tableName: table.name, sql, index });
    table.indexes.push(index);
    return index;
  }

  /** The database as a file; empty while nothing was ever made in it. */
  save(maxBytes: number): Uint8Array {
    if (this.items.length === 0 && this.info.schemaVersion === 0 && this.info.userVersion === 0 && this.info.applicationId === 0) return new Uint8Array(0);
    const { meter } = this;
    return writeDatabase(this.items.map((i): SchemaRow => {
      const base = { type: i.type, name: i.name, tableName: i.tableName, sql: i.sql };
      if (i.type === 'table') return { ...base, tree: i.table.withoutRowid ? { index: true, rows: keyed(i.table) } : { index: false, rows: records(i.table) } };
      return { ...base, tree: i.type === 'index' && !(i.index.table.withoutRowid && i.index.origin === 'pk') ? { index: true, rows: entries(i.index, meter) } : null };
    }).filter((r, n) => { const i = this.items[n]; return !(i.type === 'index' && i.index.table.withoutRowid && i.index.origin === 'pk'); }),
    { ...this.info, changeCounter: this.info.changeCounter + 1 }, maxBytes, () => meter.tick(50));
  }
}

const corrupt = () => new SqlError('database disk image is malformed', 11);

/** A table's column order in a WITHOUT ROWID tree: the key first, then the rest. */
const treeOrder = (t: Table) => { const key = t.key.map(k => k.at); return [...key, ...[...t.columns.keys()].filter(i => !key.includes(i))]; };

function* read(file: DatabaseFile, page: number, table: Table, meter: Meter): Generator<Row> {
  const n = table.columns.length;
  const missing = (i: number): Value => { const d = table.columns[i].def?.default; return d ? applyAffinity(meter.evaluate(d.expr, [], table), table.columns[i].affinity) : null; };
  if (table.withoutRowid) {
    const order = treeOrder(table);
    let id = 0n;
    for (const values of file.index(page)) {
      const row: Row = Array(n + 1).fill(null);
      order.forEach((at, i) => { row[at] = i < values.length ? real(values[i], table.columns[at].affinity) : missing(at); });
      row[n] = -++id; // hidden, and out of the way of the ids given to new rows
      yield row;
    }
    return;
  }
  for (const { rowid, values } of file.table(page)) {
    const row: Row = values.length > n ? values.slice(0, n) : values;
    for (let i = 0; i < n; i++) row[i] = i === table.ipk ? rowid : i < values.length ? real(row[i], table.columns[i].affinity) : missing(i);
    row[n] = rowid;
    yield row;
  }
}
// a whole number in a REAL column is stored as an integer, to save room
const real = (v: Value, a: Affinity): Value => a === 'REAL' && typeof v === 'bigint' ? Number(v) : v;

function* records(t: Table) {
  for (const row of t.sorted()) {
    const values = row.slice(0, -1);
    if (t.ipk >= 0) values[t.ipk] = null; // it is the rowid
    yield { rowid: row.at(-1) as bigint, values };
  }
}
function* keyed(t: Table) { const order = treeOrder(t); for (const row of t.sorted()) yield order.map(i => row[i]); }

function entries(index: Index, meter: Meter): Value[][] {
  const { table } = index, all: Value[][] = [];
  // after the key comes what finds the row: its rowid, or the primary key's columns that the index doesn't have
  const extra = table.withoutRowid ? table.key.filter(k => !index.columns.some(c => c.at === k.at && c.collation === k.collation)) : [];
  for (const row of table.sorted()) {
    meter.tick(1);
    if (index.covers(row)) all.push([...index.values(row), ...(table.withoutRowid ? extra.map(k => row[k.at]) : [row.at(-1)!])]);
  }
  const order = [...index.columns, ...(table.withoutRowid ? extra.map(k => ({ ...k, desc: false })) : [{ collation: 'BINARY' as const, desc: false }])];
  meter.tick(all.length);
  return all.sort((a, b) => compareKeys(order, a, b));
}
