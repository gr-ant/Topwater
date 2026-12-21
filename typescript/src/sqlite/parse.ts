import { SqlError, fits, type Collation, type Value } from './values.js';

/** SQL text to a syntax tree, one statement at a time. */

// ---------- the tree ----------

export type Expr = { start: number; end: number; depth: number } & (
  | { k: 'lit'; v: Value }
  | { k: 'param'; name: string; index: number }
  | { k: 'col'; schema?: string; table?: string; name: string; quoted: boolean } // quoted: "name", a string when there is no such column
  | { k: 'un'; op: '-' | '+' | '~' | 'NOT'; a: Expr }
  | { k: 'bin'; op: string; a: Expr; b: Expr }
  | { k: 'like'; op: 'LIKE' | 'GLOB'; not: boolean; a: Expr; b: Expr; escape?: Expr }
  | { k: 'between'; not: boolean; a: Expr; low: Expr; high: Expr }
  | { k: 'in'; not: boolean; a: Expr; list?: Expr[]; select?: Select }
  | { k: 'case'; base?: Expr; whens: [Expr, Expr][]; other?: Expr }
  | { k: 'cast'; a: Expr; type: string }
  | { k: 'collate'; a: Expr; c: Collation }
  | { k: 'null'; not: boolean; a: Expr }
  | { k: 'fn'; name: string; args: Expr[]; star: boolean; distinct: boolean; order: Order[]; filter?: Expr; over?: Window | string }
  | { k: 'exists'; select: Select }
  | { k: 'sub'; select: Select }
  | { k: 'row'; items: Expr[] }
  | { k: 'raise'; how: string; message?: string });
export interface Order { expr: Expr; desc: boolean; nullsLast: boolean }
export interface Bound { kind: 'preceding' | 'following' | 'current'; n?: Expr } // no n: unbounded
export interface Window { base?: string; partition: Expr[]; order: Order[]; frame?: { unit: 'ROWS' | 'RANGE' | 'GROUPS'; from: Bound; to: Bound } }
export interface Source {
  schema?: string; name?: string; alias?: string; select?: Select; args?: Expr[];
  join: 'inner' | 'left' | 'right' | 'full'; natural: boolean; on?: Expr; using?: string[];
}
export interface ResultColumn { star?: boolean; table?: string; expr?: Expr; alias?: string; text: string }
export interface Core { distinct: boolean; columns: ResultColumn[]; from: Source[]; where?: Expr; group: Expr[]; having?: Expr; windows: Map<string, Window>; values?: Expr[][] }
export interface Cte { name: string; columns?: string[]; select: Select }
export interface Select { with: Cte[]; recursive: boolean; cores: Core[]; ops: ('UNION' | 'UNION ALL' | 'INTERSECT' | 'EXCEPT')[]; order: Order[]; limit?: Expr; offset?: Expr }

export type Conflict = 'ABORT' | 'ROLLBACK' | 'FAIL' | 'IGNORE' | 'REPLACE';
export interface IndexedColumn { expr: Expr; collate?: Collation; desc: boolean }
export interface Reference { table: string; columns?: string[]; onDelete: string; onUpdate: string }
export interface ColumnDef { name: string; type: string; notNull?: Conflict; primary?: { desc: boolean; auto: boolean; conflict: Conflict }; unique?: Conflict; default?: { expr: Expr; text: string }; collate?: Collation; start: number; end: number } // start, end: its place in the SQL
export interface Assign { columns: string[]; expr: Expr }
export interface Upsert { target?: IndexedColumn[]; where?: Expr; set?: Assign[]; setWhere?: Expr }
export interface TableDef {
  columns: ColumnDef[]; uniques: { columns: IndexedColumn[]; primary: boolean; conflict: Conflict }[];
  checks: { name?: string; expr: Expr; text: string }[]; foreign: { columns: string[]; ref: Reference }[]; withoutRowid: boolean; strict: boolean;
  close: number; // where the closing parenthesis is
}
type Named = { schema?: string; name: string };
export type Statement =
  | { k: 'select'; select: Select }
  | { k: 'insert'; into: Named; alias?: string; columns?: string[]; select?: Select; conflict: Conflict | null; upserts: Upsert[]; returning?: ResultColumn[]; with: Cte[]; recursive: boolean }
  | { k: 'update'; table: Named; alias?: string; set: Assign[]; from: Source[]; where?: Expr; order: Order[]; limit?: Expr; offset?: Expr; conflict: Conflict | null; returning?: ResultColumn[]; with: Cte[]; recursive: boolean }
  | { k: 'delete'; table: Named; alias?: string; where?: Expr; order: Order[]; limit?: Expr; offset?: Expr; returning?: ResultColumn[]; with: Cte[]; recursive: boolean }
  | { k: 'table'; table: Named; temp: boolean; exists: boolean; def?: TableDef; as?: Select; sql: string }
  | { k: 'index'; index: Named; table: string; unique: boolean; exists: boolean; columns: IndexedColumn[]; where?: Expr; sql: string }
  | { k: 'view'; view: Named; temp: boolean; exists: boolean; columns?: string[]; select: Select; sql: string }
  | { k: 'trigger'; trigger: Named; temp: boolean; exists: boolean; time: 'BEFORE' | 'AFTER' | 'INSTEAD'; event: 'INSERT' | 'UPDATE' | 'DELETE'; of?: string[]; table: string; when?: Expr; body: Statement[]; sql: string }
  | { k: 'virtual'; module: string }
  | { k: 'drop'; type: 'table' | 'index' | 'view' | 'trigger'; what: Named; exists: boolean }
  | { k: 'alter'; table: Named; rename?: string; column?: { from: string; to: string }; add?: { def: TableDef; text: string }; drop?: string }
  | { k: 'begin' } | { k: 'commit' } | { k: 'rollback'; to?: string } | { k: 'savepoint'; name: string } | { k: 'release'; name: string }
  | { k: 'pragma'; schema?: string; name: string; value?: string }
  | { k: 'attach'; file: string | null; schema: string } | { k: 'detach'; schema: string }
  | { k: 'vacuum'; into: boolean } | { k: 'analyze' };

