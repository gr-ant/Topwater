import { AGGREGATES, SCALARS, arrow, glob, jsonRows, like, type Aggregate, type FunctionHost } from './functions.js';
import type { Bound, Core, Cte, Expr, Order, ResultColumn, Select, Source, Window } from './parse.js';
import { compareKeys, group, same, weigh, type Database, type Meter, type Row, type Table } from './tables.js';
import { SqlError, affinityOf, applyAffinity, cast, compare, exactInt, fits, keyOf, toInt, toNumber, toText, truth, type Affinity, type Collation, type Value } from './values.js';

/** Expressions and queries as functions. A query yields its rows one by one, so that a LIMIT ends an endless recursion. */

/** The rows an expression is computed for: one of each table in FROM, and the query around this one. */
export interface Context { rows: Row[]; up: Context | null; aggregates: Value[]; windows: Value[] }
type Fn = (x: Context) => Value;
/** `affinity` and `collation` are a column's, or what CAST and COLLATE say; they decide how it compares. */
export interface Compiled { f: Fn; affinity?: Affinity; collation?: Collation; explicit?: boolean; json?: boolean }

export interface Field { name: string; affinity?: Affinity; collation?: Collation; json?: boolean; hidden?: boolean }
interface FromTable { alias: string; schema?: string; fields: Field[]; rowid: boolean; key?: number; shared: Map<string, number> } // shared: USING columns, by where the first one is
export interface Query { fields: Field[]; run(up: Context | null): Generator<Row> }

/** Where names are looked up. */
export class Scope {
  tables: FromTable[] = [];
  aliases = new Map<string, Expr>();
  /** Which tables of FROM an expression used, while somebody wants to know. */
  uses: Set<number> | null = null;
  /** Whether the query needs a row of the query around it. */
  correlated = false;
  aggregates: { make: () => Collector; extreme: 1 | -1 | 0 }[] | null = null;
  windows: WindowCall[] | null = null;
  named = new Map<string, Window>();
  constructor(readonly up: Scope | null, readonly ctes: CteScope | null = up?.ctes ?? null) {}
}
interface CteScope { up: CteScope | null; ctes: Map<string, CteUse> }
interface CteUse { cte: Cte; scope: Scope; recursive: boolean; self: { fields: Field[]; rows: Row[] } | null; query?: Query; rows?: Lazy }
interface Collector { step(x: Context): boolean; result(): Value }
interface WindowCall { name: string; args: Compiled[]; partition: Compiled[]; order: SortKey[]; frame?: Window['frame']; from?: Fn; to?: Fn; filter?: Fn }
interface SortKey { f: Fn; collation: Collation; desc: boolean; nullsLast: boolean }

const NUMERIC = new Set<Affinity | undefined>(['INTEGER', 'REAL', 'NUMERIC']);
const boolean = (b: boolean | null): Value => b === null ? null : b ? 1n : 0n;
/** Columns of a query that have the same name are told apart, as SQLite does it. */
export function distinctNames(fields: Field[]): Field[] {
  const used = new Set<string>();
  return fields.map(f => {
    let { name } = f;
    for (let i = 1; used.has(name.toLowerCase()); i++) name = `${f.name.replace(/:\d+$/, '')}:${i}`;
    used.add(name.toLowerCase());
    return name === f.name ? f : { ...f, name };
  });
}
const ROWID = /^(rowid|oid|_rowid_)$/i;
const isAggregate = (e: Expr & { k: 'fn' }) => AGGREGATES.has(e.name) && !(e.args.length > 1 && (e.name === 'min' || e.name === 'max'));
const GATHERS = /^(group_concat|string_agg|json_)/; // their results grow with their input
const RANKING = new Set(['row_number', 'rank', 'dense_rank', 'percent_rank', 'cume_dist', 'ntile', 'lag', 'lead', 'first_value', 'last_value', 'nth_value']);

/** Rows that are made when somebody gets to them, and kept. */
class Lazy {
  readonly rows: Row[] = [];
  private done = false;
  private readonly hashes = new Map<string, Map<string, Row[]>>();
  constructor(private readonly source: Generator<Row>, private readonly meter: Catalog) {}
  private more(): boolean {
    if (this.done) return false;
    const before = this.meter.mark(), r = this.source.next();
    if (!r.done) this.meter.charge(weigh(r.value));
    this.meter.pin(this.meter.mark() - before); // it stays when a query around it lets go
    if (r.done) { this.done = true; return false; }
    this.rows.push(r.value);
    return true;
  }
  *[Symbol.iterator](): Generator<Row> { for (let i = 0; i < this.rows.length || this.more(); i++) yield this.rows[i]; }
  all(): Row[] { while (this.more()) { /* to the end */ } return this.rows; }
  equal(at: number, collation: Collation, v: Value): Row[] {
    const name = at + collation;
    let rows = this.hashes.get(name);
    if (!rows) this.hashes.set(name, rows = group(this.all(), at, collation, this.meter));
    return v === null ? [] : rows.get(keyOf(v, collation)) ?? [];
  }
}

/** How two compared values are converted first: a number's column makes the other a number, a text's column makes it text. */
function conversions(a: Affinity | undefined, b: Affinity | undefined): [Affinity | null, Affinity | null] {
  if (NUMERIC.has(a)) return [null, NUMERIC.has(b) ? null : 'NUMERIC'];
  if (NUMERIC.has(b)) return ['NUMERIC', null];
  // only for something that isn't a column: a column without a type ('BLOB') is left as it is
  return a === 'TEXT' && b === undefined ? [null, 'TEXT'] : b === 'TEXT' && a === undefined ? ['TEXT', null] : [null, null];
}
const collationOf = (a: Compiled, b?: Compiled): Collation => (a.explicit ? a.collation : b?.explicit ? b.collation : a.collation ?? b?.collation) ?? 'BINARY';

/** Tables and views as the compiler sees them; the engine is one. */
export interface Catalog extends Meter {
  readonly functions: FunctionHost;
  /** How much was charged so far; `settle` lets go what came after a mark, `pin` keeps some of it until the statement ends. */
  mark(): number;
  settle(mark: number): void;
  pin(bytes: number): void;
  /** A function that knows the connection, such as changes(). */
  special(name: string, args: Value[]): Value | undefined;
  resolve(schema: string | undefined, name: string): { database: Database; table?: Table; view?: { columns?: string[]; select: Select }; rows?: { fields: Field[]; rows(): Row[] } } | null;
  pragmaTable(name: string, args: Value[]): { fields: Field[]; rows: Row[] } | null;
}

/** Compiles one statement. Results of subqueries that need no outer row are kept until `reset`. */
export class Compiler {
  params: Value[] = [];
  private cache = new Map<object, unknown>();
  private depth = 0;
  constructor(readonly db: Catalog) {}
  /** The database that names without one are looked up in: that of the view or trigger the SQL is from. */
  home: string | undefined;
  private readonly views: object[] = []; // being compiled
  reset(): void { this.cache.clear(); }

  private kept<T>(key: object, make: () => T): T {
    if (!this.cache.has(key)) this.cache.set(key, make());
    return this.cache.get(key) as T;
  }

  // ---------- expressions ----------

