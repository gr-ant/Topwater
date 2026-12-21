import { afterAll, describe, expect, test } from 'vitest';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { DatabaseFile, writeDatabase, type SchemaRow } from '../src/sqlite/file.js';
import { SqlError, compare, type Value } from '../src/sqlite/values.js';

const dir = mkdtempSync(join(tmpdir(), 'tpwtr-sqlite-file-'));
afterAll(() => rmSync(dir, { recursive: true, force: true }));
let counter = 0;
const tmp = () => join(dir, `f${counter++}.db`);

/** A database made by real SQLite, as bytes. */
function real(setup: (db: DatabaseSync) => void): Uint8Array {
  const path = tmp(), db = new DatabaseSync(path);
  db.exec('pragma synchronous = off'); // a commit per insert would wait for the disk each time
  setup(db);
  db.close();
  return new Uint8Array(readFileSync(path));
}
function all(db: DatabaseSync, sql: string): Value[][] {
  const st = db.prepare(sql);
  st.setReadBigInts(true);
  return st.all().map(r => Object.values(r) as Value[]);
}
function query(bytes: Uint8Array, sql: string): Value[][] {
  const path = tmp();
  writeFileSync(path, bytes);
  const db = new DatabaseSync(path, { readOnly: true });
  try { return all(db, sql); } finally { db.close(); }
}
/** Every row of a table as [rowid, ...values], by real SQLite and by us. */
function both(bytes: Uint8Array, name: string, columns: string) {
  const [[root]] = query(bytes, `select rootpage from sqlite_schema where name = '${name}'`);
  const mine = [...new DatabaseFile(bytes).table(Number(root))].map(r => [r.rowid, ...r.values]);
  return { mine, theirs: query(bytes, `select rowid, ${columns} from ${name} order by rowid`) };
}

const BIG = [0n, 1n, -1n, 127n, 128n, -128n, -129n, 32767n, 32768n, -32768n, -32769n, 8388607n, 8388608n, -8388608n, -8388609n, 2147483647n, 2147483648n, -2147483648n, -2147483649n,
  140737488355327n, 140737488355328n, -140737488355328n, -140737488355329n, 9223372036854775807n, -9223372036854775808n];

function fill(db: DatabaseSync, n: number) {
  const ins = db.prepare('insert into t values (?, ?, ?)');
  for (const v of BIG) ins.run(v, `int ${v}`, null);
  for (const r of [0.5, -2.25, 1e300, 5e-324, 3.0]) ins.run(r, 'real', Uint8Array.of(1, 2));
  ins.run('héllo \u{1F41F} wörld', '', new Uint8Array(0));
  ins.run('o'.repeat(100000), 'x'.repeat(5000), new Uint8Array(200000).map((_, i) => i * 31));
  for (let i = 0; i < n; i++) ins.run(BigInt(i), 'row ' + i + ' ' + 'z'.repeat(i % 50), i % 7 ? null : Uint8Array.of(i, i >> 8));
}

