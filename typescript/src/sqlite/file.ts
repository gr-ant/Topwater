/**
 * The SQLite 3 database file format on byte arrays: a reader that trusts nothing in the file, and a writer that lays out
 * dense b-trees in one pass. The file is always written as UTF-8 in rollback-journal mode, with no freelist.
 */
import { SqlError, fromUtf8, toUtf8, type Value } from './values.js';

export interface FileInfo { pageSize: number; encoding: 1 | 2 | 3; userVersion: number; applicationId: number; schemaVersion: number; changeCounter: number; pageCount: number }

const bad = (): never => { throw new SqlError('database disk image is malformed', 11); };
const notDatabase = (): never => { throw new SqlError('file is not a database', 26); };
const u16 = (b: Uint8Array, p: number) => b[p] << 8 | b[p + 1];
const u32 = (b: Uint8Array, p: number) => (b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3]) >>> 0; // out of range reads give 0, never NaN
const MAGIC = toUtf8('SQLite format 3\0');
const SIZES = [0, 1, 2, 3, 4, 6, 8, 8, 0, 0];
const MAX_DEPTH = 32;

// A varint's end is left here: callers read it right after the call, and nothing yields in between.
let vp = 0;
/** A varint as a number; beyond 2^53 only roughly, which no valid length or count reaches. */
function vnum(b: Uint8Array, p: number, end: number): number {
  let n = 0;
  for (let i = 0; i < 8; i++) {
    if (p >= end) bad();
    const c = b[p++];
    n = n * 128 + (c & 127);
    if (c < 128) { vp = p; return n; }
  }
  if (p >= end) bad();
  vp = p + 1;
  return n * 256 + b[p];
}
/** A varint as a signed 64-bit integer. */
function vbig(b: Uint8Array, p: number, end: number): bigint {
  let n = 0n;
  for (let i = 0; i < 8; i++) {
    if (p >= end) bad();
    const c = b[p++];
    n = n << 7n | BigInt(c & 127);
    if (c < 128) { vp = p; return BigInt.asIntN(64, n); }
  }
  if (p >= end) bad();
  vp = p + 1;
  return BigInt.asIntN(64, n << 8n | BigInt(b[p]));
}

/** `len` bytes at `p` as a big-endian two's complement integer (len <= 6 is exact as a number). */
function signed(b: Uint8Array, p: number, len: number): number {
  let x = b[p] > 127 ? b[p] - 256 : b[p];
  for (let i = 1; i < len; i++) x = x * 256 + b[p + i];
  return x;
}

function utf16(b: Uint8Array, p: number, len: number, little: boolean): string {
  let s = '';
  for (let i = p, end = p + (len & ~1); i < end;) {
    const units: number[] = [];
    for (const stop = Math.min(end, i + 8192); i < stop; i += 2) units.push(little ? b[i] | b[i + 1] << 8 : b[i] << 8 | b[i + 1]);
    s += String.fromCharCode(...units);
  }
  return s;
}

/** A SQLite file being read. Nothing is decoded until a tree is walked; every walk is bounded by the file's size. */
export class DatabaseFile {
  readonly info: FileInfo;
  private readonly ps: number;
  private readonly usable: number; // page size less the reserved bytes
  private readonly pages: number;
  private readonly maxLocal: number; // payload that stays on an index page
  private readonly minLocal: number;

