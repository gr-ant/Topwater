// The SQL engine behind `sqlite3`: what real SQLite 3.45.1 answered (sqlite-cases.json, made by sqlite-record.py), its
// limits, and files that real SQLite reads. The command itself is tested by tests/corpus/sqlite3.jsonl.
import { readFileSync, readdirSync, writeFileSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { describe, expect, it } from 'vitest';
import { Shell } from '../src/index.js';
import { Engine } from '../src/sqlite/engine.js';
import { addSqlite } from '../src/sqlite/index.js';
import { SqlError, type Value } from '../src/sqlite/values.js';

type Recorded = null | string | { i: string } | { r: string } | { x: string };
const cases = JSON.parse(readFileSync(new URL('./sqlite-cases.json', import.meta.url), 'utf8')) as [string, string | [string[], Recorded[][]]][][];
const engine = (maxMemory = 256e6) => new Engine({ tick() {}, maxMemory, budget: { used: 0 }, maxLength: 2 << 20 });
const recorded = (v: Value): Recorded => v === null || typeof v === 'string' ? v : typeof v === 'bigint' ? { i: String(v) } : typeof v === 'number' ? { r: String(v) } : { x: Buffer.from(v).toString('hex') };
// Python and JavaScript write the same number differently
const number = (v: Recorded) => v !== null && typeof v === 'object' && 'r' in v ? { r: Number(v.r.replace('inf', 'Infinity')) } : v;

describe('SQL as SQLite 3.45.1 answers it', () => {
  it.each(cases.map((c, i) => [i + 1, c] as const))('script %i', (_, script) => {
    const e = engine();
    for (const [sql, want] of script) {
      let got: typeof want;
      try { const p = e.prepare(sql)!; got = [p.columns, [...p.rows()].map(r => r.map(recorded))]; } catch (x) { if (!(x instanceof SqlError)) throw x; got = x.message; }
      const plain = (a: typeof want) => typeof a === 'string' ? a : [a[0], a[1].map(r => r.map(number))];
      expect(plain(got), sql).toEqual(plain(want));
    }
  });
});

const shell = (options = {}, maxMemoryMb = 32) => addSqlite(new Shell(options), { maxMemoryMb });
const sql = async (s: Shell, text: string, file = ':memory:') => { s.fs.writeText('/tmp/q.sql', text); return s.run(`sqlite3 ${file} < /tmp/q.sql`); };

describe('limits', () => {
  it.each([
    ['rows without end', 'with recursive c(n) as (select 1 union all select n+1 from c) select n from c order by n', /more than 32 MB/],
    ['a table without end', 'create table t(a); insert into t select value from generate_series(1,2000000)', /more than 32 MB/],
    ['groups of long text', "select value%1000, group_concat(printf('%100000d',value)) from generate_series(1,10000) group by 1", /more than 32 MB/],
    ['a long text', "select replace(printf('%1000000d',1),' ',printf('%1000000d',1))", /too big/],
    ['a long blob', 'select randomblob(1000000000)', /too big/],
    ['views of views', 'create view v0 as select 1 a;' + Array.from({ length: 29 }, (_, i) => `create view v${i + 1} as select * from v${i} union all select * from v${i};`).join('') + 'select * from v29', /more than 32 MB/],
    ['a view of itself', 'create view v as select * from v; select * from v', /circularly defined/],
    ['triggers without end', 'pragma recursive_triggers=1; create table t(a); create trigger r after insert on t begin insert into t values(new.a+1); end; insert into t values(1)', /too many levels/],
    ['cascades without end', 'pragma foreign_keys=1; create table t(id integer primary key, up references t(id) on delete cascade); insert into t select value, nullif(value-1,0) from generate_series(1,300); delete from t where id=1', /too many levels/],
    ['brackets', 'select ' + '('.repeat(100_000), /nested too deeply/],
    ['a long sum', 'select 1' + '+1'.repeat(50_000), /too large/],
    ['many columns', `create table t(${Array.from({ length: 2001 }, (_, i) => 'c' + i).join()})`, /too many columns/],
  ])('%s', async (_, text, why) => { const r = await sql(shell(), text + ';\n'); expect(r.exitCode).toBe(1); expect(r.stderr).toMatch(why); });
  it('the time of the call', async () => {
    const s = shell({ maxCallDurationMs: 700 }), started = Date.now();
    await sql(s, 'create table t(a); insert into t values(1);', '/tmp/d.db');
    const r = await sql(s, 'insert into t values(2); insert into t select count(*) from generate_series(1,100000), generate_series(1,100000);', '/tmp/d.db');
    expect(r.exitCode).not.toBe(0);
    expect(Date.now() - started).toBeLessThan(5000);
    expect((await s.run('sqlite3 /tmp/d.db "select a from t"')).stdout).toMatch(/^1\n(2\n)?$/); // whole statements only
  });
  it('gives memory back, also after an error', async () => {
    const s = shell();
    for (let i = 0; i < 4; i++) await sql(s, 'create table t(a); insert into t select value from generate_series(1,70000); select * from nosuch;');
    expect((await sql(s, 'select 1;')).stdout).toBe('1\n');
    const e = engine(8e6);
    e.exec('create table t(a); insert into t values(1)');
    const { used } = e.limits.budget;
    for (let i = 0; i < 50; i++) e.query('select (select count(distinct value) from generate_series(1,2000)) from t');
    expect(e.limits.budget.used).toBe(used);
  });
  it('options are checked', () => { for (const maxMemoryMb of [0, 1.5, 4096, NaN]) expect(() => addSqlite(new Shell(), { maxMemoryMb })).toThrow(RangeError); });
});

describe('nothing reaches the host', () => {
  it.each(["select load_extension('x')", "select readfile('/etc/passwd')", "select writefile('/tmp/x','y')", "select edit('x')", 'pragma temp_store_directory="/"', "vacuum into '/tmp/x'", "attach '/tmp'||'/x' as x", 'create virtual table x using csv(filename="/etc/passwd")'])('%s', async text => {
    expect((await sql(shell(), text + ';')).exitCode).toBe(1);
  });
  it('imports neither Node nor WebAssembly', () => {
    const at = new URL('../src/sqlite/', import.meta.url);
    for (const f of readdirSync(at)) expect(readFileSync(new URL(f, at), 'utf8'), f).not.toMatch(/WebAssembly|wasm|from ['"](?!\.)/i);
  });
});

describe('files', () => {
  it('real SQLite reads what it writes, and the other way round', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'topwater-sqlite-')), file = join(dir, 'd.db');
    try {
      const s = shell();
      await sql(s, "create table t(id integer primary key, a text unique, b real); create index i on t(b desc) where b > 1; create view v as select a from t; create trigger tr after insert on t when new.a='x' begin update t set b=9 where id=new.id; end; create table w(k text, n, primary key(k, n)) without rowid; insert into t(a,b) select 'n'||value, value/2.0 from generate_series(1,3000); insert into w select a, id from t; insert into t(a) values('x'); delete from t where id%7=0;", '/tmp/d.db');
      writeFileSync(file, s.fs.readBytes('/tmp/d.db'));
      const real = new DatabaseSync(file);
      expect(real.prepare('pragma integrity_check').get()).toMatchObject({ integrity_check: 'ok' });
      expect(real.prepare("select count(*) n, sum(id) s, (select b from t where a='x') x, (select count(*) from w) w from t").get()).toMatchObject({ n: 2573, x: 9, w: 3000 });
      real.exec("insert into t(a,b) values('real', 1.5); pragma user_version=7; alter table t add column c default 'q'");
      real.close();
      s.fs.writeBytes('/tmp/d.db', new Uint8Array(readFileSync(file)));
      expect((await s.run("sqlite3 /tmp/d.db \"select a, b, c from t where a='real'; pragma user_version; pragma integrity_check\"")).stdout).toBe('real|1.5|q\n7\nok\n');
    } finally { rmSync(dir, { recursive: true, force: true }); }
  });
  it('a file it does not fully know can be read but not changed', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'topwater-sqlite-')), file = join(dir, 'd.db');
    try {
      const real = new DatabaseSync(file);
      real.exec('create table t(a); insert into t values(5); create virtual table f using fts5(b); create table g(a, b generated always as (a+1))');
      real.close();
      const s = shell(), bytes = new Uint8Array(readFileSync(file));
      s.fs.as(s.options.user).writeBytes('/tmp/d.db', bytes);
      expect((await s.run('sqlite3 /tmp/d.db "select a from t"')).stdout).toBe('5\n');
      const r = await s.run('sqlite3 /tmp/d.db "insert into t values(6)"');
      expect(r.stderr).toMatch(/can only be read here/);
      expect(s.fs.readBytes('/tmp/d.db')).toEqual(bytes);
    } finally { rmSync(dir, { recursive: true, force: true }); }
  });
});