describe('reading files made by real SQLite', () => {
  for (const ps of [512, 1024, 4096, 65536]) {
    test(`page size ${ps}: values, overflow, many rows, deleted rows, indexes`, () => {
      const bytes = real(db => {
        db.exec(`pragma page_size = ${ps}; pragma user_version = 42; pragma application_id = 7;`);
        db.exec('create table t(a, b, c); create index ta on t(b); create table w(k integer primary key, v text) without rowid;');
        fill(db, 3000);
        db.exec('delete from t where rowid % 3 = 0 and rowid > 40; insert into t(rowid, a, b) values (-5, 1, 2), (-9223372036854775808, 3, 4)');
        const w = db.prepare('insert into w values (?, ?)');
        for (let i = 0; i < 1500; i++) w.run((i * 7919) % 10007, 'v' + i + 'q'.repeat(i % 600));
        db.exec('alter table t add column d default 5');
      });
      const f = new DatabaseFile(bytes);
      expect(f.info).toMatchObject({ pageSize: ps, encoding: 1, userVersion: 42, applicationId: 7 });
      const t = both(bytes, 't', 'a, b, c');
      expect(t.mine.length).toBe(t.theirs.length);
      expect(t.mine).toEqual(t.theirs.map(r => r)); // the added column is missing from the records, as the format has it
      expect(t.mine.length).toBeGreaterThan(2000);
      const schema = [...f.table(1)].map(r => r.values);
      expect(schema).toEqual(query(bytes, 'select type, name, tbl_name, rootpage, sql from sqlite_schema'));
      const [[ri]] = query(bytes, "select rootpage from sqlite_schema where name = 'ta'");
      const idx = [...f.index(Number(ri))];
      expect(idx.map(r => r[0])).toEqual(query(bytes, 'select b from t indexed by ta order by b, rowid').map(r => r[0]));
      expect(idx.length).toBe(t.mine.length);
      const [[rw]] = query(bytes, "select rootpage from sqlite_schema where name = 'w'");
      expect([...f.index(Number(rw))]).toEqual(query(bytes, 'select k, v from w order by k'));
    }, 30000);
  }

  for (const [name, enc, code] of [['UTF-16le', 2, 2], ['UTF-16be', 3, 3]] as const) {
    test(name, () => {
      const bytes = real(db => { db.exec(`pragma encoding = '${name}'; create table t(a, b, c)`); fill(db, 50); });
      expect(new DatabaseFile(bytes).info.encoding).toBe(code);
      expect(enc).toBe(code);
      const t = both(bytes, 't', 'a, b, c');
      expect(t.mine).toEqual(t.theirs);
    });
  }

  test('WAL mode header', () => {
    const bytes = real(db => { db.exec('pragma journal_mode = wal; create table t(a, b, c)'); fill(db, 20); });
    expect([bytes[18], bytes[19]]).toEqual([2, 2]);
    const t = both(bytes, 't', 'a, b, c');
    expect(t.mine).toEqual(t.theirs);
  });

  test('empty and bad files', () => {
    expect([...new DatabaseFile(new Uint8Array(0)).table(1)]).toEqual([]);
    expect(() => [...new DatabaseFile(new Uint8Array(0)).table(2)]).toThrow(SqlError);
    for (const bad of [new Uint8Array(100), new Uint8Array(512), new Uint8Array(5000).fill(65)]) {
      expect(() => new DatabaseFile(bad)).toThrow(expect.objectContaining({ code: 26, message: 'file is not a database' }));
    }
    const f = new DatabaseFile(real(db => db.exec('create table t(a)')));
    expect(() => [...f.table(0)]).toThrow(expect.objectContaining({ code: 11 }));
    expect(() => [...f.table(99)]).toThrow(expect.objectContaining({ code: 11 }));
    expect(() => [...f.index(1)]).toThrow(expect.objectContaining({ code: 11 })); // a table tree is no index
  });

  test('tick is called per page', () => {
    const bytes = real(db => { db.exec('create table t(a, b, c)'); fill(db, 300); });
    let n = 0;
    const f = new DatabaseFile(bytes, () => { n++; });
    const [[root]] = query(bytes, "select rootpage from sqlite_schema where name = 't'");
    [...f.table(Number(root))];
    expect(n).toBeGreaterThan(10);
    const stop = new DatabaseFile(bytes, () => { throw new SqlError('interrupted', 9); });
    expect(() => [...stop.table(Number(root))]).toThrow(/interrupted/);
  });
});

// rows: a text key that sorts apart from its position, `w` characters of padding to move the page fill points
const key = (i: number, w: number) => 'k' + String((i * 7919) % 100003).padStart(5, '0') + 'z'.repeat(w);