  constructor(private readonly b: Uint8Array, private readonly tick?: () => void) {
    const n = b.length;
    let ps = 4096, enc = 1, reserved = 0;
    if (n > 0) {
      if (n < 512 || MAGIC.some((c, i) => b[i] !== c)) notDatabase();
      ps = u16(b, 16) === 1 ? 65536 : u16(b, 16);
      enc = b[56 + 3] || 1;
      reserved = b[20];
      // 64/32/32 are the payload fractions: the only values the format has ever had
      if (ps < 512 || ps > 65536 || (ps & (ps - 1)) || ps - reserved < 480 || b[21] !== 64 || b[22] !== 32 || b[23] !== 32 || b[56] || b[57] || b[58] || enc > 3) notDatabase();
    }
    this.ps = ps;
    this.usable = ps - reserved;
    this.pages = Math.floor(n / ps);
    // the header's page count only counts when the file says it was written together with the counter
    const declared = u32(b, 28);
    this.info = n === 0
      ? { pageSize: ps, encoding: 1, userVersion: 0, applicationId: 0, schemaVersion: 0, changeCounter: 0, pageCount: 0 }
      : { pageSize: ps, encoding: enc as 1 | 2 | 3, userVersion: u32(b, 60) | 0, applicationId: u32(b, 68) | 0, schemaVersion: u32(b, 40), changeCounter: u32(b, 24), pageCount: declared && u32(b, 92) === u32(b, 24) ? declared : this.pages };
    this.maxLocal = Math.floor((this.usable - 12) * 64 / 255) - 23;
    this.minLocal = Math.floor((this.usable - 12) * 32 / 255) - 23;
  }

  /** A rowid table b-tree, in rowid order. */
  *table(root: number): Generator<{ rowid: bigint; values: Value[] }> { if (this.empty(root)) return; yield* this.walk(root, false, new Set(), 0); }

  /** An index b-tree (also a WITHOUT ROWID table), in key order. */
  *index(root: number): Generator<Value[]> { if (this.empty(root)) return; yield* this.walk(root, true, new Set(), 0); }

  private empty(root: number) { return root === 1 && this.b.length === 0; } // a file of no bytes is a database with no tables

  // One generator for both kinds. `seen` holds every page of this tree, b-tree and overflow alike, so no page is read twice.
  private *walk(no: number, idx: boolean, seen: Set<number>, depth: number): Generator<any> {
    if (depth > MAX_DEPTH || !(no >= 1 && no <= this.pages) || seen.has(no)) bad();
    seen.add(no);
    this.tick?.();
    const U = this.usable, pg = this.b.subarray((no - 1) * this.ps, no * this.ps), h = no === 1 ? 100 : 0, type = pg[h];
    const leaf = type === (idx ? 10 : 13), inner = type === (idx ? 2 : 5);
    if (!leaf && !inner) bad();
    const count = u16(pg, h + 3), first = h + (leaf ? 8 : 12);
    if (first + 2 * count > U) bad();
    for (let i = 0; i < count; i++) {
      let c = u16(pg, first + 2 * i);
      if (c < first + 2 * count || c >= U) bad();
      if (inner) {
        if (c + 4 > U) bad();
        yield* this.walk(u32(pg, c), idx, seen, depth + 1);
        if (!idx) continue; // a table's interior cell is only a child and a key
        c += 4;
      }
      const size = vnum(pg, c, U);
      c = vp;
      if (idx) { yield this.record(this.payload(pg, c, size, true, seen)); continue; }
      const rowid = vbig(pg, c, U);
      yield { rowid, values: this.record(this.payload(pg, vp, size, false, seen)) };
    }
    if (inner) yield* this.walk(u32(pg, h + 8), idx, seen, depth + 1);
  }

  /** The `size` payload bytes of a cell whose payload starts at `c` on `pg`, with its overflow chain followed. */
  private payload(pg: Uint8Array, c: number, size: number, idx: boolean, seen: Set<number>): Uint8Array {
    const U = this.usable, max = idx ? this.maxLocal : U - 35;
    if (size > this.b.length) bad(); // before allocating anything
    if (size <= max) {
      if (c + size > U) bad();
      return pg.subarray(c, c + size);
    }
    const k = this.minLocal + (size - this.minLocal) % (U - 4), local = k <= max ? k : this.minLocal;
    if (c + local + 4 > U) bad();
    const out = new Uint8Array(size);
    out.set(pg.subarray(c, c + local));
    for (let got = local, next = u32(pg, c + local); got < size;) {
      if (!(next >= 1 && next <= this.pages) || seen.has(next)) bad();
      seen.add(next);
      this.tick?.();
      const at = (next - 1) * this.ps, take = Math.min(size - got, U - 4);
      out.set(this.b.subarray(at + 4, at + 4 + take), got);
      got += take;
      next = u32(this.b, at);
    }
    return out;
  }