  compile(e: Expr, s: Scope): Compiled {
    switch (e.k) {
      case 'lit': { const { v } = e; return { f: () => v }; }
      case 'param': { const i = e.index - 1; return { f: () => this.params[i] ?? null }; }
      case 'col': return this.column(e, s);
      case 'un': return this.unary(e, s);
      case 'bin': return this.binary(e, s);
      case 'like': {
        const a = this.compile(e.a, s).f, b = this.compile(e.b, s).f, esc = e.escape && this.compile(e.escape, s).f, host = this.db.functions;
        return { f: x => {
          const text = a(x), pattern = b(x), escape = esc ? esc(x) : undefined;
          if (text instanceof Uint8Array || pattern instanceof Uint8Array) return e.not ? 1n : 0n; // as Ubuntu's SQLite is built
          if (text === null || pattern === null || escape === null) return null;
          if (escape !== undefined && [...toText(escape)].length !== 1) throw new SqlError('ESCAPE expression must be a single character');
          return boolean((e.op === 'LIKE' ? like(toText(pattern), toText(text), escape === undefined ? null : toText(escape), host) : glob(toText(pattern), toText(text), host)) !== e.not);
        } };
      }
      case 'between': {
        // the tested value is computed once
        const a = this.compile(e.a, s), low = this.comparison('>=', a, this.compile(e.low, s)), high = this.comparison('<=', a, this.compile(e.high, s));
        return { f: x => { const v = a.f(x), l = low(v, x), h = high(v, x); return boolean(l === false || h === false ? e.not : l === null || h === null ? null : !e.not); } };
      }
      case 'in': return this.in(e, s);
      case 'case': {
        const base = e.base && this.compile(e.base, s), other = e.other ? this.compile(e.other, s).f : () => null;
        const whens = e.whens.map(([w, t]) => ({ when: base ? this.comparison('=', base, this.compile(w, s)) : null, test: base ? null : this.compile(w, s).f, then: this.compile(t, s).f }));
        return { f: x => {
          const v = base ? base.f(x) : null;
          for (const w of whens) if (w.when ? w.when(v, x) : truth(w.test!(x))) return w.then(x);
          return other(x);
        } };
      }
      case 'cast': { const a = this.compile(e.a, s).f, affinity = e.type === '' ? 'NUMERIC' : affinityOf(e.type); return { f: x => cast(a(x), affinity), affinity }; }
      case 'collate': return { ...this.compile(e.a, s), collation: e.c, explicit: true };
      case 'null': { const a = this.compile(e.a, s).f; return { f: x => boolean((a(x) === null) !== e.not) }; }
      case 'fn': return this.call(e, s);
      case 'exists': { const q = this.subquery(e.select, s); return { f: x => q.one(x) ? 1n : 0n }; }
      case 'sub': {
        const q = this.subquery(e.select, s);
        if (q.fields.length !== 1) throw new SqlError(`sub-select returns ${q.fields.length} columns - expected 1`);
        const { affinity, collation, json } = q.fields[0];
        return { f: x => q.one(x)?.[0] ?? null, affinity, collation, json };
      }
      case 'row': throw new SqlError('row value misused');
      case 'raise': return { f: () => { throw e.how === 'IGNORE' ? new SkipRow() : Object.assign(new SqlError(e.message!, 19), { how: e.how }); } };
    }
  }

  private column(e: Expr & { k: 'col' }, s: Scope): Compiled {
    let crossed: Scope[] = [];
    for (let scope: Scope | null = s, up = 0; scope; crossed.push(scope), scope = scope.up, up++) {
      const found: [number, number][] = [];
      scope.tables.forEach((t, i) => {
        if (e.table !== undefined && !same(t.alias, e.table)) return;
        if (e.schema !== undefined && !same(t.schema ?? '', e.schema)) return;
        const at = t.fields.findIndex(f => same(f.name, e.name));
        if (at >= 0 && !(e.table === undefined && t.shared.has(e.name.toLowerCase()))) found.push([i, at]);
      });
      if (found.length === 0 && ROWID.test(e.name)) scope.tables.forEach((t, i) => { if (t.rowid && (e.table === undefined || same(t.alias, e.table))) found.push([i, t.fields.length]); });
      // NEW and OLD are only found by name
      if (found.length > 1) throw new SqlError(`ambiguous column name: ${e.table ? e.table + '.' : ''}${e.name}`);
      if (found.length === 1) {
        const [i, at] = found[0], field = scope.tables[i].fields[at] as Field | undefined;
        scope.uses?.add(i);
        for (const c of crossed) c.correlated = true;
        // a USING column of an outer join is the one that is not NULL
        const twins = e.table === undefined ? scope.tables.flatMap((t, j) => j > i && t.shared.has(e.name.toLowerCase()) ? [[j, t.fields.findIndex(f => same(f.name, e.name))]] : []) : [];
        const f: Fn = up === 0 ? x => x.rows[i][at] ?? null : up === 1 ? x => x.up!.rows[i][at] ?? null : x => { let y = x; for (let n = up; n > 0; n--) y = y.up!; return y.rows[i][at] ?? null; };
        const base = { affinity: field ? field.affinity : 'INTEGER' as const, collation: field?.collation ?? 'BINARY' as const, json: field?.json };
        if (twins.length === 0) return { f, ...base };
        for (const [j] of twins) scope.uses?.add(j);
        return { f: x => { const v = f(x); if (v !== null) return v; let y = x; for (let n = up; n > 0; n--) y = y.up!; for (const [j, k] of twins) if (y.rows[j]?.[k] != null) return y.rows[j][k]; return null; }, ...base };
      }
      const alias = e.table === undefined ? scope.aliases.get(e.name.toLowerCase()) : undefined;
      if (alias && up === 0) {
        scope.aliases.delete(e.name.toLowerCase()); // so that `a + 1 as a` doesn't go round
        try { return this.compile(alias, scope); } finally { scope.aliases.set(e.name.toLowerCase(), alias); }
      }
    }
    if (e.table === undefined) {
      if (/^(true|false)$/i.test(e.name) && !e.quoted) { const v = /^t/i.test(e.name) ? 1n : 0n; return { f: () => v }; }
      if (e.quoted) { const v = e.name; return { f: () => v }; } // as the sqlite3 shell takes it
    }
    throw new SqlError(`no such column: ${[e.schema, e.table, e.name].filter(n => n !== undefined).join('.')}`);
  }

  private unary(e: Expr & { k: 'un' }, s: Scope): Compiled {
    const { f: a, affinity, collation, explicit } = this.compile(e.a, s);
    switch (e.op) {
      case '+': return { f: a, collation, explicit }; // a column's affinity ends here
      case 'NOT': return { f: x => { const t = truth(a(x)); return boolean(t === null ? null : !t); } };
      case '~': return { f: x => { const v = a(x); return v === null ? null : ~toInt(v); } };
      default: return { f: x => {
        const v = a(x);
        if (v === null) return null;
        const n = toNumber(v);
        return typeof n === 'number' ? -n : fits(-n) ? -n : -Number(n);
      }, affinity: affinity && undefined };
    }
  }

  /** Compares the left side's value with the right side. */
  private comparison(op: string, a: Compiled, b: Compiled): (left: Value, x: Context) => boolean | null {
    const [toA, toB] = conversions(a.affinity, b.affinity), collation = collationOf(a, b), right = b.f;
    const test: (c: number) => boolean = { '=': (c: number) => c === 0, '<>': (c: number) => c !== 0, '<': (c: number) => c < 0, '<=': (c: number) => c <= 0, '>': (c: number) => c > 0, '>=': (c: number) => c >= 0, IS: (c: number) => c === 0, 'IS NOT': (c: number) => c !== 0 }[op]!;
    const nulls = op.startsWith('IS');
    return (l, x) => {
      let r = right(x);
      if (!nulls && (l === null || r === null)) return null;
      if (toA) l = applyAffinity(l, toA);
      if (toB) r = applyAffinity(r, toB);
      return test(compare(l, r, collation));
    };
  }

  private binary(e: Expr & { k: 'bin' }, s: Scope): Compiled {
    const { op } = e;
    if (e.a.k === 'row' || e.b.k === 'row') return this.rowComparison(e, s);
    if ((op === 'IS' || op === 'IS NOT') && e.b.k === 'col' && !e.b.table && !e.b.quoted && /^(true|false)$/i.test(e.b.name)) {
      const a = this.compile(e.a, s).f, want = /^t/i.test(e.b.name);
      return { f: x => { const t = truth(a(x)); return boolean((t !== null && t === want) === (op === 'IS')); } };
    }
    const a = this.compile(e.a, s), b = this.compile(e.b, s), l = a.f, r = b.f;
    switch (op) {
      case 'AND': return { f: x => { const p = truth(l(x)); if (p === false) return 0n; const q = truth(r(x)); return q === false ? 0n : p === null || q === null ? null : 1n; } };
      case 'OR': return { f: x => { const p = truth(l(x)); if (p === true) return 1n; const q = truth(r(x)); return q === true ? 1n : p === null || q === null ? null : 0n; } };
      case '||': {
        const max = this.db.functions.maxLength;
        return { f: x => {
          const p = l(x), q = r(x);
          if (p === null || q === null) return null;
          const t = toText(p), u = toText(q);
          if (t.length + u.length > max) throw new SqlError('string or blob too big', 18);
          return t + u;
        } };
      }
      case '->': return { f: x => arrow(l(x), r(x), true), json: true };
      case '->>': return { f: x => arrow(l(x), r(x), false) };
      case '&': case '|': case '<<': case '>>': return { f: x => {
        const p = l(x), q = r(x);
        if (p === null || q === null) return null;
        const i = toInt(p), j = toInt(q);
        if (op === '&') return i & j;
        if (op === '|') return i | j;
        const by = op === '<<' ? j : -j; // a negative shift goes the other way
        return by >= 64n ? 0n : by <= -64n ? (i < 0n ? -1n : 0n) : by >= 0n ? BigInt.asIntN(64, i << by) : i >> -by;
      } };
      case '+': case '-': case '*': case '/': case '%': return { f: x => {
        const p = l(x), q = r(x);
        return p === null || q === null ? null : arithmetic(op, toNumber(p), toNumber(q), p, q);
      } };
      default: { const c = this.comparison(op, a, b); return { f: x => boolean(c(l(x), x)) }; }
    }
  }