function schemaFor(n: number, w: number, byKey = false): { schema: SchemaRow[]; expected: Value[][] } {
  const rows = Array.from({ length: n }, (_, i) => ({ rowid: BigInt(i + 1), values: [key(i, w), BigInt(i)] as Value[] }));
  const entries = rows.map(r => [r.values[0], r.rowid] as Value[]).sort((x, y) => compare(x[0], y[0]) || compare(x[1], y[1]));
  const schema: SchemaRow[] = [
    { type: 'table', name: 't', tableName: 't', sql: 'CREATE TABLE t(a, b)', tree: { index: false, rows } },
    { type: 'index', name: 'i', tableName: 't', sql: 'CREATE INDEX i on t(a)', tree: { index: true, rows: entries } },
    { type: 'view', name: 'v', tableName: 'v', sql: 'CREATE VIEW v AS SELECT 1', tree: null },
  ];
  if (byKey) {
    const k = rows.map(r => [r.values[0], r.values[1]] as Value[]).sort((x, y) => compare(x[0], y[0]));
    schema.push({ type: 'table', name: 'w', tableName: 'w', sql: 'CREATE TABLE w(k text primary key, v) without rowid', tree: { index: true, rows: k } });
  }
  return { schema, expected: rows.map(r => [r.rowid, ...r.values]) };
}
const INFO = { pageSize: 4096, userVersion: -3, applicationId: 99, schemaVersion: 5, changeCounter: 8 };

/** Writes, then has real SQLite check the file and read the rows back, and reads it again ourselves. */
function roundTrip(n: number, w: number, pageSize: number, byKey = false) {
  const { schema, expected } = schemaFor(n, w, byKey);
  const bytes = writeDatabase(schema, { ...INFO, pageSize }, 1 << 30);
  const path = tmp();
  writeFileSync(path, bytes);
  const db = new DatabaseSync(path);
  try {
    expect(db.prepare('pragma integrity_check').all()).toEqual([{ integrity_check: 'ok' }]);
    expect(all(db, 'select rowid, a, b from t order by rowid')).toEqual(expected);
    expect(all(db, 'select count(*) from t indexed by i')).toEqual([[BigInt(n)]]);
    if (byKey) expect(all(db, 'select k, v from w order by k')).toEqual(expected.map(r => r.slice(1)).sort((x, y) => compare(x[0], y[0])));
    const [u, a, s] = ['user_version', 'application_id', 'schema_version'].map(p => Number(Object.values(db.prepare(`pragma ${p}`).get()!)[0]));
    expect([u, a, s]).toEqual([-3, 99, 5]);
  } finally { db.close(); }
  const f = new DatabaseFile(bytes);
  expect(f.info).toMatchObject({ pageSize, encoding: 1, changeCounter: 8, pageCount: bytes.length / pageSize });
  expect([...f.table(1)].map(r => r.values.slice(0, 3))).toEqual(schema.map(r => [r.type, r.name, r.tableName]));
  const root = (name: string) => Number([...f.table(1)].find(r => r.values[1] === name)!.values[3]);
  expect([...f.table(root('t'))].map(r => [r.rowid, ...r.values])).toEqual(expected);
  expect([...f.index(root('i'))].length).toBe(n);
  return bytes;
}