  private record(rec: Uint8Array): Value[] {
    const n = rec.length, header = vnum(rec, 0, n);
    let p = vp, body = header;
    if (header > n || header < p) bad();
    const out: Value[] = [];
    while (p < header) {
      const t = vnum(rec, p, header);
      p = vp;
      const len = t < 12 ? SIZES[t] : Math.floor((t - 12) / 2);
      if (t === 10 || t === 11 || body + len > n) bad();
      out.push(this.value(rec, body, t, len));
      body += len;
    }
    return out;
  }

  private value(b: Uint8Array, p: number, t: number, len: number): Value {
    if (t === 0) return null;
    if (t === 8) return 0n;
    if (t === 9) return 1n;
    if (t === 7) return new DataView(b.buffer, b.byteOffset + p, 8).getFloat64(0);
    if (t < 7) return t === 6 ? BigInt(signed(b, p, 4)) * 4294967296n + BigInt(u32(b, p + 4)) : BigInt(signed(b, p, len));
    const raw = b.subarray(p, p + len);
    if (t % 2 === 0) return raw.slice();
    return this.info.encoding === 1 ? fromUtf8(raw) : utf16(b, p, len, this.info.encoding === 2);
  }
}

export interface Tree { index: boolean; rows: Iterable<{ rowid: bigint; values: Value[] }> | Iterable<Value[]> }
export interface SchemaRow { type: string; name: string; tableName: string; sql: string | null; tree: Tree | null }

/** A varint's bytes; a number or a bigint, the latter read as unsigned 64-bit. */
function varint(v: bigint | number): number[] {
  if (v >= 0 && v < 128) return [Number(v)];
  let n = BigInt.asUintN(64, BigInt(v));
  const out: number[] = [];
  if (n >> 56n) { out.push(Number(n & 255n)); n >>= 8n; for (let i = 0; i < 8; i++, n >>= 7n) out.unshift(Number(n & 127n) | 128); return out; }
  out.push(Number(n & 127n));
  for (n >>= 7n; n; n >>= 7n) out.unshift(Number(n & 127n) | 128);
  return out;
}

const intType = (n: bigint) => n === 0n ? 8 : n === 1n ? 9 : n >= -128n && n < 128n ? 1 : n >= -32768n && n < 32768n ? 2 : n >= -8388608n && n < 8388608n ? 3 : n >= -2147483648n && n < 2147483648n ? 4 : n >= -(1n << 47n) && n < 1n << 47n ? 5 : 6;

/** A record: the header of serial types, then the values, each at its smallest size. */
function encodeRecord(values: Value[]): Uint8Array {
  const types: number[] = [], data: (Uint8Array | null)[] = [];
  let head = 0, body = 0;
  for (let v of values) {
    if (typeof v === 'number' && Number.isNaN(v)) v = null; // SQLite stores NaN as NULL
    const raw = typeof v === 'string' ? toUtf8(v) : v instanceof Uint8Array ? v : null;
    const t = v === null ? 0 : typeof v === 'bigint' ? intType(v = BigInt.asIntN(64, v)) : typeof v === 'number' ? 7 : (typeof v === 'string' ? 13 : 12) + 2 * raw!.length;
    types.push(t);
    data.push(raw);
    head += varint(t).length;
    body += raw ? raw.length : t === 7 ? 8 : t < 7 ? SIZES[t] : 0;
  }
  let size = 1; // the header's own length counts in the number it starts with
  while (varint(head + size).length > size) size++;
  const total = head + size, out = new Uint8Array(total + body);
  let p = 0;
  for (const x of varint(total)) out[p++] = x;
  for (const t of types) for (const x of varint(t)) out[p++] = x;
  values.forEach((v, i) => {
    const t = types[i], raw = data[i];
    if (raw) { out.set(raw, p); p += raw.length; return; }
    if (t === 7) { new DataView(out.buffer).setFloat64(p, v as number); p += 8; return; }
    if (t === 0 || t > 7) return;
    const n = BigInt.asUintN(64, v as bigint);
    for (let k = SIZES[t]; k > 0; k--) out[p++] = Number(n >> BigInt(8 * (k - 1)) & 255n);
  });
  return out;
}

interface Kid { no: number; key: bigint }
interface Item { cell: Uint8Array; rowid: bigint }