  /** (a, b) = (c, d), (a, b) < (c, d), and either side as a subquery. */
  private rowComparison(e: Expr & { k: 'bin' }, s: Scope): Compiled {
    const { op } = e, sides = [e.a, e.b].map(side => {
      if (side.k === 'row') { const items = side.items.map(i => this.compile(i, s)); return { n: items.length, items, row: (x: Context) => items.map(i => i.f(x)) }; }
      if (side.k !== 'sub') throw new SqlError('row value misused');
      const q = this.subquery(side.select, s);
      return { n: q.fields.length, items: q.fields.map((f): Compiled => ({ f: () => null, affinity: f.affinity, collation: f.collation })), row: (x: Context) => q.one(x) ?? q.fields.map(() => null) };
    });
    const [a, b] = sides;
    if (a.n !== b.n || !['=', '<>', '<', '<=', '>', '>=', 'IS', 'IS NOT'].includes(op)) throw new SqlError('row value misused');
    let right: Value = null;
    const by = (o: string) => a.items.map((c, i) => this.comparison(o, c, { ...b.items[i], f: () => right })), equal = by(op.startsWith('IS') ? 'IS' : '='), strict = by(op[0] === '>' ? '>' : '<');
    return { f: x => {
      const l = a.row(x), r = b.row(x);
      let unknown = false;
      for (let i = 0; i < a.n; i++) {
        right = r[i];
        const eq = equal[i](l[i], x);
        if (eq === true) continue;
        if (op === '=' || op === '<>' || op.startsWith('IS')) { if (eq === null) { unknown = true; continue; } return boolean(op === '<>' || op === 'IS NOT'); }
        return boolean(eq === null ? null : strict[i](l[i], x));
      }
      return unknown ? null : boolean(['=', 'IS', '<=', '>='].includes(op));
    } };
  }

  private in(e: Expr & { k: 'in' }, s: Scope): Compiled {
    if (e.a.k === 'row') {
      if (!e.select) throw new SqlError('row value misused');
      const items = e.a.items.map(i => this.compile(i, s)), q = this.subquery(e.select, s);
      if (q.fields.length !== items.length) throw new SqlError(`sub-select returns ${q.fields.length} columns - expected ${items.length}`);
      let right: Value = null;
      const equal = items.map((c, i) => this.comparison('=', c, { ...q.fields[i], f: () => right }));
      return { f: x => {
        const l = items.map(i => i.f(x));
        let unknown = false;
        for (const row of q.all(x)) {
          let all: boolean | null = true;
          for (let i = 0; i < items.length && all !== false; i++) { right = row[i]; const eq = equal[i](l[i], x); if (eq !== true) all = eq; }
          if (all === true) return boolean(!e.not);
          unknown ||= all === null;
        }
        return unknown ? null : boolean(e.not);
      } };
    }
    const a = this.compile(e.a, s);
    if (e.select) {
      const q = this.subquery(e.select, s), collation = a.collation ?? q.fields[0].collation ?? 'BINARY';
      if (q.fields.length !== 1) throw new SqlError(`sub-select returns ${q.fields.length} columns - expected 1`);
      const [toA, toB] = conversions(a.affinity, q.fields[0].affinity), key = {};
      const make = (x: Context) => { const set = new Set<string>(); let nulls = false; for (const [v] of q.all(x)) if (v === null) nulls = true; else { const k = keyOf(toB ? applyAffinity(v, toB) : v, collation); if (!q.correlated) this.db.charge(2 * k.length + 32); set.add(k); } return { set, nulls }; };
      return { f: x => {
        const { set, nulls } = q.correlated ? make(x) : this.kept(key, () => make(x));
        const v = a.f(x);
        if (set.size === 0 && !nulls) return boolean(e.not);
        if (v === null) return null;
        return set.has(keyOf(toA ? applyAffinity(v, toA) : v, collation)) ? boolean(!e.not) : nulls ? null : boolean(e.not);
      } };
    }
    const list = e.list!.map(i => this.compile(i, s)), affinity = NUMERIC.has(a.affinity) ? 'NUMERIC' : a.affinity === 'TEXT' ? 'TEXT' : null;
    const collation = collationOf(a);
    const convert = (v: Value) => affinity ? applyAffinity(v, affinity) : v, fixed = e.list!.every(i => i.k === 'lit' || i.k === 'param'), key = {};
    return { f: x => {
      if (list.length === 0) return boolean(e.not);
      const v = a.f(x);
      if (v === null) return null;
      let found = false, nulls = false;
      if (fixed) {
        const known = this.kept(key, () => { const values = list.map(i => convert(i.f(x))); return { set: new Set(values.map(i => i === null ? '' : keyOf(i, collation))), nulls: values.includes(null) }; });
        found = known.set.has(keyOf(v, collation));
        nulls = known.nulls;
      } else for (const i of list) { const w = convert(i.f(x)); if (w === null) nulls = true; else if (compare(v, w, collation) === 0) { found = true; break; } }
      return found ? boolean(!e.not) : nulls ? null : boolean(e.not);
    } };
  }