/** A parsed statement: its parameters' names by position, and where the text after it starts. */
export interface Parsed { statement: Statement | null; params: string[]; next: number }

// ---------- words ----------

interface Token { t: 'id' | 'quoted' | 'str' | 'num' | 'blob' | 'op' | 'param' | 'end'; v: string; up: string; start: number; end: number }

const TOKEN = /[ \t\n\f\r]+|--[^\n]*|\/\*|([A-Za-z_\u0080-\uffff][A-Za-z0-9_$\u0080-\uffff]*)|(0[xX][0-9a-fA-F]+|(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)|(\?\d*|[:@$][A-Za-z0-9_$\u0080-\uffff]+)|(->>|->|\|\||<<|>>|<=|>=|<>|==|!=|[-+*/%&|~<>=(),.;])/y;
// words that can't be a name without quotes, so that `from t where` doesn't name t "where"
const RESERVED = new Set(('ADD ALL ALTER AND AS AUTOINCREMENT BETWEEN CASE CHECK COLLATE COMMIT CONSTRAINT CREATE DEFAULT DEFERRABLE DELETE DISTINCT DROP ELSE ESCAPE EXCEPT EXISTS FOREIGN FROM GROUP HAVING IN INDEX INSERT INTERSECT INTO IS ISNULL '
  + 'JOIN LIMIT NOT NOTHING NOTNULL NULL ON OR ORDER PRIMARY REFERENCES RETURNING SELECT SET TABLE THEN TO TRANSACTION UNION UNIQUE UPDATE USING VALUES WHEN WHERE').split(' '));
// words SQLite takes as names, but that end a table's name when they follow one
const NOT_ALIAS = new Set('CROSS FULL INNER LEFT NATURAL OUTER RIGHT WINDOW INDEXED'.split(' '));
const KEYWORDS = new Set([...RESERVED, ...NOT_ALIAS, ...('ABORT ACTION AFTER ALWAYS ANALYZE ASC ATTACH BEFORE BEGIN BY CASCADE CAST COLUMN CONFLICT CURRENT CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP DATABASE DEFERRED DESC DETACH DO EACH END EXCLUDE EXCLUSIVE EXPLAIN FAIL FILTER FIRST FOLLOWING FOR '
  + 'GENERATED GLOB GROUPS IF IGNORE IMMEDIATE INITIALLY INSTEAD KEY LAST LIKE MATCH MATERIALIZED NO NULLS OF OFFSET OTHERS OVER PARTITION PLAN PRAGMA PRECEDING QUERY RAISE RANGE RECURSIVE REGEXP REINDEX RELEASE RENAME REPLACE RESTRICT ROLLBACK ROW ROWS SAVEPOINT TEMP TEMPORARY TIES TRIGGER UNBOUNDED VACUUM VIEW VIRTUAL WITH WITHOUT').split(' ')]);
export const isKeyword = (word: string) => KEYWORDS.has(word.toUpperCase());

/** The words of an SQL text. */
export function* tokens(sql: string, from: number): Generator<Token> {
  for (let i = from; i < sql.length;) {
    const c = sql[i];
    if (c === "'" || c === '"' || c === '`' || c === '[') {
      const close = c === '[' ? ']' : c;
      let j = i + 1, doubled = false;
      for (;; j++) {
        j = sql.indexOf(close, j);
        if (j < 0) throw new SqlError(`unrecognized token: "${sql.slice(i)}"`);
        if (c === '[' || sql[j + 1] !== close) break;
        doubled = true;
        j++;
      }
      const v = doubled ? sql.slice(i + 1, j).replaceAll(close + close, close) : sql.slice(i + 1, j);
      yield { t: c === "'" ? 'str' : 'quoted', v, up: '', start: i, end: j + 1 };
      i = j + 1;
      continue;
    }
    if ((c === 'x' || c === 'X') && sql[i + 1] === "'") {
      const j = sql.indexOf("'", i + 2), v = sql.slice(i + 2, j);
      if (j < 0 || v.length % 2 || /[^0-9a-fA-F]/.test(v)) throw new SqlError(`unrecognized token: "${sql.slice(i, j < 0 ? undefined : j + 1)}"`);
      yield { t: 'blob', v, up: '', start: i, end: j + 1 };
      i = j + 1;
      continue;
    }
    TOKEN.lastIndex = i;
    const m = TOKEN.exec(sql);
    if (!m || (m[2] && /[A-Za-z0-9_$]/.test(sql[i + m[0].length] ?? ''))) throw new SqlError(`unrecognized token: "${m ? /^[\w.$]+/.exec(sql.slice(i))![0] : c}"`);
    if (m[0] === '/*') { const j = sql.indexOf('*/', i + 2); i = j < 0 ? sql.length : j + 2; continue; }
    const end = i + m[0].length;
    if (m[1]) yield { t: 'id', v: m[1], up: m[1].toUpperCase(), start: i, end };
    else if (m[2]) yield { t: 'num', v: m[2], up: '', start: i, end };
    else if (m[3]) yield { t: 'param', v: m[3], up: '', start: i, end };
    else if (m[4]) yield { t: 'op', v: m[4], up: m[4], start: i, end };
    i = end;
  }
  yield { t: 'end', v: '', up: '', start: sql.length, end: sql.length };
}

/** Whether the text is one or more whole statements: it ends in a semicolon that isn't inside a string, comment or trigger. */
export function isComplete(sql: string): boolean {
  try {
    let done = false, words = 0, create = false, trigger = false, last = '', before = '';
    for (const { t, up } of tokens(sql, 0)) {
      if (t === 'end') break;
      if (up === ';') {
        done = !trigger || (last === 'END' && before === ';');
        if (done) { words = 0; create = trigger = false; }
      } else {
        done = false;
        words++;
        if (up === 'EXPLAIN' && words === 1) words = 0;
        if (words === 1) create = up === 'CREATE';
        else if (create && words <= 3 && up === 'TRIGGER') trigger = true;
      }
      before = last;
      last = up;
    }
    return done;
  } catch { return false; } // an open string
}

// ---------- the parser ----------

const MAX_DEPTH = 1000, MAX_NESTING = 200; // the tree's height; how deep parentheses and subqueries go
const BINARY: string[][] = [['OR'], ['AND'], [], ['<', '<=', '>', '>='], ['&', '|', '<<', '>>'], ['+', '-'], ['*', '/', '%'], ['||', '->', '->>']];

export function parse(sql: string, from = 0): Parsed { return new Parser(sql, from).run(); }
/** An expression on its own, such as a column's default. */
export const parseExpr = (sql: string): Expr => new Parser(sql, 0).only();

class Parser {
  private readonly source: Generator<Token>;
  private readonly ahead: Token[] = [];
  private last = 0;
  private nesting = 0;
  private readonly params: string[] = [];

  constructor(private readonly sql: string, private readonly from: number) { this.source = tokens(sql, from); }

  // ---------- tokens ----------

  private peek(n = 0): Token { while (this.ahead.length <= n) this.ahead.push(this.source.next().value as Token ?? { t: 'end', v: '', up: '', start: this.sql.length, end: this.sql.length }); return this.ahead[n]; }
  private next(): Token { const t = this.peek(); this.ahead.shift(); this.last = t.end; return t; }
  private is(...words: string[]): boolean { return words.every((w, i) => { const t = this.peek(i); return (t.t === 'id' || t.t === 'op') && t.up === w; }); }
  private take(...words: string[]): boolean { if (!this.is(...words)) return false; words.forEach(() => this.next()); return true; }
  private bad(t = this.peek()): never { throw new SqlError(t.t === 'end' ? 'incomplete input' : `near "${this.sql.slice(t.start, t.end)}": syntax error`); }
  private need(...words: string[]): void { for (const w of words) if (!this.take(w)) this.bad(); }
  private oneOf<T extends string>(...words: T[]): T { for (const w of words) if (this.take(w)) return w; return this.bad(); }
  private isName(t = this.peek()): boolean { return t.t === 'quoted' || t.t === 'str' || (t.t === 'id' && !RESERVED.has(t.up)); }
  private name(): string { return this.isName() ? this.next().v : this.bad(); }
  private list<T>(item: () => T): T[] { const all = [item()]; while (this.take(',')) all.push(item()); return all; }
  private parens<T>(item: () => T): T[] { this.need('('); const all = this.list(item); this.need(')'); return all; }
  private named(): Named { const name = this.name(); return this.take('.') ? { schema: name, name: this.name() } : { name }; }
  private deeper<T>(f: () => T): T {
    if (++this.nesting > MAX_NESTING) throw new SqlError(`nested too deeply (at most ${MAX_NESTING})`);
    try { return f(); } finally { this.nesting--; }
  }

  run(): Parsed {
    while (this.take(';')) { /* empty statements */ }
    if (this.peek().t === 'end') return { statement: null, params: [], next: this.sql.length };
    const statement = this.statement();
    if (this.peek().t !== 'end' && !this.is(';')) this.bad();
    this.take(';');
    return { statement, params: this.params, next: this.last };
  }

  only(): Expr { const e = this.expr(); if (this.peek().t !== 'end') this.bad(); return e; }

  // ---------- statements ----------

  private statement(): Statement {
    if (this.is('EXPLAIN')) throw new SqlError('EXPLAIN is not available in this machine: queries run without a query plan');
    const ctes = this.withClause(), t = this.peek();
    if (ctes.with.length > 0 && !['SELECT', 'VALUES', 'INSERT', 'REPLACE', 'UPDATE', 'DELETE'].includes(t.up)) this.bad();
    if (t.t !== 'id') this.bad();
    switch (t.up) {
      case 'SELECT': case 'VALUES': return { k: 'select', select: this.select(ctes) };
      case 'INSERT': case 'REPLACE': return this.insert(ctes);
      case 'UPDATE': return this.update(ctes);
      case 'DELETE': return this.delete(ctes);
      case 'CREATE': return this.create();
      case 'DROP': {
        this.next();
        const type = this.oneOf('TABLE', 'INDEX', 'VIEW', 'TRIGGER').toLowerCase() as 'table', exists = this.take('IF', 'EXISTS');
        return { k: 'drop', type, what: this.named(), exists };
      }
      case 'ALTER': return this.alter();
      case 'BEGIN': this.next(); this.take('DEFERRED') || this.take('IMMEDIATE') || this.take('EXCLUSIVE'); this.take('TRANSACTION'); return { k: 'begin' };
      case 'COMMIT': case 'END': this.next(); this.take('TRANSACTION'); return { k: 'commit' };
      case 'ROLLBACK': this.next(); this.take('TRANSACTION'); return this.take('TO') ? (this.take('SAVEPOINT'), { k: 'rollback', to: this.name() }) : { k: 'rollback' };
      case 'SAVEPOINT': this.next(); return { k: 'savepoint', name: this.name() };
      case 'RELEASE': this.next(); this.take('SAVEPOINT'); return { k: 'release', name: this.name() };
      case 'PRAGMA': {
        this.next();
        const { schema, name } = this.named(), open = this.take('(');
        if (!open && !this.take('=')) return { k: 'pragma', schema, name: name.toLowerCase() };
        const minus = this.take('-') ? '-' : (this.take('+'), ''), v = this.next();
        if (v.t === 'end' || v.t === 'op') this.bad(v);
        if (open) this.need(')');
        return { k: 'pragma', schema, name: name.toLowerCase(), value: minus + v.v };
      }
      case 'ATTACH': { this.next(); this.take('DATABASE'); const file = this.expr(); this.need('AS'); return { k: 'attach', file: file.k === 'lit' && typeof file.v === 'string' ? file.v : null, schema: this.name() }; }
      case 'DETACH': this.next(); this.take('DATABASE'); return { k: 'detach', schema: this.name() };
      case 'VACUUM': { this.next(); if (this.isName() && !this.is('INTO')) this.next(); const into = this.take('INTO'); if (into) this.expr(); return { k: 'vacuum', into }; }
      case 'ANALYZE': case 'REINDEX': this.next(); if (this.isName()) this.named(); return { k: 'analyze' };
      default: return this.bad();
    }
  }

  private withClause(): { with: Cte[]; recursive: boolean } {
    if (!this.take('WITH')) return { with: [], recursive: false };
    const recursive = this.take('RECURSIVE');
    return { recursive, with: this.list(() => {
      const name = this.name(), columns = this.is('(') ? this.parens(() => this.name()) : undefined;
      this.need('AS');
      this.take('NOT', 'MATERIALIZED') || this.take('MATERIALIZED');
      return { name, columns, select: this.subselect() };
    }) };
  }

  private conflictWord(): Conflict { return this.oneOf('ABORT', 'ROLLBACK', 'FAIL', 'IGNORE', 'REPLACE'); }
  private returning(): ResultColumn[] | undefined { return this.take('RETURNING') ? this.list(() => this.resultColumn()) : undefined; }
  private assigns(): Assign[] {
    this.need('SET');
    return this.list(() => { const columns = this.is('(') ? this.parens(() => this.name()) : [this.name()]; this.need('='); return { columns, expr: this.expr() }; });
  }

  private insert(ctes: { with: Cte[]; recursive: boolean }): Statement {
    const replace = this.next().up === 'REPLACE', conflict = replace ? 'REPLACE' : this.take('OR') ? this.conflictWord() : null;
    this.need('INTO');
    const into = this.named(), alias = this.take('AS') ? this.name() : undefined, columns = this.is('(') ? this.parens(() => this.name()) : undefined;
    const select = this.take('DEFAULT', 'VALUES') ? undefined : this.select(this.withClause(), true), upserts: Upsert[] = [];
    while (this.take('ON', 'CONFLICT')) {
      const u: Upsert = {};
      if (this.is('(')) { u.target = this.parens(() => this.indexedColumn()); if (this.take('WHERE')) u.where = this.expr(); }
      this.need('DO');
      if (!this.take('NOTHING')) { this.need('UPDATE'); u.set = this.assigns(); if (this.take('WHERE')) u.setWhere = this.expr(); }
      upserts.push(u);
    }
    return { k: 'insert', into, alias, columns, select, conflict, upserts, returning: this.returning(), ...ctes };
  }

  private update(ctes: { with: Cte[]; recursive: boolean }): Statement {
    this.next();
    const conflict = this.take('OR') ? this.conflictWord() : null, table = this.named(), alias = this.alias(), set = this.assigns(), from = this.take('FROM') ? this.from_() : [];
    const where = this.take('WHERE') ? this.expr() : undefined, returning = this.returning();
    return { k: 'update', table, alias, set, from, where, conflict, returning, ...this.tail(), ...ctes };
  }

  private delete(ctes: { with: Cte[]; recursive: boolean }): Statement {
    this.next();
    this.need('FROM');
    const table = this.named(), alias = this.alias(), where = this.take('WHERE') ? this.expr() : undefined, returning = this.returning();
    return { k: 'delete', table, alias, where, returning, ...this.tail(), ...ctes };
  }

  private create(): Statement {
    this.next();
    const temp = this.take('TEMP') || this.take('TEMPORARY');
    const unique = this.take('UNIQUE'), what = unique ? this.oneOf('INDEX') : this.oneOf('TABLE', 'INDEX', 'VIEW', 'TRIGGER', 'VIRTUAL');
    if (what === 'VIRTUAL') {
      this.need('TABLE');
      this.take('IF', 'NOT', 'EXISTS');
      this.named();
      this.need('USING');
      const module = this.name();
      while (this.peek().t !== 'end' && !this.is(';')) this.next();
      return { k: 'virtual', module };
    }
    const exists = this.take('IF', 'NOT', 'EXISTS'), schema = this.peek(1).up === '.' ? (() => { const s = this.name(); this.next(); return s; })() : undefined;
    const at = this.peek().start, name = this.name(), id = { schema, name }, sql = () => `CREATE ${unique ? 'UNIQUE ' : ''}${what} ${this.sql.slice(at, this.last)}`;
    switch (what) {
      case 'TABLE': {
        if (this.take('AS')) return { k: 'table', table: id, temp, exists, as: this.select(this.withClause()), sql: '' };
        return { k: 'table', table: id, temp, exists, def: this.tableDef(id.name), sql: sql() };
      }
      case 'INDEX': {
        this.need('ON');
        const table = this.name(), columns = this.parens(() => this.indexedColumn()), where = this.take('WHERE') ? this.expr() : undefined;
        return { k: 'index', index: id, table, unique, exists, columns, where, sql: sql() };
      }
      case 'VIEW': {
        const columns = this.is('(') ? this.parens(() => this.name()) : undefined;
        this.need('AS');
        return { k: 'view', view: id, temp, exists, columns, select: this.select(this.withClause()), sql: sql() };
      }
      default: {
        const time = this.take('BEFORE') ? 'BEFORE' : this.take('INSTEAD', 'OF') ? 'INSTEAD' : (this.take('AFTER') ? 'AFTER' : 'BEFORE');
        const event = this.oneOf('INSERT', 'UPDATE', 'DELETE'), of = event === 'UPDATE' && this.take('OF') ? this.list(() => this.name()) : undefined;
        this.need('ON');
        const table = this.name();
        this.take('FOR', 'EACH', 'ROW');
        const when = this.take('WHEN') ? this.expr() : undefined, body: Statement[] = [];
        this.need('BEGIN');
        while (!this.take('END')) {
          if (!['SELECT', 'VALUES', 'WITH', 'INSERT', 'REPLACE', 'UPDATE', 'DELETE'].includes(this.peek().up)) this.bad();
          body.push(this.statement());
          this.need(';');
        }
        return { k: 'trigger', trigger: id, temp, exists, time, event, of, table, when, body, sql: sql() };
      }
    }
  }

  private indexedColumn(): IndexedColumn {
    const e = this.expr(), desc = !this.take('ASC') && this.take('DESC');
    return e.k === 'collate' ? { expr: e.a, collate: e.c, desc } : { expr: e, desc };
  }

  private onConflict(): Conflict { return this.take('ON', 'CONFLICT') ? this.conflictWord() : 'ABORT'; }

  private table = ''; // being defined
  private tableDef(name: string): TableDef {
    this.table = name;
    const def: TableDef = { columns: [], uniques: [], checks: [], foreign: [], withoutRowid: false, strict: false, close: 0 };
    this.need('(');
    let constraints = false;
    do {
      if (constraints || ['CONSTRAINT', 'PRIMARY', 'UNIQUE', 'CHECK', 'FOREIGN'].includes(this.peek().up)) { constraints = true; this.tableConstraint(def); while (['CONSTRAINT', 'PRIMARY', 'UNIQUE', 'CHECK', 'FOREIGN'].includes(this.peek().up)) this.tableConstraint(def); }
      else this.columnDef(def);
    } while (this.take(','));
    def.close = this.peek().start;
    this.need(')');
    while (this.is('WITHOUT') || this.is('STRICT')) {
      if (this.take('STRICT')) def.strict = true; else { this.need('WITHOUT', 'ROWID'); def.withoutRowid = true; }
      this.take(',');
    }
    return def;
  }

  private tableConstraint(def: TableDef): void {
    const name = this.take('CONSTRAINT') ? this.name() : undefined;
    switch (this.oneOf('PRIMARY', 'UNIQUE', 'CHECK', 'FOREIGN')) {
      case 'PRIMARY': {
        this.need('KEY');
        if (def.uniques.some(u => u.primary) || def.columns.some(c => c.primary)) throw new SqlError(`table "${this.table}" has more than one primary key`);
        def.uniques.push({ primary: true, columns: this.parens(() => { const c = this.indexedColumn(); if (this.take('AUTOINCREMENT')) throw new SqlError('AUTOINCREMENT is only allowed on an INTEGER PRIMARY KEY'); return c; }), conflict: this.onConflict() });
        break;
      }
      case 'UNIQUE': def.uniques.push({ primary: false, columns: this.parens(() => this.indexedColumn()), conflict: this.onConflict() }); break;
      case 'CHECK': this.check(def, name); break;
      case 'FOREIGN': { this.need('KEY'); const columns = this.parens(() => this.name()); this.need('REFERENCES'); def.foreign.push({ columns, ref: this.reference() }); }
    }
  }

  private check(def: TableDef, name?: string): void {
    this.need('(');
    const expr = this.expr();
    def.checks.push({ name, expr, text: this.sql.slice(expr.start, this.last) });
    this.need(')');
    this.onConflict();
  }

  private reference(): Reference {
    const ref: Reference = { table: this.name(), onDelete: 'NO ACTION', onUpdate: 'NO ACTION' };
    if (this.is('(')) ref.columns = this.parens(() => this.name());
    for (;;) {
      if (this.take('ON')) {
        const on = this.oneOf('DELETE', 'UPDATE'), action = this.take('SET', 'NULL') ? 'SET NULL' : this.take('SET', 'DEFAULT') ? 'SET DEFAULT' : this.take('NO', 'ACTION') ? 'NO ACTION' : this.oneOf('CASCADE', 'RESTRICT');
        if (on === 'DELETE') ref.onDelete = action; else ref.onUpdate = action;
      } else if (this.take('MATCH')) this.name();
      else if (this.is('DEFERRABLE') || this.is('NOT', 'DEFERRABLE')) {
        this.take('NOT');
        this.next();
        if (this.take('INITIALLY')) this.oneOf('DEFERRED', 'IMMEDIATE');
      } else return ref;
    }
  }

  private typeName(): string {
    const words: string[] = [];
    while ((this.peek().t === 'id' && !RESERVED.has(this.peek().up) && !this.is('GENERATED')) || this.peek().t === 'quoted' || this.peek().t === 'str') words.push(this.next().v);
    if (words.length > 0 && this.is('(')) {
      const start = this.next().start;
      const number = () => { this.take('-') || this.take('+'); if (!['num', 'id'].includes(this.next().t)) this.bad(); };
      this.list(number);
      this.need(')');
      return words.join(' ') + this.sql.slice(start, this.last);
    }
    return words.join(' ');
  }

  private columnDef(def: TableDef): void {
    const c: ColumnDef = { start: this.peek().start, name: this.name(), type: this.typeName(), end: 0 };
    if (def.columns.some(o => o.name.toLowerCase() === c.name.toLowerCase())) throw new SqlError(`duplicate column name: ${c.name}`);
    def.columns.push(c);
    for (;;) {
      const name = this.take('CONSTRAINT') ? this.name() : undefined;
      if (this.take('PRIMARY', 'KEY')) {
        if (def.uniques.some(u => u.primary) || def.columns.some(o => o.primary)) throw new SqlError(`table "${this.table}" has more than one primary key`);
        const desc = !this.take('ASC') && this.take('DESC'), conflict = this.onConflict();
        c.primary = { desc, conflict, auto: this.take('AUTOINCREMENT') };
      } else if (this.take('NOT', 'NULL')) c.notNull = this.onConflict();
      else if (this.take('NULL')) this.onConflict();
      else if (this.take('UNIQUE')) c.unique = this.onConflict();
      else if (this.take('CHECK')) this.check(def, name);
      else if (this.take('DEFAULT')) {
        const start = this.peek().start;
        let expr: Expr;
        if (this.take('(')) { expr = this.expr(); this.need(')'); } else {
          const sign = this.is('-') || this.is('+') ? this.next() : null, a = this.primary();
          if (a.k !== 'lit' && a.k !== 'fn' && !(a.k === 'col' && !a.table)) this.bad();
          expr = a.k === 'col' ? this.node(a.start, { k: 'lit', v: a.name }) : sign ? this.node(start, { k: 'un', op: sign.v as '-', a }, a) : a;
        }
        c.default = { expr, text: this.sql.slice(start, this.last) };
      } else if (this.take('COLLATE')) c.collate = this.collation();
      else if (this.take('REFERENCES')) def.foreign.push({ columns: [c.name], ref: this.reference() });
      else if (this.is('GENERATED') || this.is('AS')) throw new SqlError('generated columns are not available in this machine; use a view');
      else if (name !== undefined) continue;
      else { c.end = this.last; return; }
    }
  }

  private alter(): Statement {
    this.next();
    this.need('TABLE');
    const table = this.named();
    if (this.take('RENAME')) {
      if (this.take('TO')) return { k: 'alter', table, rename: this.name() };
      this.take('COLUMN');
      const from = this.name();
      this.need('TO');
      return { k: 'alter', table, column: { from, to: this.name() } };
    }
    if (this.take('DROP')) { this.take('COLUMN'); return { k: 'alter', table, drop: this.name() }; }
    this.need('ADD');
    this.take('COLUMN');
    const start = this.peek().start, def: TableDef = { columns: [], uniques: [], checks: [], foreign: [], withoutRowid: false, strict: false, close: 0 };
    this.columnDef(def);
    return { k: 'alter', table, add: { def, text: this.sql.slice(start, this.last) } };
  }

  // ---------- select ----------

  private subselect(): Select { return this.deeper(() => { this.need('('); const s = this.select(this.withClause()); this.need(')'); return s; }); }

  /** `insert`: an ON after the last table starts the insert's ON CONFLICT, not a join's condition. */
  private select(ctes: { with: Cte[]; recursive: boolean }, insert = false): Select {
    const s: Select = { ...ctes, cores: [this.core(insert)], ops: [], order: [] };
    for (;;) {
      const op = this.take('UNION', 'ALL') ? 'UNION ALL' : this.take('UNION') ? 'UNION' : this.take('INTERSECT') ? 'INTERSECT' : this.take('EXCEPT') ? 'EXCEPT' : null;
      if (!op) break;
      if (s.ops.length >= 500) throw new SqlError('too many terms in compound SELECT');
      s.ops.push(op);
      s.cores.push(this.core(insert));
    }
    return Object.assign(s, this.tail());
  }

  private tail(): { order: Order[]; limit?: Expr; offset?: Expr } {
    const order = this.take('ORDER', 'BY') ? this.orders() : [];
    if (!this.take('LIMIT')) return { order };
    const limit = this.expr();
    if (this.take('OFFSET')) return { order, limit, offset: this.expr() };
    return this.take(',') ? { order, offset: limit, limit: this.expr() } : { order, limit };
  }

  private orders(): Order[] {
    return this.list(() => {
      const expr = this.expr(), desc = !this.take('ASC') && this.take('DESC');
      return { expr, desc, nullsLast: this.take('NULLS', 'LAST') || (!this.take('NULLS', 'FIRST') && desc) };
    });
  }

  private core(insert: boolean): Core {
    const core: Core = { distinct: false, columns: [], from: [], group: [], windows: new Map() };
    if (this.take('VALUES')) {
      core.values = this.list(() => this.parens(() => this.expr()));
      if (core.values.some(r => r.length !== core.values![0].length)) throw new SqlError('all VALUES must have the same number of terms');
      return core;
    }
    this.need('SELECT');
    core.distinct = this.take('DISTINCT');
    if (!core.distinct) this.take('ALL');
    core.columns = this.list(() => this.resultColumn());
    if (this.take('FROM')) core.from = this.from_(insert);
    if (this.take('WHERE')) core.where = this.expr();
    if (this.take('GROUP', 'BY')) core.group = this.list(() => this.expr());
    if (this.take('HAVING')) core.having = this.expr();
    if (this.take('WINDOW')) this.list(() => { const name = this.name(); this.need('AS'); core.windows.set(name.toLowerCase(), this.window()); });
    return core;
  }

  private resultColumn(): ResultColumn {
    if (this.take('*')) return { star: true, text: '*' };
    if (this.isName() && this.peek(1).up === '.' && this.peek(2).up === '*') { const table = this.name(); this.next(); this.next(); return { star: true, table, text: '' }; }
    const expr = this.expr(), text = this.sql.slice(expr.start, this.last);
    const alias = this.take('AS') ? this.name() : this.isName() && !this.is('WINDOW') ? this.name() : undefined;
    return { expr, alias, text };
  }

  private alias(): string | undefined { return this.take('AS') ? this.name() : this.isName() && !NOT_ALIAS.has(this.peek().up) ? this.name() : undefined; }

  private from_(insert = false): Source[] {
    const all = [this.source_('inner')].flat();
    for (;;) {
      if (this.take(',')) { all.push(...this.source_('inner')); continue; }
      const natural = this.take('NATURAL');
      let join: Source['join'] = 'inner';
      if (this.take('LEFT')) join = 'left'; else if (this.take('RIGHT')) join = 'right'; else if (this.take('FULL')) join = 'full'; else if (this.take('CROSS') || this.take('INNER')) join = 'inner'; else if (!this.is('JOIN')) { if (natural) this.bad(); return all; }
      if (join !== 'inner') this.take('OUTER');
      this.need('JOIN');
      const [first, ...others] = this.source_(join);
      if (others.length > 0 && join !== 'inner') throw new SqlError('a join in parentheses can only be joined with JOIN or a comma here; use a subquery');
      first.natural = natural;
      all.push(first, ...others);
      const target = others.at(-1) ?? first;
      if (this.is('ON') && !(insert && this.is('ON', 'CONFLICT'))) { this.next(); const on = this.expr(); target.on = target.on ? this.node(on.start, { k: 'bin', op: 'AND', a: target.on, b: on }, target.on, on) : on; }
      else if (this.take('USING')) { if (others.length > 0) this.bad(); first.using = this.parens(() => this.name()); }
    }
  }

  private source_(join: Source['join']): Source[] {
    if (this.is('(')) {
      if (['SELECT', 'VALUES', 'WITH'].includes(this.peek(1).up)) { const select = this.subselect(); return [{ select, alias: this.alias(), join, natural: false }]; }
      return this.deeper(() => { this.next(); const inner = this.from_(); this.need(')'); return inner; });
    }
    const { schema, name } = this.named(), args = this.is('(') ? (this.next(), this.is(')') ? [] : this.list(() => this.expr())) : undefined;
    if (args) this.need(')');
    const alias = this.alias();
    if (this.take('INDEXED', 'BY')) this.name(); else this.take('NOT', 'INDEXED');
    return [{ schema, name, alias, args, join, natural: false }];
  }

  private window(): Window {
    this.need('(');
    const w: Window = { partition: [], order: [] };
    if (this.isName() && !['PARTITION', 'ROWS', 'RANGE', 'GROUPS'].includes(this.peek().up)) w.base = this.name().toLowerCase();
    if (this.take('PARTITION', 'BY')) w.partition = this.list(() => this.expr());
    if (this.take('ORDER', 'BY')) w.order = this.orders();
    if (this.is('ROWS') || this.is('RANGE') || this.is('GROUPS')) {
      const unit = this.next().up as 'ROWS', between = this.take('BETWEEN'), from = this.bound();
      if (between) this.need('AND');
      w.frame = { unit, from, to: between ? this.bound() : { kind: 'current' } };
      if (this.take('EXCLUDE')) throw new SqlError('EXCLUDE in a window is not available in this machine');
    }
    this.need(')');
    return w;
  }

  private bound(): Bound {
    if (this.take('CURRENT', 'ROW')) return { kind: 'current' };
    const n = this.take('UNBOUNDED') ? undefined : this.expr();
    return { kind: this.oneOf('PRECEDING', 'FOLLOWING').toLowerCase() as 'preceding', n };
  }

  // ---------- expressions ----------

  private node<T>(start: number, node: T, ...children: (Expr | undefined)[]): T & { start: number; end: number; depth: number } {
    let depth = 1;
    for (const c of children) if (c && c.depth >= depth) depth = c.depth + 1;
    if (depth > MAX_DEPTH) throw new SqlError(`Expression tree is too large (maximum depth ${MAX_DEPTH})`);
    return { ...node, start, end: this.last, depth };
  }

  private expr(): Expr { return this.deeper(() => this.binary(0)); }

  private binary(level: number): Expr {
    if (level === 2) return this.not();
    if (level === BINARY.length) return this.collated();
    let a = this.binary(level + 1);
    for (;;) {
      const t = this.peek(), op = t.t === 'op' || t.t === 'id' ? t.up : '';
      if (!BINARY[level].includes(op)) return a;
      this.next();
      const b = this.binary(level + 1);
      a = this.node(a.start, { k: 'bin', op, a, b }, a, b);
    }
  }

  private not(): Expr {
    if (this.is('NOT') && !this.is('NOT', 'EXISTS')) { const { start } = this.next(), a = this.deeper(() => this.not()); return this.node(start, { k: 'un', op: 'NOT', a }, a); }
    return this.equality();
  }

  private equality(): Expr {
    let a = this.binary(3);
    for (;;) {
      const { start } = a;
      if (this.take('ISNULL')) { a = this.node(start, { k: 'null', not: false, a }, a); continue; }
      if (this.take('NOTNULL') || this.take('NOT', 'NULL')) { a = this.node(start, { k: 'null', not: true, a }, a); continue; }
      if (this.take('IS')) {
        let not = this.take('NOT');
        if (this.take('DISTINCT', 'FROM')) not = !not;
        const b = this.binary(3);
        a = this.node(start, { k: 'bin', op: not ? 'IS NOT' : 'IS', a, b }, a, b);
        continue;
      }
      const eq = this.is('=') || this.is('==') ? '=' : this.is('<>') || this.is('!=') ? '<>' : null;
      if (eq) { this.next(); const b = this.binary(3); a = this.node(start, { k: 'bin', op: eq, a, b }, a, b); continue; }
      const not = this.is('NOT') && ['LIKE', 'GLOB', 'BETWEEN', 'IN', 'MATCH', 'REGEXP'].includes(this.peek(1).up);
      if (not) this.next();
      if (this.is('LIKE') || this.is('GLOB')) {
        const op = this.next().up as 'LIKE', b = this.binary(3), escape = this.take('ESCAPE') ? this.binary(3) : undefined;
        a = this.node(start, { k: 'like', op, not, a, b, escape }, a, b, escape);
      } else if (this.take('BETWEEN')) {
        const low = this.binary(3);
        this.need('AND');
        const high = this.binary(3);
        a = this.node(start, { k: 'between', not, a, low, high }, a, low, high);
      } else if (this.take('IN')) {
        if (!this.is('(')) {
          const { schema, name } = this.named(); // a table on its own: all its rows
          const core: Core = { distinct: false, columns: [{ star: true, text: '*' }], from: [{ schema, name, join: 'inner', natural: false }], group: [], windows: new Map() };
          a = this.node(start, { k: 'in', not, a, select: { with: [], recursive: false, cores: [core], ops: [], order: [] } }, a);
        } else if (['SELECT', 'VALUES', 'WITH'].includes(this.peek(1).up)) { const select = this.subselect(); a = this.node(start, { k: 'in', not, a, select }, a); }
        else { this.next(); const list = this.is(')') ? [] : this.list(() => this.expr()); this.need(')'); a = this.node(start, { k: 'in', not, a, list }, a, ...list); }
      } else if (this.is('MATCH') || this.is('REGEXP')) throw new SqlError(this.is('MATCH') ? 'unable to use function MATCH in the requested context' : 'no such function: REGEXP');
      else return a;
    }
  }

  private collation(): Collation {
    const name = this.name(), up = name.toUpperCase();
    if (up !== 'BINARY' && up !== 'NOCASE' && up !== 'RTRIM') throw new SqlError(`no such collation sequence: ${name}`);
    return up;
  }

  private collated(): Expr {
    let a = this.unary();
    while (this.take('COLLATE')) a = this.node(a.start, { k: 'collate', a, c: this.collation() }, a);
    return a;
  }

  private unary(): Expr {
    const t = this.peek();
    if (t.t !== 'op' || !'-+~'.includes(t.v)) return this.primary();
    this.next();
    // the smallest integer has no positive twin
    if (t.v === '-' && this.peek().v === '9223372036854775808') { this.next(); return this.node(t.start, { k: 'lit', v: -(1n << 63n) }); }
    const a = this.deeper(() => { let u = this.unary(); while (this.take('COLLATE')) u = this.node(u.start, { k: 'collate', a: u, c: this.collation() }, u); return u; });
    return this.node(t.start, { k: 'un', op: t.v as '-', a }, a);
  }

  private primary(): Expr {
    const t = this.next(), { start } = t;
    switch (t.t) {
      case 'num': return this.node(start, { k: 'lit', v: number(t.v) });
      case 'str': if (this.is('.')) break; return this.node(start, { k: 'lit', v: t.v });
      case 'blob': return this.node(start, { k: 'lit', v: Uint8Array.from(t.v.match(/../g) ?? [], h => parseInt(h, 16)) });
      case 'param': return this.node(start, { k: 'param', name: t.v, index: this.param(t.v) });
      case 'op':
        if (t.v !== '(') this.bad(t);
        if (['SELECT', 'VALUES', 'WITH'].includes(this.peek().up)) return this.deeper(() => { const select = this.select(this.withClause()); this.need(')'); return this.node(start, { k: 'sub', select }); });
        { const items = this.list(() => this.expr()); this.need(')'); return items.length === 1 ? { ...items[0], start, end: this.last } : this.node(start, { k: 'row', items }, ...items); }
      case 'end': this.bad(t);
    }
    if (t.t === 'id') {
      switch (t.up) {
        case 'NULL': return this.node(start, { k: 'lit', v: null });
        case 'CURRENT_DATE': case 'CURRENT_TIME': case 'CURRENT_TIMESTAMP': {
          const now = this.node(start, { k: 'lit', v: 'now' } as const);
          return this.node(start, { k: 'fn', name: t.up === 'CURRENT_DATE' ? 'date' : t.up === 'CURRENT_TIME' ? 'time' : 'datetime', args: [now], star: false, distinct: false, order: [] });
        }
        case 'CAST': { this.need('('); const a = this.expr(); this.need('AS'); const type = this.typeName(); this.need(')'); return this.node(start, { k: 'cast', a, type }, a); }
        case 'NOT': this.need('EXISTS'); { const e = this.node(start, { k: 'exists', select: this.subselect() } as const); return this.node(start, { k: 'un', op: 'NOT', a: e }, e); }
        case 'EXISTS': return this.node(start, { k: 'exists', select: this.subselect() });
        case 'CASE': {
          const base = this.is('WHEN') ? undefined : this.expr(), whens: [Expr, Expr][] = [];
          while (this.take('WHEN')) { const w = this.expr(); this.need('THEN'); whens.push([w, this.expr()]); }
          if (whens.length === 0) this.bad();
          const other = this.take('ELSE') ? this.expr() : undefined;
          this.need('END');
          return this.node(start, { k: 'case', base, whens, other }, base, other, ...whens.flat());
        }
        case 'RAISE': if (this.is('(')) {
          this.next();
          const how = this.oneOf('IGNORE', 'ROLLBACK', 'ABORT', 'FAIL');
          let message: string | undefined;
          if (how !== 'IGNORE') { this.need(','); const m = this.next(); if (m.t !== 'str' && m.t !== 'quoted') this.bad(m); message = m.v; }
          this.need(')');
          return this.node(start, { k: 'raise', how, message });
        }
      }
      if (RESERVED.has(t.up)) this.bad(t);
      if (this.is('(')) return this.call(t);
    }
    // a column: name, table.name or schema.table.name
    const names = [t.v];
    let quoted = t.t === 'quoted';
    while (names.length < 3 && this.take('.')) { quoted = false; names.push(this.isName() ? this.next().v : this.bad()); }
    const [name, table, schema] = names.reverse();
    return this.node(start, { k: 'col', schema, table, name, quoted });
  }

  private call(t: Token): Expr {
    this.next();
    const star = this.take('*'), distinct = !star && this.take('DISTINCT'), args = star || this.is(')') ? [] : this.list(() => this.expr());
    if (args.length > 127) throw new SqlError(`too many arguments on function ${t.v}`);
    const order = this.take('ORDER', 'BY') ? this.orders() : [];
    this.need(')');
    let filter: Expr | undefined, over: Window | string | undefined;
    if (this.take('FILTER')) { this.need('(', 'WHERE'); filter = this.expr(); this.need(')'); }
    if (this.take('OVER')) over = this.is('(') ? this.window() : this.name().toLowerCase();
    return this.node(t.start, { k: 'fn', name: t.v.toLowerCase(), args, star, distinct, order, filter, over }, ...args, filter);
  }

  private param(name: string): number {
    const { params } = this;
    if (name === '?') return params.push('');
    if (name[0] === '?') {
      const n = Number(name.slice(1));
      if (n < 1 || n > 32766) throw new SqlError('variable number must be between ?1 and ?32766');
      while (params.length < n) params.push('');
      params[n - 1] = name;
      return n;
    }
    const i = params.indexOf(name);
    return i >= 0 ? i + 1 : params.push(name);
  }
}

function number(text: string): bigint | number {
  if (/^0x/i.test(text)) {
    const n = BigInt(text);
    if (n >> 64n) throw new SqlError(`hex literal too big: ${text}`);
    return BigInt.asIntN(64, n);
  }
  if (/^\d+$/.test(text)) { const n = BigInt(text); if (fits(n)) return n; }
  return Number(text);
}