const be32 = (n: number) => Uint8Array.of(n >>> 24, n >>> 16, n >>> 8, n);
const cat = (a: Uint8Array, b: ArrayLike<number>) => { const o = new Uint8Array(a.length + b.length); o.set(a); o.set(b, a.length); return o; };

/**
 * Lays out a database: every tree bottom-up with full pages, then the schema tree last, because it names the roots.
 * Page 1 is the root of the schema tree, whatever its size. The rows of a tree must come in the order of its keys.
 */
export function writeDatabase(schema: SchemaRow[], info: { pageSize: number; userVersion: number; applicationId: number; schemaVersion: number; changeCounter: number }, maxBytes: number, tick?: () => void): Uint8Array {
  const ps = info.pageSize;
  if (ps < 512 || ps > 65536 || (ps & (ps - 1))) throw new SqlError('invalid page size');
  const full = () => new SqlError('database or disk is full', 13);
  if (ps > maxBytes) throw full();
  const pages: (Uint8Array | null)[] = [null]; // page 1 is filled in last
  const put = (p: Uint8Array) => {
    tick?.();
    if ((pages.length + 1) * ps > maxBytes) throw full();
    return pages.push(p);
  };
  const maxIndex = Math.floor((ps - 12) * 64 / 255) - 23, minLocal = Math.floor((ps - 12) * 32 / 255) - 23;

  // A cell holding `payload`; what does not stay on the page goes to a chain of overflow pages.
  const makeCell = (payload: Uint8Array, idx: boolean, rowid?: bigint) => {
    const size = payload.length, max = idx ? maxIndex : ps - 35;
    let local = size;
    if (size > max) { const k = minLocal + (size - minLocal) % (ps - 4); local = k <= max ? k : minLocal; }
    const head = rowid === undefined ? varint(size) : [...varint(size), ...varint(rowid)];
    const cell = new Uint8Array(head.length + local + (local < size ? 4 : 0));
    cell.set(head);
    cell.set(payload.subarray(0, local), head.length);
    if (local < size) {
      cell.set(be32(pages.length + 1), head.length + local);
      for (let at = local; at < size; at += ps - 4) {
        const end = Math.min(size, at + ps - 4), pg = new Uint8Array(ps);
        pg.set(be32(end < size ? pages.length + 2 : 0));
        pg.set(payload.subarray(at, end), 4);
        put(pg);
      }
    }
    return cell;
  };

  // A page of `cells`; their content grows down from the end, the pointers up from the header, and nothing is free.
  const page = (type: number, base: number, cells: Uint8Array[], right: number) => {
    const b = new Uint8Array(ps), leaf = type & 8, first = base + (leaf ? 8 : 12);
    let end = ps;
    b[base] = type;
    b[base + 3] = cells.length >> 8;
    b[base + 4] = cells.length;
    cells.forEach((c, i) => { end -= c.length; b.set(c, end); b[first + 2 * i] = end >> 8; b[first + 2 * i + 1] = end; });
    b[base + 5] = end >> 8 & 255; // 65536 is stored as 0
    b[base + 6] = end;
    if (!leaf) b.set(be32(right), base + 8);
    return b;
  };

  // Builds one tree and returns its root page. `base` is where the root's header starts: 100 for page 1.
  const build = (items: Iterable<Item>, idx: boolean, base: number): number => {
    const leafType = idx ? 10 : 13, innerType = idx ? 2 : 5, cap = ps - 8;
    const emit = (type: number, cells: Uint8Array[], right: number, root: boolean) => {
      const b = page(type, root ? base : 0, cells, right);
      if (root && base) { pages[0] = b; return 1; }
      return put(b);
    };
    let kids: Kid[] = [], dividers: Uint8Array[] = [], cur: Uint8Array[] = [], keys: bigint[] = [], used = 0;
    const flush = (cells: Uint8Array[], key: bigint) => kids.push({ no: put(page(leafType, 0, cells, 0)), key });
    const it = items[Symbol.iterator]();
    for (let nx = it.next(); !nx.done;) {
      const { cell: c, rowid } = nx.value;
      nx = it.next();
      if (used + c.length + 2 > cap) {
        if (idx && nx.done) { const d = cur.pop()!; flush(cur, 0n); dividers.push(d); } // the last entry cannot be a divider: it would leave an empty leaf
        else {
          flush(cur, keys[keys.length - 1]);
          if (idx) { dividers.push(c); cur = []; keys = []; used = 0; continue; } // an index entry that does not fit moves up
        }
        cur = []; keys = []; used = 0;
      }
      cur.push(c); keys.push(rowid); used += c.length + 2;
    }
    if (!kids.length) {
      if (!base || used <= ps - base - 8) return emit(leafType, cur, 0, true);
      // page 1 holds the header too: more than it fits, so the schema becomes two leaves under an interior root
      if (cur.length < 2) { kids.push({ no: put(page(leafType, 0, cur, 0)), key: 0n }); return emit(innerType, [], kids[0].no, true); }
      const h = cur.length >> 1;
      flush(cur.slice(0, h), keys[h - 1]);
      cur = cur.slice(h); keys = keys.slice(h);
    }
    flush(cur, keys[keys.length - 1] ?? 0n);
    for (;;) {
      const m = kids.length, cost = (i: number) => 6 + (idx ? dividers[i].length : varint(kids[i].key).length);
      const cells = (a: number, b: number) => { const out: Uint8Array[] = []; for (let i = a; i < b; i++) out.push(idx ? cat(be32(kids[i].no), dividers[i]) : cat(be32(kids[i].no), varint(kids[i].key))); return out; };
      let total = 0;
      for (let i = 0; i < m - 1; i++) total += cost(i);
      if (total <= ps - base - 12) return emit(innerType, cells(0, m - 1), kids[m - 1].no, true);
      const nk: Kid[] = [], nd: Uint8Array[] = [];
      for (let a = 0; a < m;) {
        let b = a, room = ps - 12;
        while (b + 1 < m && cost(b) <= room) room -= cost(b++);
        if (a === 0 && b === m - 1) b = (m >> 1) - 1; // everything fit one page but not the root: split in two
        else if (m - 1 - b === 1) b--; // a lone last child would make a page with no cell
        nk.push({ no: put(page(innerType, 0, cells(a, b), kids[b].no)), key: kids[b].key });
        if (idx && b < m - 1) nd.push(dividers[b]);
        a = b + 1;
      }
      kids = nk; dividers = nd;
    }
  };

  // every tree first, in schema order, then the schema table that records their roots
  function* treeItems(t: Tree): Generator<Item> {
    if (t.index) for (const v of t.rows as Iterable<Value[]>) yield { cell: makeCell(encodeRecord(v), true), rowid: 0n };
    else for (const { rowid, values } of t.rows as Iterable<{ rowid: bigint; values: Value[] }>) yield { cell: makeCell(encodeRecord(values), false, rowid), rowid };
  }
  const roots = schema.map(r => r.tree ? build(treeItems(r.tree), r.tree.index, 0) : 0);
  function* schemaItems(): Generator<Item> {
    for (const [i, r] of schema.entries()) {
      const rowid = BigInt(i + 1);
      yield { rowid, cell: makeCell(encodeRecord([r.type, r.name, r.tableName, BigInt(roots[i]), r.sql]), false, rowid) };
    }
  }
  build(schemaItems(), false, 100);

  const h = pages[0]!, n = pages.length;
  h.set(MAGIC);
  const w16 = (p: number, v: number) => { h[p] = v >> 8; h[p + 1] = v; };
  const w32 = (p: number, v: number) => h.set(be32(v), p);
  w16(16, ps === 65536 ? 1 : ps);
  h[18] = h[19] = 1; h[21] = 64; h[22] = 32; h[23] = 32;
  w32(24, info.changeCounter); w32(28, n); w32(40, info.schemaVersion); w32(44, 4); w32(56, 1); w32(60, info.userVersion); w32(68, info.applicationId);
  w32(92, info.changeCounter); w32(96, 3046000);
  const out = new Uint8Array(n * ps);
  for (let i = 0; i < n; i++) { out.set(pages[i]!, i * ps); pages[i] = null; }
  return out;
}