describe('writing files real SQLite accepts', () => {
  const shapes: [string, number, number, number][] = [
    ['one level', 4096, 10, 20], ['two levels', 4096, 2000, 20], ['three levels, big rows', 4096, 3000, 1500],
    ['512: one level', 512, 5, 20], ['512: two levels', 512, 150, 20], ['512: three levels', 512, 2500, 80],
    ['512: overflow in the index', 512, 700, 300], ['512: overflow in both', 512, 150, 700], ['65536 byte pages', 65536, 3000, 20],
  ];
  for (const [name, ps, n, w] of shapes) test(name, () => { roundTrip(n, w, ps, true); }, 30000);

  test('every row count around the page fills, 512 byte pages', () => {
    for (const [w, max] of [[20, 80], [140, 260]]) for (let n = 0; n <= max; n++) roundTrip(n, w, 512);
  }, 60000);

  test('the schema alone can fill pages', () => {
    for (const ps of [512, 4096]) {
      const many: SchemaRow[] = Array.from({ length: 400 }, (_, i) => ({ type: 'view', name: 'v' + i, tableName: 'v' + i, sql: 'CREATE VIEW v' + i + ' AS SELECT ' + i + ' /* ' + 'c'.repeat(i % 90) + ' */', tree: null }));
      const bytes = writeDatabase(many, { ...INFO, pageSize: ps }, 1 << 30);
      expect(bytes[100]).toBe(5); // page 1 is the interior root
      const path = tmp();
      writeFileSync(path, bytes);
      const db = new DatabaseSync(path);
      expect(db.prepare('pragma integrity_check').all()).toEqual([{ integrity_check: 'ok' }]);
      expect(db.prepare('select count(*) c from sqlite_schema').get()).toEqual({ c: 400 });
      db.close();
      expect([...new DatabaseFile(bytes).table(1)].length).toBe(400);
    }
  });

  test('one schema row too big for page 1 next to the header', () => {
    const one: SchemaRow[] = [{ type: 'view', name: 'v', tableName: 'v', sql: 'CREATE VIEW v AS SELECT 1 /* ' + 'c'.repeat(400) + ' */', tree: null }];
    const bytes = writeDatabase(one, { ...INFO, pageSize: 512 }, 1 << 30);
    const path = tmp();
    writeFileSync(path, bytes);
    const db = new DatabaseSync(path);
    expect(db.prepare('pragma integrity_check').all()).toEqual([{ integrity_check: 'ok' }]);
    db.close();
  });

  test('values keep their types and the smallest sizes', () => {
    const rows = BIG.map((v, i) => ({ rowid: BigInt(i) - 10n, values: [v, i % 2 ? Number(v) : `t${v}`, new Uint8Array(i), null, 0.1, -0, '\u{1F41F}'] as Value[] }));
    const bytes = writeDatabase([{ type: 'table', name: 't', tableName: 't', sql: 'CREATE TABLE t(a,b,c,d,e,f,g)', tree: { index: false, rows } }], INFO, 1 << 24);
    const got = [...new DatabaseFile(bytes).table(Number([...new DatabaseFile(bytes).table(1)][0].values[3]))];
    expect(got.map(r => r.rowid)).toEqual(rows.map(r => r.rowid));
    expect(got.map(r => r.values)).toEqual(rows.map(r => r.values));
    expect(query(bytes, 'select a, typeof(a), typeof(b), c, f from t order by rowid').slice(0, 2)).toEqual([[0n, 'integer', 'text', new Uint8Array(0), -0], [1n, 'integer', 'real', new Uint8Array(1), -0]]);
  });

  test('maxBytes', () => {
    const { schema } = schemaFor(500, 20);
    const size = writeDatabase(schema, { ...INFO, pageSize: 512 }, 1 << 30).length;
    expect(writeDatabase(schema, { ...INFO, pageSize: 512 }, size).length).toBe(size);
    for (const max of [size - 1, 512, 0]) expect(() => writeDatabase(schema, { ...INFO, pageSize: 512 }, max)).toThrow(expect.objectContaining({ code: 13, message: 'database or disk is full' }));
  });

  test('tick is called as pages are made', () => {
    const { schema } = schemaFor(300, 20);
    let n = 0;
    const size = writeDatabase(schema, { ...INFO, pageSize: 512 }, 1 << 30, () => { n++; }).length;
    expect(n).toBeGreaterThan(size / 512 - 3);
  });
});

// mulberry32: the same flips on every run
function rng(seed: number) {
  return () => { seed = seed + 0x6d2b79f5 | 0; let t = Math.imul(seed ^ seed >>> 15, 1 | seed); t = t + Math.imul(t ^ t >>> 7, 61 | t) ^ t; return ((t ^ t >>> 14) >>> 0) / 4294967296; };
}

/** Reads everything, with a budget of page visits; anything but a result or an SqlError fails the test. */
function readAll(bytes: Uint8Array): number {
  let visits = 0;
  try {
    const f = new DatabaseFile(bytes, () => { if (++visits > 1e6) throw new Error('runaway'); });
    let rows = 0;
    for (const r of f.table(1)) {
      rows++;
      const root = Number(r.values[3]);
      if (r.values[0] === 'table' || r.values[0] === 'index') for (const _ of r.values[4] && /without rowid/i.test(String(r.values[4])) || r.values[0] === 'index' ? f.index(root) : f.table(root)) rows++;
    }
    return rows;
  } catch (e) {
    if (!(e instanceof SqlError)) throw e;
    return -1;
  }
}