  private call(e: Expr & { k: 'fn' }, s: Scope): Compiled {
    const { name } = e, wrong = () => new SqlError(`wrong number of arguments to function ${name}()`);
    if (e.over !== undefined) return this.windowCall(e, s);
    if (RANKING.has(name)) throw new SqlError(`misuse of window function ${name}()`);
    if (isAggregate(e)) {
      const def = AGGREGATES.get(name)!, list = s.aggregates;
      if (!list) throw new SqlError(`misuse of aggregate: ${name}()`);
      if (e.args.length < def.min || e.args.length > def.max || (e.star && name !== 'count')) throw wrong();
      s.aggregates = null; // no aggregate inside an aggregate
      try {
        const args = e.args.map(a => this.compile(a, s)), filter = e.filter && this.compile(e.filter, s).f, order = e.order.map(o => this.sortKey(o, s)), at = list.length;
        if (e.distinct && args.length !== 1) throw new SqlError('DISTINCT aggregates must have exactly one argument');
        list.push({ make: () => this.collector(name, args, e.distinct, order, filter), extreme: name === 'max' ? 1 : name === 'min' ? -1 : 0 });
        return { f: x => x.aggregates[at], json: def.json, collation: undefined };
      } finally { s.aggregates = list; }
    }
    const args = e.args.map(a => this.compile(a, s)), fs = args.map(a => a.f), json = args.map(a => a.json === true);
    if (e.star || e.distinct || e.filter || e.order.length > 0) throw new SqlError(`${name}() is not an aggregate function`);
    // the ones that may not compute all their arguments
    if (name === 'coalesce' || name === 'ifnull') {
      if (args.length < 2 || (name === 'ifnull' && args.length > 2)) throw wrong();
      return { f: x => { for (const f of fs) { const v = f(x); if (v !== null) return v; } return null; } };
    }
    if (name === 'iif' || name === 'if') { if (args.length < 2 || args.length > 3) throw wrong(); return { f: x => truth(fs[0](x)) ? fs[1](x) : fs[2]?.(x) ?? null }; }
    if (name === 'changes' || name === 'total_changes' || name === 'last_insert_rowid' || name === 'sqlite_version' || name === 'sqlite_source_id') { if (args.length > 0) throw wrong(); return { f: () => this.db.special(name, [])! }; }
    if ((name === 'min' || name === 'max' || name === 'nullif') && args.length >= 2) {
      const collation = args.find(a => a.explicit)?.collation ?? args.find(a => a.collation && a.collation !== 'BINARY')?.collation ?? 'BINARY';
      if (name === 'nullif') { if (args.length !== 2) throw wrong(); return { f: x => { const v = fs[0](x); return compare(v, fs[1](x), collation) === 0 ? null : v; } }; }
      return { f: x => {
        let best: Value = null;
        for (const [i, f] of fs.entries()) { const v = f(x); if (v === null) return null; if (i === 0 || (name === 'max' ? compare(v, best, collation) > 0 : compare(v, best, collation) < 0)) best = v; }
        return best;
      } };
    }
    const def = SCALARS.get(name), host = this.db.functions;
    if (!def) throw new SqlError(name === 'load_extension' ? 'load_extension() is not available in this machine' : `no such function: ${name}`);
    if (args.length < def.min || args.length > def.max) throw wrong();
    // what json_extract takes out of JSON is JSON again when it is a list or an object. shortcut: so is a text that looks like one
    const taken = e.args.map(a => a.k === 'fn' && a.name === 'json_extract'), given = taken.includes(true) ? (v: Value[]) => json.map((j, i) => j || (taken[i] && typeof v[i] === 'string' && /^[[{]/.test(v[i] as string))) : () => json;
    return { f: x => { this.db.tick(1); const values = fs.map(f => f(x)); return def.call(values, host, given(values)); }, json: def.json };
  }

  private collector(name: string, args: Compiled[], distinct: boolean, order: SortKey[], filter?: Fn): Collector {
    const { db } = this, collation = args[0]?.collation ?? 'BINARY';
    // these two follow the column's collation, which the function itself doesn't know
    if (name === 'min' || name === 'max') {
      let best: Value = null;
      return { step: x => {
        if (filter && !truth(filter(x))) return false;
        const v = args[0].f(x);
        if (v === null || (best !== null && (name === 'max' ? compare(v, best, collation) <= 0 : compare(v, best, collation) >= 0))) return false;
        best = v;
        return true;
      }, result: () => best };
    }
    const state: Aggregate = AGGREGATES.get(name)!.start(db.functions), json = args.map(a => a.json === true), seen = distinct ? new Set<string>() : null, held: { keys: Value[]; values: Value[] }[] = [];
    return {
      step: x => {
        if (filter && !truth(filter(x))) return false;
        const values = args.map(a => a.f(x));
        if (seen) { const key = keyOf(values[0], collation); if (seen.has(key)) return false; db.charge(2 * key.length + 32); seen.add(key); }
        if (order.length > 0) { db.charge(weigh(values)); held.push({ keys: order.map(o => o.f(x)), values }); } else { if (GATHERS.test(name)) db.charge(weigh(values)); state.step(values, json); }
        return false;
      },
      result: () => {
        if (order.length > 0) { held.sort((a, b) => bySortKeys(order, a.keys, b.keys)); for (const h of held.splice(0)) state.step(h.values, json); }
        return state.result();
      },
    };
  }

  // ---------- subqueries ----------

  private subquery(select: Select, s: Scope) {
    const scope = new Scope(s), query = this.select(select, scope), key = {}, { correlated } = scope;
    const { db } = this, again = function* (x: Context) { const mark = db.mark(); try { yield* query.run(x); } finally { db.settle(mark); } };
    const all = (x: Context): Iterable<Row> => correlated ? again(x) : this.kept(key, () => new Lazy(query.run(x), db));
    return { fields: query.fields, correlated, all, one: (x: Context): Row | undefined => { for (const row of all(x)) return row; return undefined; } };
  }

  /** Compiles a query. `scope` is an empty one, inside the scope around the query; it learns whether the query is correlated. */
  select(q: Select, scope: Scope): Query {
    if (++this.depth > 200) throw new SqlError('subqueries or views are nested too deeply');
    this.db.tick(20);
    this.db.charge(1000); // a view of views of views is a lot of query in little SQL
    try {
      const outer = q.with.length > 0 ? new Scope(scope.up, { up: scope.ctes, ctes: new Map() }) : new Scope(scope.up, scope.ctes);
      const inner = (s: Scope) => { if (s.correlated) scope.correlated = true; };
      for (const cte of q.with) {
        const name = cte.name.toLowerCase();
        if (outer.ctes!.ctes.has(name)) throw new SqlError(`duplicate WITH table name: ${cte.name}`);
        outer.ctes!.ctes.set(name, { cte, scope: new Scope(scope.up, outer.ctes), recursive: q.recursive || true, self: null });
      }
      if (q.cores.length === 1) {
        const s = new Scope(outer.up, outer.ctes), query = this.core(q.cores[0], s, q.order, q);
        inner(s);
        return query;
      }
      const parts = q.cores.map(c => { const s = new Scope(outer.up, outer.ctes), part = this.core(c, s, [], null); inner(s); return part; });
      const fields = parts[0].fields.map((f, i) => ({ ...f, collation: f.collation ?? parts.find(p => p.fields[i]?.collation)?.fields[i].collation }));
      for (const [i, p] of parts.entries()) if (p.fields.length !== fields.length) throw new SqlError(`SELECTs to the left and right of ${q.ops[i - 1]} do not have the same number of result columns`);
      const collations = fields.map(f => ({ collation: f.collation ?? 'BINARY', desc: false }));
      const keyFor = (row: Row) => row.map((v, i) => keyOf(v, collations[i].collation)).join(','), { db } = this;
      const combine = function* (up: Context | null): Generator<Row> {
        const add = (set: Map<string, Row>, rows: Iterable<Row>) => { for (const row of rows) { const key = keyFor(row); if (!set.has(key)) { db.charge(weigh(row) + 2 * key.length); set.set(key, row); } } return set; };
        // the part before the last operator that isn't UNION ALL is gathered; the rest streams
        const last = q.ops.findLastIndex(o => o !== 'UNION ALL');
        if (last >= 0) {
          let set = add(new Map(), parts[0].run(up)), plain: Row[] | null = null;
          for (let i = 0; i <= last; i++) {
            const rows = parts[i + 1].run(up), op = q.ops[i];
            if (op === 'UNION ALL') { plain ??= [...set.values()]; for (const row of rows) { db.charge(weigh(row)); plain.push(row); } continue; }
            if (plain) { set = add(new Map(), plain); plain = null; }
            if (op === 'UNION') for (const [key, row] of add(new Map(), rows)) set.set(key, row); // of 1 and 1.0, SQLite gives the later one
            else { const other = add(new Map(), rows); for (const key of [...set.keys()]) if (other.has(key) !== (op === 'INTERSECT')) set.delete(key); }
          }
          yield* [...set.values()].sort((a, b) => compareKeys(collations, a, b));
        } else yield* parts[0].run(up);
        for (let i = Math.max(1, last + 2); i < parts.length; i++) yield* parts[i].run(up);
      };
      if (q.order.length === 0) return { fields, run: this.limited(q, outer, combine) };
      const order = q.order.map(({ expr, desc, nullsLast }, n): SortKey => {
        const bare = expr.k === 'collate' ? expr.a : expr;
        let at = bare.k === 'lit' && typeof bare.v === 'bigint' ? Number(bare.v) - 1 : -1;
        if (bare.k === 'col') for (const p of parts) if ((at = p.fields.findIndex(f => same(f.name, bare.name))) >= 0) break;
        if (at < 0 || at >= fields.length) throw new SqlError(bare.k === 'lit' ? `${ordinal(n + 1)} ORDER BY term out of range - should be between 1 and ${fields.length}` : `${ordinal(n + 1)} ORDER BY term does not match any column in the result set`);
        return { f: x => x.rows[0][at], desc, nullsLast, collation: expr.k === 'collate' ? expr.c : fields[at].collation ?? 'BINARY' };
      });
      const sorted = function* (up: Context | null): Generator<Row> {
        const rows: Row[] = [];
        for (const row of combine(up)) { db.charge(weigh(row)); rows.push(row); }
        db.tick(rows.length);
        yield* rows.sort((a, b) => bySortKeys(order, order.map(o => o.f({ rows: [a] } as never)), order.map(o => o.f({ rows: [b] } as never))));
      };
      return { fields, run: this.limited(q, outer, sorted) };
    } finally { this.depth--; }
  }

  private limited(q: Pick<Select, 'limit' | 'offset'>, s: Scope, run: Query['run']): Query['run'] {
    if (!q.limit) return run;
    const none = new Scope(s.up, s.ctes), limit = this.compile(q.limit, none).f, offset = q.offset ? this.compile(q.offset, none).f : null;
    const whole = (f: Fn, up: Context | null): bigint => {
      const v = applyAffinity(f({ rows: [], up, aggregates: [], windows: [] }), 'NUMERIC'), n = typeof v === 'number' ? exactInt(v) : v;
      if (typeof n !== 'bigint') throw new SqlError('datatype mismatch', 20);
      return n;
    };
    return function* (up) {
      let left = whole(limit, up), skip = offset ? whole(offset, up) : 0n;
      if (left === 0n) return;
      for (const row of run(up)) { if (skip-- > 0n) continue; yield row; if (--left === 0n) return; }
    };
  }

  private sortKey({ expr, desc, nullsLast }: Order, s: Scope): SortKey { const c = this.compile(expr, s); return { f: c.f, collation: c.collation ?? 'BINARY', desc, nullsLast }; }

  // ---------- FROM ----------

  /** One table of FROM: its fields, and its rows for a given context. */
  private table(source: Source, s: Scope): { fields: Field[]; rowid: boolean; schema?: string; table?: Table; rows: (x: Context) => Iterable<Row>; equal?: (x: Context, at: number, c: Collation, v: Value) => readonly Row[] } {
    const fromQuery = (query: Query, correlated: boolean, key: object) => {
      // the query in FROM sees the queries around this one, not the tables beside it
      const reals = query.fields.flatMap((f, i) => f.affinity === 'REAL' ? [i] : []);
      const run = reals.length === 0 ? query.run : function* (up: Context | null) { for (const row of query.run(up)) yield reals.some(i => typeof row[i] === 'bigint') ? row.map((v, i) => typeof v === 'bigint' && reals.includes(i) ? Number(v) : v) : row; }; // UNION may bring whole numbers into a REAL column
      const lazy = (x: Context) => correlated ? this.perRun(x, key, () => new Lazy(run(x.up), this.db)) : this.kept(key, () => new Lazy(run(x.up), this.db));
      return { fields: query.fields, rowid: false, rows: lazy, equal: (x: Context, at: number, c: Collation, v: Value) => lazy(x).equal(at, c, v) };
    };
    if (source.select) {
      const inner = new Scope(s.up, s.ctes), query = this.select(source.select, inner);
      if (inner.correlated) s.correlated = true;
      return fromQuery({ ...query, fields: distinctNames(query.fields) }, inner.correlated, {});
    }
    const name = source.name!;
    if (source.args || /^(json_each|json_tree|generate_series)$/i.test(name)) return this.tableFunction(source, s);
    if (source.schema === undefined) for (let c = s.ctes; c; c = c.up) {
      const use = c.ctes.get(name.toLowerCase());
      if (use) return this.cte(use, s, fromQuery);
    }
    const schema = source.schema ?? this.home, found = this.db.resolve(schema, name);
    if (!found) { const p = /^pragma_/i.test(name) ? this.tableFunction(source, s) : null; if (p) return p; throw new SqlError(`no such table: ${schema ? schema + '.' : ''}${name}`); }
    if (found.table) {
      const { table } = found, fields = table.columns.map((c): Field => ({ name: c.name, affinity: c.affinity, collation: c.collation }));
      return { fields, rowid: !table.withoutRowid, schema: found.database.name, table, rows: () => table.sorted(), equal: (_x, at, c, v) => table.equal(at === fields.length ? -1 : at, c, v) };
    }
    if (found.rows) { const { fields, rows } = found.rows; return { fields, rowid: true, rows }; }
    const query = this.view(found.view!, found.database.name, name);
    return { ...fromQuery({ fields: query.fields, run: () => query.run(null) }, false, {}), schema: found.database.name };
  }

  view(view: { columns?: string[]; select: Select }, database: string, name: string): Query {
    if (this.views.includes(view)) throw new SqlError(`view ${name} is circularly defined`);
    const { home } = this;
    this.home = database === 'temp' ? undefined : database;
    this.views.push(view);
    try {
      const { fields, run } = this.select(view.select, new Scope(null));
      if (view.columns && view.columns.length !== fields.length) throw new SqlError(`expected ${view.columns.length} columns for '${name}' but got ${fields.length}`);
      return { fields: view.columns ? fields.map((f, i) => ({ ...f, name: view.columns![i] })) : distinctNames(fields), run };
    } finally { this.views.pop(); this.home = home; }
  }

  /** Something kept for one run of a query: a correlated query in FROM runs again for each row around it. */
  private perRun<T>(x: Context, key: object, make: () => T): T {
    const kept = (x as { kept?: Map<object, unknown> }).kept ??= new Map();
    if (!kept.has(key)) kept.set(key, make());
    return kept.get(key) as T;
  }

  private cte(use: CteUse, s: Scope, fromQuery: (q: Query, correlated: boolean, key: object) => ReturnType<Compiler['table']>): ReturnType<Compiler['table']> {
    if (use.self) { const { self } = use; return { fields: self.fields, rowid: false, rows: () => self.rows }; } // the recursive part reading itself
    if (!use.query) {
      const { cte } = use, { select } = cte;
      const named = (fields: Field[]) => {
        if (cte.columns && cte.columns.length !== fields.length) throw new SqlError(`table ${cte.name} has ${fields.length} values for ${cte.columns.length} columns`);
        return cte.columns ? fields.map((f, i) => ({ ...f, name: cte.columns![i] })) : distinctNames(fields);
      };
      const reads = select.cores.findIndex(c => c.from.some(f => f.schema === undefined && f.name !== undefined && same(f.name, cte.name)));
      if (reads > 0) use.query = this.recursive(use, reads, named);
      else if (reads === 0) throw new SqlError(`circular reference: ${cte.name}`);
      else { const query = this.select(select, use.scope); use.query = { fields: named(query.fields), run: query.run }; }
    }
    if (use.scope.correlated) s.correlated = true;
    return fromQuery(use.query, use.scope.correlated, use);
  }

  /** WITH RECURSIVE: the first parts give rows, and the others run again for each row until there are no new ones. */
  private recursive(use: CteUse, first: number, named: (f: Field[]) => Field[]): Query {
    const { select } = use.cte, base = this.select({ ...select, cores: select.cores.slice(0, first), ops: select.ops.slice(0, first - 1), order: [], limit: undefined, offset: undefined }, use.scope), fields = named(base.fields);
    if (select.ops.slice(first - 1).some(o => o !== select.ops[first - 1]) || !select.ops[first - 1].startsWith('UNION')) throw new SqlError(`circular reference: ${use.cte.name}`);
    const self = { fields, rows: [] as Row[] }, distinct = select.ops[first - 1] === 'UNION';
    use.self = self;
    let steps: Query[];
    try {
      steps = select.cores.slice(first).map(c => { const s = new Scope(use.scope.up, use.scope.ctes), step = this.core(c, s, [], null); if (s.correlated) use.scope.correlated = true; return step; });
    } finally { use.self = null; }
    if (steps.some(p => p.fields.length !== fields.length)) throw new SqlError(`SELECTs to the left and right of ${select.ops[first - 1]} do not have the same number of result columns`);
    const order = select.order.map(({ expr, desc, nullsLast }): SortKey => {
      const at = expr.k === 'lit' && typeof expr.v === 'bigint' ? Number(expr.v) - 1 : expr.k === 'col' ? fields.findIndex(f => same(f.name, expr.name)) : -1;
      if (at < 0 || at >= fields.length) throw new SqlError('1st ORDER BY term does not match any column in the result set');
      return { f: x => x.rows[0][at], desc, nullsLast, collation: fields[at].collation ?? 'BINARY' };
    }), { db } = this, compiler = this;
    const run = function* (up: Context | null): Generator<Row> {
      const seen = new Set<string>();
      let queue: Row[] = [], head = 0;
      const add = (rows: Iterable<Row>) => {
        for (const row of rows) {
          if (distinct) { const key = row.map((v, i) => keyOf(v, fields[i].collation)).join(','); if (seen.has(key)) continue; db.charge(2 * key.length + 32); seen.add(key); }
          db.charge(weigh(row));
          queue.push(row);
        }
      };
      add(base.run(up));
      while (head < queue.length) {
        db.tick(1);
        if (order.length > 0) { // the next one in order, not the next one found
          let best = head;
          db.tick(queue.length - head);
          const key = (r: Row) => order.map(o => o.f({ rows: [r] } as never));
          for (let i = head + 1; i < queue.length; i++) if (bySortKeys(order, key(queue[i]), key(queue[best])) < 0) best = i;
          queue.splice(head, 0, ...queue.splice(best, 1));
        }
        const row = queue[head++];
        db.charge(-weigh(row));
        yield row;
        if (head > 1000) { queue = queue.slice(head); head = 0; }
        self.rows = [row];
        // what the last round kept was made from other rows
        for (const s of steps) { compiler.forget(use); add([...s.run(up)]); self.rows = [row]; }
      }
    };
    return { fields, run: this.limited(select, use.scope, run) };
  }
  /** Drops what is kept, except the results of WITH tables that are being read. */
  private forget(use: CteUse): void { for (const key of this.cache.keys()) if (key !== use && !('cte' in key)) this.cache.delete(key); }

  private tableFunction(source: Source, s: Scope): ReturnType<Compiler['table']> {
    const name = source.name!.toLowerCase(), args = (source.args ?? []).map(a => this.compile(a, s).f), { db } = this;
    const fields = (...names: string[]): Field[] => names.map(n => ({ name: n }));
    if (name === 'json_each' || name === 'json_tree') {
      if (args.length < 1 || args.length > 2) throw new SqlError(`wrong number of arguments to function ${name}()`);
      return { fields: fields('key', 'value', 'type', 'atom', 'id', 'parent', 'fullkey', 'path'), rowid: false, rows: x => { const v = args.map(a => a(x)); return v[0] === null || v[1] === null ? [] : jsonRows(v[0], v[1], name === 'json_tree', db.functions); } };
    }
    if (name === 'generate_series') {
      if (args.length < 1 || args.length > 3) throw new SqlError('generate_series() takes START, STOP and STEP');
      return { fields: fields('value'), rowid: false, *rows(x) {
        const [from, to = 4294967295n, by = 1n] = args.map(a => a(x));
        if (from === null || to === null || by === null) return;
        const end = toInt(to), step = toInt(by) || 1n;
        for (let i = toInt(from); step > 0n ? i <= end : i >= end; i += step) yield [i];
      } };
    }
    if (name.startsWith('pragma_')) {
      const found = db.pragmaTable(name.slice(7), args.map(() => null));
      if (found) return { fields: found.fields, rowid: false, rows: x => db.pragmaTable(name.slice(7), args.map(a => a(x)))!.rows };
    }
    if (!db.resolve(source.schema, name)) throw new SqlError(`no such table: ${source.name}`);
    throw new SqlError(`'${source.name}' is not a function`);
  }

  /** Puts the tables of FROM into the scope, and returns what goes through their rows. `where` is looked at for equalities that find rows faster. */
  private from(sources: Source[], s: Scope, where: Expr | undefined): (x: Context) => Generator<void> {
    const { db } = this, outer = sources.some(f => f.join === 'right' || f.join === 'full');
    const levels = sources.map(source => {
      const t = this.table(source, s), i = s.tables.length, shared = new Map<string, number>(), alias = source.alias ?? source.name ?? '';
      const using = source.natural ? t.fields.filter(f => s.tables.some(o => o.fields.some(g => same(f.name, g.name)))).map(f => f.name) : source.using ?? [];
      const equalities = using.map(name => {
        const at = t.fields.findIndex(f => same(f.name, name)), j = s.tables.findIndex(o => o.fields.some(g => same(g.name, name)));
        if (at < 0 || j < 0) throw new SqlError(`cannot join using column ${name} - column not present in both tables`);
        const left = this.column({ k: 'col', name, quoted: false, start: 0, end: 0, depth: 1 }, s);
        shared.set(name.toLowerCase(), j);
        const right: Compiled = { f: x => x.rows[i][at] ?? null, affinity: t.fields[at].affinity, collation: t.fields[at].collation }, equal = this.comparison('=', left, right);
        return { test: (x: Context) => boolean(equal(left.f(x), x)), level: i, probe: probe(right, at, left, t.fields.length) };
      });
      s.tables.push({ alias, schema: t.schema, fields: t.fields, rowid: t.rowid, key: t.table && t.table.ipk >= 0 ? t.table.ipk : undefined, shared });
      return { ...t, join: source.join, equalities, empty: Array(t.fields.length + 1).fill(null) as Row, on: source.on, tests: [] as Condition[], after: [] as Fn[], probe: null as Probe | null };
    });
    const condition = (e: Expr): Condition => {
      const uses = s.uses = new Set<number>();
      try {
        const { f: test } = this.compile(e, s), level = Math.max(-1, ...uses);
        let found: Probe | undefined;
        // column = something from the tables before it
        if (e.k === 'bin' && e.op === '=' && e.a.k !== 'row' && e.b.k !== 'row') for (const [a, b] of [[e.a, e.b], [e.b, e.a]]) {
          if (found || a.k !== 'col' || level < 0) continue;
          const at = this.position(a, s, level);
          if (at === null) continue;
          uses.clear();
          const other = this.compile(b, s);
          if (![...uses].includes(level)) found = probe(this.compile(a, s), at, other, levels[level].fields.length, collationOf(...(a === e.a ? [this.compile(a, s), other] : [other, this.compile(a, s)]) as [Compiled, Compiled]));
        }
        return { test, level, probe: found };
      } finally { s.uses = null; }
    };
    levels.forEach((l, i) => {
      const own = [...l.equalities, ...(l.on ? conjuncts(l.on).map(condition) : [])];
      for (const c of own) if (c.level > i) throw new SqlError('ON clause references tables to its right');
      // an inner join's condition is a filter; an outer join's decides what matches
      l.tests = own;
      if (l.join === 'inner' || l.join === 'left') l.probe = own.find(c => c.level === i && c.probe)?.probe ?? null;
    });
    const last = levels.length - 1, before: Fn[] = [];
    for (const c of where ? conjuncts(where).map(condition) : []) {
      if (outer && last >= 0) levels[last].after.push(c.test);
      else if (c.level < 0) before.push(c.test);
      else { const l = levels[c.level]; if (l.join === 'inner') { l.probe ??= c.probe ?? null; l.tests.push(c); } else l.after.push(c.test); }
    }
    const passes = (all: Fn[], x: Context) => { for (const f of all) if (!truth(f(x))) return false; return true; };
    const stages = levels.reduce<(x: Context) => Generator<void>>((prev, l, i) => {
      const tests = l.tests.map(t => t.test), { after, join, probe: p, empty } = l;
      const nulls = join === 'left' || join === 'full', right = join === 'right' || join === 'full';
      return function* (x) {
        const matched = right ? new Set<Row>() : null;
        for (const _ of prev(x)) {
          let any = false;
          const rows = p && l.equal ? l.equal(x, p.at, p.collation, p.value(x)) : l.rows(x);
          for (const row of rows) {
            db.tick(1);
            x.rows[i] = row;
            if (!passes(tests, x)) continue;
            any = true;
            matched?.add(row);
            if (passes(after, x)) yield;
          }
          if (nulls && !any) { x.rows[i] = empty; if (passes(after, x)) yield; }
        }
        if (matched) {
          for (let j = 0; j < i; j++) x.rows[j] = levels[j].empty;
          for (const row of l.rows(x)) { db.tick(1); if (!matched.has(row)) { x.rows[i] = row; if (passes(after, x)) yield; } }
        }
      };
    }, function* () { yield; });
    return function* (x) { if (passes(before, x)) yield* stages(x); };
  }

  /** Which column of table `level` an expression is, or null. */
  private position(e: Expr & { k: 'col' }, s: Scope, level: number): number | null {
    const t = s.tables[level];
    if (e.table !== undefined ? !same(t.alias, e.table) : t.shared.has(e.name.toLowerCase())) return null;
    const at = t.fields.findIndex(f => same(f.name, e.name));
    if (at >= 0) return s.tables.some((o, i) => i !== level && e.table === undefined && o.shared.has(e.name.toLowerCase())) ? null : at;
    return t.rowid && ROWID.test(e.name) ? t.fields.length : null;
  }

  // ---------- one SELECT ----------

  /** The result columns with the stars filled in. */
  columns(list: ResultColumn[], s: Scope): { expr: Expr; name: string; alias?: string }[] {
    return list.flatMap((c): { expr: Expr; name: string; alias?: string }[] => {
      if (!c.star) return [{ expr: c.expr!, alias: c.alias, name: c.alias ?? (c.expr!.k === 'col' ? this.fieldName(c.expr!, s) ?? c.text : c.text) }];
      const tables = s.tables.filter(t => c.table === undefined || same(t.alias, c.table));
      if (tables.length === 0) throw new SqlError(c.table === undefined ? 'no tables specified' : `no such table: ${c.table}`);
      return tables.flatMap(t => t.fields.filter(f => !(c.table === undefined && t.shared.has(f.name.toLowerCase()))).map(f => {
        const i = s.tables.indexOf(t), at = t.fields.indexOf(f), twin = c.table === undefined && s.tables.some(o => o.shared.has(f.name.toLowerCase()));
        // a field by its place: two tables may have the same alias
        const expr: Expr = { k: 'col', name: f.name, table: twin ? undefined : t.alias, quoted: false, start: 0, end: 0, depth: 1 };
        return { expr: Object.assign(expr, twin ? {} : { place: [i, at] }), name: f.name };
      }));
    });
  }
  private fieldName(e: Expr & { k: 'col' }, s: Scope): string | undefined {
    for (let scope: Scope | null = s; scope; scope = scope.up) for (const t of scope.tables) if (e.table === undefined || same(t.alias, e.table)) { const f = t.fields.find(f => same(f.name, e.name)); if (f) return f.name; if (t.rowid && t.key !== undefined && ROWID.test(e.name)) return t.fields[t.key].name; }
    return undefined;
  }

  output(c: { expr: Expr; name: string }, s: Scope): Compiled {
    const place = (c.expr as { place?: [number, number] }).place;
    if (!place) return this.compile(c.expr, s);
    const [i, at] = place, f = s.tables[i].fields[at];
    s.uses?.add(i);
    return { f: x => x.rows[i][at] ?? null, affinity: f.affinity, collation: f.collation, json: f.json };
  }

  private core(q: Core, s: Scope, orders: Order[], limit: Select | null): Query {
    if (q.values) {
      const rows = q.values.map(r => r.map(e => this.compile(e, s)));
      const run: Query['run'] = function* (up) { for (const r of rows) { const x: Context = { rows: [], up, aggregates: [], windows: [] }; yield r.map(c => c.f(x)); } };
      return { fields: rows[0].map((_, i) => ({ name: `column${i + 1}` })), run: limit ? this.limited(limit, s, run) : run };
    }
    const { db } = this;
    s.named = q.windows;
    // aliases first, since WHERE may use them; stars need the tables
    for (const c of q.columns) if (c.alias !== undefined && c.expr) s.aliases.set(c.alias.toLowerCase(), c.expr);
    const rows = this.from(q.from, s, q.where), columns = this.columns(q.columns, s), aggregates: NonNullable<Scope['aggregates']> = [], windows: WindowCall[] = [];
    const nth = (e: Expr, what: string, n: number): Expr | null => {
      if (e.k === 'un' && e.op === '-' && e.a.k === 'lit' && typeof e.a.v === 'bigint') e = { ...e.a, v: -e.a.v };
      if (e.k !== 'lit' || typeof e.v !== 'bigint') return null;
      if (e.v < 1n || e.v > BigInt(columns.length)) throw new SqlError(`${ordinal(n + 1)} ${what} BY term out of range - should be between 1 and ${columns.length}`);
      return columns[Number(e.v) - 1].expr;
    };
    const groups = q.group.map((e, n) => { const c = { expr: nth(e, 'GROUP', n) ?? e, name: '' }; return this.output(c, s); });
    s.aggregates = aggregates;
    s.windows = windows;
    const results = columns.map(c => this.output(c, s)), having = q.having ? this.compile(q.having, s).f : null;
    const order = orders.map((o, n): SortKey & { at: number } => {
      const bare = o.expr.k === 'collate' ? o.expr.a : o.expr, { desc, nullsLast } = o;
      let at = bare.k === 'lit' && nth(bare, 'ORDER', n) ? Number(bare.v as bigint) - 1 : -1;
      if (at < 0 && bare.k === 'col' && bare.table === undefined) at = columns.findIndex(c => c.alias !== undefined && same(c.alias, bare.name));
      if (at < 0) { const c = this.compile(o.expr, s); return { f: c.f, collation: c.collation ?? 'BINARY', desc, nullsLast, at }; }
      return { f: results[at].f, collation: (o.expr.k === 'collate' ? o.expr.c : results[at].collation) ?? 'BINARY', desc, nullsLast, at };
    });
    s.aggregates = s.windows = null;
    const grouped = groups.length > 0 || aggregates.length > 0;
    if (having && !grouped) throw new SqlError('HAVING clause on a non-aggregate query');
    const empties = s.tables.map(t => Array(t.fields.length + 1).fill(null) as Row);
    const fields = columns.map((c, i): Field => ({ name: c.name, affinity: results[i].affinity, collation: results[i].collation, json: results[i].json }));

    /** A context for each result row: one a row, or one a group. */
    const contexts = function* (up: Context | null): Generator<Context> {
      const x: Context = { rows: [], up, aggregates: [], windows: [] };
      if (!grouped) { for (const _ of rows(x)) yield x; return; }
      const all = new Map<string, { keys: Value[]; rows: Row[]; states: Collector[] }>(), extremes = aggregates.filter(a => a.extreme !== 0).length;
      const start = (keys: Value[], first: Row[]) => ({ keys, rows: first, states: aggregates.map(a => a.make()) });
      for (const _ of rows(x)) {
        const keys = groups.map(g => g.f(x)), key = keys.map((v, i) => keyOf(v, groups[i].collation)).join(',');
        let g = all.get(key);
        if (!g) { db.charge(weigh(keys) + 2 * key.length + 100 * aggregates.length); all.set(key, g = start(keys, x.rows.slice())); }
        for (let i = 0; i < aggregates.length; i++) if (g.states[i].step(x) && extremes === 1) g.rows = x.rows.slice(); // the other columns come from the row with the min or max
      }
      if (groups.length === 0 && all.size === 0) all.set('', start([], empties));
      const by = groups.map(g => ({ collation: g.collation ?? 'BINARY' as const, desc: false }));
      db.tick(all.size);
      for (const g of [...all.values()].sort((a, b) => compareKeys(by, a.keys, b.keys))) {
        const y: Context = { rows: g.rows, up, aggregates: g.states.map(c => c.result()), windows: [] };
        if (!having || truth(having(y))) yield y;
      }
    };
    const windowed = windows.length === 0 ? contexts : (up: Context | null) => this.windowed(windows, contexts(up));
    const seenBy = (row: Row) => row.map((v, i) => keyOf(v, fields[i].collation)).join(',');
    const run = function* (up: Context | null): Generator<Row> {
      const seen = q.distinct ? new Set<string>() : null, held: { keys: Value[]; row: Row }[] = [];
      for (const x of windowed(up)) {
        const row = results.map(r => r.f(x));
        if (seen) { const key = seenBy(row); if (seen.has(key)) continue; db.charge(2 * key.length + 32); seen.add(key); }
        if (order.length === 0) { yield row; continue; }
        db.charge(weigh(row) + 16 * order.length);
        held.push({ keys: order.map(o => o.at >= 0 ? row[o.at] : o.f(x)), row });
      }
      if (order.length === 0) return;
      db.tick(held.length);
      held.sort((a, b) => bySortKeys(order, a.keys, b.keys));
      for (const h of held) yield h.row;
    };
    return { fields, run: limit ? this.limited(limit, s, run) : run };
  }

  // ---------- window functions ----------

  private windowCall(e: Expr & { k: 'fn' }, s: Scope): Compiled {
    const list = s.windows;
    if (!list) throw new SqlError(`misuse of window function ${e.name}()`);
    if (!RANKING.has(e.name) && !AGGREGATES.has(e.name)) throw new SqlError(`${e.name}() may not be used as a window function`);
    if (e.distinct) throw new SqlError('DISTINCT is not supported for window functions');
    const named = (name: string): Window => { const w = s.named.get(name); if (!w) throw new SqlError(`no such window: ${name}`); return w.base !== undefined ? extend(w) : w; };
    const extend = (w: Window): Window => { const base = named(w.base!); return { partition: base.partition, order: w.order.length > 0 ? w.order : base.order, frame: w.frame ?? base.frame }; };
    const w = typeof e.over === 'string' ? named(e.over) : e.over!.base !== undefined ? extend(e.over!) : e.over!;
    const range: Record<string, [number, number]> = { row_number: [0, 0], rank: [0, 0], dense_rank: [0, 0], percent_rank: [0, 0], cume_dist: [0, 0], ntile: [1, 1], lag: [1, 3], lead: [1, 3], first_value: [1, 1], last_value: [1, 1], nth_value: [2, 2] };
    const [min, max] = range[e.name] ?? [AGGREGATES.get(e.name)!.min, AGGREGATES.get(e.name)!.max];
    if (e.args.length < min || e.args.length > max) throw new SqlError(`wrong number of arguments to function ${e.name}()`);
    s.windows = null; // no window inside a window
    try {
      const { frame } = w, bound = (b?: Bound) => b?.n && this.compile(b.n, s).f, order = w.order.map(o => this.sortKey(o, s));
      if (frame && frame.unit === 'RANGE' && (frame.from.n || frame.to.n) && order.length !== 1) throw new SqlError('RANGE with offset PRECEDING/FOLLOWING requires one ORDER BY expression');
      if (frame && ((frame.from.kind === 'following' && !frame.from.n) || (frame.to.kind === 'preceding' && !frame.to.n))) throw new SqlError('unsupported frame specification');
      const at = list.push({ name: e.name, args: e.args.map(a => this.compile(a, s)), partition: w.partition.map(p => this.compile(p, s)), order, frame, from: bound(frame?.from), to: bound(frame?.to), filter: e.filter && this.compile(e.filter, s).f }) - 1;
      return { f: x => x.windows[at], json: AGGREGATES.get(e.name)?.json };
    } finally { s.windows = list; }
  }

  private windowed(calls: WindowCall[], source: Generator<Context>): Context[] {
    const { db } = this, all: Context[] = [];
    for (const x of source) { db.charge(64 + 8 * x.rows.length); all.push({ rows: x.rows.slice(), up: x.up, aggregates: x.aggregates, windows: [] }); }
    let first: Context[] | null = null;
    calls.forEach((c, n) => {
      const by: SortKey[] = [...c.partition.map(p => ({ f: p.f, collation: p.collation ?? 'BINARY' as const, desc: false, nullsLast: false })), ...c.order], parts = c.partition.length;
      const rows = all.map(x => ({ x, keys: by.map(k => k.f(x)) }));
      db.tick(rows.length);
      rows.sort((a, b) => bySortKeys(by, a.keys, b.keys));
      first ??= rows.map(r => r.x);
      for (let from = 0, to: number; from < rows.length; from = to) {
        for (to = from + 1; to < rows.length && bySortKeys(by.slice(0, parts), rows[from].keys, rows[to].keys) === 0;) to++;
        const values = this.window(c, rows.slice(from, to).map(r => ({ x: r.x, keys: r.keys.slice(parts) })));
        for (let i = from; i < to; i++) rows[i].x.windows[n] = values[i - from];
      }
    });
    return first ?? all;
  }

  /** A window function's values for the rows of one partition, which are in order. */
  private window(c: WindowCall, rows: { x: Context; keys: Value[] }[]): Value[] {
    const { db } = this, n = rows.length, arg = (i: number, x: Context) => c.args[i].f(x);
    // the first and the last (exclusive) of the rows that sort the same as each
    const start: number[] = Array(n), end: number[] = Array(n), groupOf: number[] = Array(n);
    for (let i = 0, g = 0; i < n; g++) { let j = i + 1; while (j < n && bySortKeys(c.order, rows[i].keys, rows[j].keys) === 0) j++; for (let k = i; k < j; k++) { start[k] = i; end[k] = j; groupOf[k] = g; } i = j; }
    const each = (f: (i: number) => Value) => rows.map((_, i) => { db.tick(1); return f(i); });
    switch (c.name) {
      case 'row_number': return each(i => BigInt(i + 1));
      case 'rank': return each(i => BigInt(start[i] + 1));
      case 'dense_rank': return each(i => BigInt(groupOf[i] + 1));
      case 'percent_rank': return each(i => n === 1 ? 0 : start[i] / (n - 1));
      case 'cume_dist': return each(i => end[i] / n);
      case 'ntile': {
        const k = Number(toInt(arg(0, rows[0].x)));
        if (k <= 0) throw new SqlError('argument of ntile must be a positive integer');
        const size = Math.floor(n / k), big = n % k; // the first `big` parts have one more
        return each(i => BigInt(i < big * (size + 1) ? Math.floor(i / (size + 1)) + 1 : big + Math.floor((i - big * (size + 1)) / size) + 1));
      }
      case 'lag': case 'lead': return each(i => {
        const { x } = rows[i], by = c.args.length > 1 ? Number(toInt(arg(1, x))) : 1, at = c.name === 'lag' ? i - by : i + by;
        return at >= 0 && at < n ? arg(0, rows[at].x) : c.args.length > 2 ? arg(2, x) : null;
      });
    }
    const bounds = this.frame(c, rows, start, end, groupOf);
    if (c.name === 'first_value' || c.name === 'last_value' || c.name === 'nth_value') return each(i => {
      const [from, to] = bounds(i);
      let at = c.name === 'last_value' ? to - 1 : from;
      if (c.name === 'nth_value') { const k = arg(1, rows[i].x); if (typeof k !== 'bigint' || k < 1n) throw new SqlError('second argument to nth_value must be a positive integer'); at = from + Number(k) - 1; }
      return at >= from && at < to ? arg(0, rows[at].x) : null;
    });
    // an aggregate: added to while the frame only grows, else computed again
    let state = this.collector(c.name, c.args, false, [], c.filter), a = 0, b = 0, value: Value = state.result();
    return each(i => {
      let [from, to] = bounds(i);
      if (to < from) to = from;
      if (from === a && to === b) return value;
      if (from !== a || to < b) { state = this.collector(c.name, c.args, false, [], c.filter); a = b = from; }
      for (; b < to; b++) { db.tick(1); state.step(rows[b].x); }
      return value = state.result();
    });
  }

  /** The rows a window function sees from row i: from, and up to but not including. */
  private frame(c: WindowCall, rows: { x: Context; keys: Value[] }[], start: number[], end: number[], groupOf: number[]): (i: number) => [number, number] {
    const n = rows.length, { frame } = c, clamp = (i: number) => Math.max(0, Math.min(n, i));
    if (!frame) return i => [0, end[i]];
    const offset = (f: Fn | undefined, i: number, what: string): number => {
      const v = f!(rows[i].x), m = v === null || typeof v === 'string' ? NaN : Number(v);
      if (!(m >= 0) || (frame.unit !== 'RANGE' && !Number.isInteger(m))) throw new SqlError(`frame ${what} offset must be a non-negative ${frame.unit === 'RANGE' ? 'number' : 'integer'}`);
      return m;
    };
    const side = (b: Bound, f: Fn | undefined, i: number, ending: boolean): number => {
      if (b.kind === 'current') return frame.unit === 'ROWS' ? (ending ? i + 1 : i) : ending ? end[i] : start[i];
      if (!b.n) return b.kind === 'preceding' ? 0 : n;
      const by = offset(f, i, ending ? 'ending' : 'starting') * (b.kind === 'preceding' ? -1 : 1);
      if (frame.unit === 'ROWS') return clamp(i + by + (ending ? 1 : 0));
      if (frame.unit === 'GROUPS') { const g = groupOf[i] + by; let j = 0; while (j < n && (ending ? groupOf[j] <= g : groupOf[j] < g)) { this.db.tick(1); j++; } return j; }
      const { desc } = c.order[0], v = rows[i].keys[0];
      if (v === null || typeof v === 'string' || v instanceof Uint8Array) return ending ? end[i] : start[i];
      const limit = Number(v) + (desc ? -by : by);
      let j = 0;
      const inside = (k: Value) => { if (k === null) return desc !== true; if (typeof k !== 'bigint' && typeof k !== 'number') return desc === true; const d = desc ? limit - Number(k) : Number(k) - limit; return ending ? d <= 0 : d < 0; };
      while (j < n && inside(rows[j].keys[0])) { this.db.tick(1); j++; }
      return j;
    };
    return i => [side(frame.from, c.from, i, false), side(frame.to, c.to, i, true)];
  }
}

/** RAISE(IGNORE): the row the trigger ran for is left alone. */
export class SkipRow extends Error {}

interface Probe { at: number; collation: Collation; value: Fn }
interface Condition { test: Fn; level: number; probe?: Probe }

/** A way to find a column's rows by an equal value; undefined when the column's own values would have to be converted first. */
function probe(column: Compiled, at: number, other: Compiled, width: number, collation = collationOf(column, other)): Probe | undefined {
  const [own, theirs] = conversions(column.affinity, other.affinity);
  if (own || at > width) return undefined;
  return { at, collation, value: theirs ? x => applyAffinity(other.f(x), theirs) : other.f };
}

const conjuncts = (e: Expr): Expr[] => {
  const all: Expr[] = [];
  for (; e.k === 'bin' && e.op === 'AND'; e = e.a) all.push(e.b);
  return [...all, e].reverse();
};

function arithmetic(op: string, a: bigint | number, b: bigint | number, p: Value, q: Value): Value {
  if (op === '%') {
    const m = toInt(typeof p === 'number' ? p : a), d = toInt(typeof q === 'number' ? q : b);
    if (d === 0n) return null;
    return typeof a === 'number' || typeof b === 'number' ? Number(m % d) : m % d;
  }
  if (typeof a === 'bigint' && typeof b === 'bigint') {
    if (op === '/' && b === 0n) return null;
    const n = op === '+' ? a + b : op === '-' ? a - b : op === '*' ? a * b : a / b;
    if (fits(n)) return n;
  }
  const x = Number(a), y = Number(b), r = op === '+' ? x + y : op === '-' ? x - y : op === '*' ? x * y : y === 0 ? NaN : x / y;
  return Number.isNaN(r) ? null : r;
}

function bySortKeys(order: readonly SortKey[], a: readonly Value[], b: readonly Value[]): number {
  for (let i = 0; i < order.length; i++) {
    const { collation, desc, nullsLast } = order[i], x = a[i], y = b[i];
    if (x === null || y === null) { if (x === y) continue; return (x === null) === nullsLast ? 1 : -1; }
    const c = compare(x, y, collation);
    if (c !== 0) return desc ? -c : c;
  }
  return 0;
}

const ordinal = (n: number) => n + (n % 100 > 10 && n % 100 < 14 ? 'th' : ['th', 'st', 'nd', 'rd'][n % 10] ?? 'th');