describe('hostile files', () => {
  const sample = real(db => {
    db.exec('pragma page_size = 512; create table t(a, b, c); create index ta on t(b); create table w(k integer primary key, v text) without rowid');
    fill(db, 150);
    for (let i = 0; i < 100; i++) db.exec(`insert into w values (${i * 3}, '${'v'.repeat(i)}')`);
  });

  test('the sample reads whole', () => { expect(readAll(sample)).toBeGreaterThan(400); });

  test('truncations', () => {
    for (let n = 0; n < sample.length; n += 61) readAll(sample.subarray(0, n));
    for (let n = sample.length - 600; n < sample.length; n += 7) readAll(sample.subarray(0, n));
  });

  test('random byte flips', () => {
    const rand = rng(12345);
    let failed = 0;
    for (let i = 0; i < 400; i++) {
      const b = sample.slice();
      for (let k = 1 + Math.floor(rand() * 8); k > 0; k--) b[Math.floor(rand() * (rand() < 0.5 ? b.length : 700))] = Math.floor(rand() * 256);
      if (readAll(b) < 0) failed++;
    }
    expect(failed).toBeGreaterThan(0); // the flips do reach structures that are read
  }, 30000);

  test('flips in every byte of the first pages', () => {
    for (let at = 0; at < 1024; at += 3) { const b = sample.slice(); b[at] ^= 0xff; readAll(b); }
  });

  test('a page that points at itself, and chains that loop or stop', () => {
    const rows = [{ rowid: 1n, values: ['x'.repeat(5000)] as Value[] }, ...Array.from({ length: 200 }, (_, i) => ({ rowid: BigInt(i + 2), values: [BigInt(i)] as Value[] }))];
    const bytes = writeDatabase([{ type: 'table', name: 't', tableName: 't', sql: 'CREATE TABLE t(a)', tree: { index: false, rows } }], { ...INFO, pageSize: 512 }, 1 << 24);
    const f = new DatabaseFile(bytes), root = Number([...f.table(1)][0].values[3]);
    expect(readAll(bytes)).toBeGreaterThan(200);
    const at = (p: number) => (p - 1) * 512;
    const set32 = (b: Uint8Array, o: number, v: number) => new DataView(b.buffer).setUint32(o, v);
    // the first overflow page is page 2: it loops to itself, or ends too early
    for (const next of [2, 0, 1, root, 9999]) {
      const b = bytes.slice();
      set32(b, at(2), next);
      expect(() => [...new DatabaseFile(b).table(root)], `overflow next ${next}`).toThrow(expect.objectContaining({ code: 11 }));
    }
    // the root is interior: its right-most child and a child cell both point back at it
    expect(bytes[at(root)]).toBe(5);
    const right = bytes.slice();
    set32(right, at(root) + 8, root);
    expect(() => [...new DatabaseFile(right).table(root)]).toThrow(expect.objectContaining({ code: 11 }));
    const left = bytes.slice(), cell = new DataView(left.buffer).getUint16(at(root) + 12);
    set32(left, at(root) + cell, root);
    expect(() => [...new DatabaseFile(left).table(root)]).toThrow(expect.objectContaining({ code: 11 }));
    // a root that is page 1 itself
    expect(() => [...new DatabaseFile(bytes).table(1)].length).not.toThrow();
  });

  test('huge payload sizes and a cell past the page', () => {
    const b = sample.slice(), root = Number([...new DatabaseFile(sample).table(1)][0].values[3]), o = (root - 1) * 512;
    const cell = new DataView(b.buffer).getUint16(o + 8);
    b.set([0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x7f], o + cell);
    expect(() => [...new DatabaseFile(b).table(root)]).toThrow(SqlError);
    const c = sample.slice();
    new DataView(c.buffer).setUint16(o + 8, 511);
    expect(() => [...new DatabaseFile(c).table(root)]).toThrow(SqlError);
  });
});
