/** SQLite's JSON functions on a parser and writer of our own: integers stay exact, key order and odd keys are kept, depth is capped, no recursion over the document. */
import { SqlError, fits, realText, toText, type Value } from './values.js';
import type { Aggregate, FunctionHost, ScalarFunction } from './functions.js';

export class JNum { constructor(readonly text: string, readonly int: boolean) {} }
/** A string as written, between the quotes. */
export class JStr {
  private cached?: string;
  constructor(readonly raw: string) {}
  get s(): string { return this.cached ??= decode(this.raw); }
}
export class JObj { keys: JStr[] = []; vals: J[] = []; }
export type J = null | boolean | JNum | JStr | J[] | JObj;

const MAX_DEPTH = 1000;
const bad = () => new SqlError('malformed JSON');
const tooBig = () => new SqlError('string or blob too big', 18);

function decode(raw: string): string {
  if (!raw.includes('\\')) return raw;
  let out = '';
  for (let i = 0; i < raw.length; i++) {
    const c = raw[i];
    if (c !== '\\') { out += c; continue; }
    const e = raw[++i];
    if (e === 'u') { out += String.fromCharCode(parseInt(raw.slice(i + 1, i + 5), 16)); i += 4; } else out += e === 'b' ? '\b' : e === 'f' ? '\f' : e === 'n' ? '\n' : e === 'r' ? '\r' : e === 't' ? '\t' : e;
  }
  return out;
}

const NEEDS_ESCAPE = /[\u0000-\u001f"\\]/;
const ESCAPES: Record<string, string> = { '"': '\\"', '\\': '\\\\', '\b': '\\b', '\f': '\\f', '\n': '\\n', '\r': '\\r', '\t': '\\t' };
/** A string's text as it goes between JSON quotes. */
export const escape = (s: string) => NEEDS_ESCAPE.test(s) ? s.replace(/[\u0000-\u001f"\\]/g, c => ESCAPES[c] ?? '\\u' + c.charCodeAt(0).toString(16).padStart(4, '0')) : s;

const NUMBER = /-?(?:0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?/y;
const WS = (c: string) => c === ' ' || c === '\t' || c === '\n' || c === '\r';

/** Strict JSON; anything else is 'malformed JSON'. Containers are filled by a loop over an explicit stack. */
export function parseJson(s: string): J {
  const n = s.length;
  let i = 0, key: JStr | undefined, result: J = null;
  const stack: (J[] | JObj)[] = [];
  const ws = () => { while (i < n && WS(s[i])) i++; };
  const put = (v: J) => {
    const top = stack[stack.length - 1];
    if (!top) result = v; else if (Array.isArray(top)) top.push(v); else { top.keys.push(key!); top.vals.push(v); }
  };
  const str = (): JStr => {
    const start = ++i;
    for (; i < n; i++) {
      const c = s.charCodeAt(i);
      if (c === 34) return new JStr(s.slice(start, i++));
      if (c < 32) throw bad();
      if (c === 92) {
        const e = s[++i];
        if (e === 'u') { if (!/^[0-9a-fA-F]{4}$/.test(s.slice(i + 1, i + 5))) throw bad(); i += 4; } else if (e === undefined || !'"\\/bfnrt'.includes(e)) throw bad();
      }
    }
    throw bad();
  };
  const readKey = () => {
    ws();
    if (s[i] !== '"') throw bad();
    key = str();
    ws();
    if (s[i++] !== ':') throw bad();
  };
  for (;;) {
    ws();
    const c = s[i];
    let opened = false;
    if (c === '[' || c === '{') {
      if (stack.length >= MAX_DEPTH) throw bad();
      i++;
      const v: J = c === '[' ? [] : new JObj();
      put(v);
      ws();
      if (s[i] === (c === '[' ? ']' : '}')) i++; else { stack.push(v as J[] | JObj); opened = true; if (c === '{') readKey(); }
    } else if (c === '"') put(str());
    else if (c === '-' || (c >= '0' && c <= '9')) {
      NUMBER.lastIndex = i;
      const m = NUMBER.exec(s);
      if (!m) throw bad();
      i += m[0].length;
      put(new JNum(m[0], m[1] === undefined && m[2] === undefined));
    } else if (s.startsWith('true', i)) { i += 4; put(true); } else if (s.startsWith('false', i)) { i += 5; put(false); } else if (s.startsWith('null', i)) { i += 4; put(null); } else throw bad();
    if (opened) continue;
    for (;;) {
      ws();
      const top = stack[stack.length - 1];
      if (!top) { if (i < n) throw bad(); return result; }
      const d = s[i++];
      if (Array.isArray(top)) { if (d === ',') break; if (d === ']') stack.pop(); else throw bad(); } else if (d === ',') { readKey(); break; } else if (d === '}') stack.pop(); else throw bad();
    }
  }
}

const scalarText = (v: J): string => v === null ? 'null' : v === true ? 'true' : v === false ? 'false' : v instanceof JNum ? v.text : `"${(v as JStr).raw}"`;

/** A document as text, minified or indented, failing as soon as it would pass `limit`. */
export function render(v: J, indent: string | null, limit: number): string {
  const out: string[] = [];
  let size = 0;
  const emit = (s: string) => { size += s.length; if (size > limit) throw tooBig(); out.push(s); };
  const nl = (d: number) => indent === null ? '' : '\n' + indent.repeat(d);
  const stack: { c: J[] | JObj; i: number }[] = [];
  let cur: J | undefined = v;
  for (;;) {
    if (cur !== undefined) {
      const len = Array.isArray(cur) ? cur.length : cur instanceof JObj ? cur.vals.length : -1;
      if (len < 0) emit(scalarText(cur)); else if (len === 0) emit(Array.isArray(cur) ? '[]' : '{}'); else { emit(Array.isArray(cur) ? '[' : '{'); stack.push({ c: cur as J[] | JObj, i: 0 }); }
      cur = undefined;
    }
    const f = stack[stack.length - 1];
    if (!f) break;
    const arr = Array.isArray(f.c), len = arr ? (f.c as J[]).length : (f.c as JObj).vals.length;
    if (f.i >= len) { stack.pop(); emit(nl(stack.length) + (arr ? ']' : '}')); continue; }
    emit((f.i ? ',' : '') + nl(stack.length));
    if (!arr) emit(`"${(f.c as JObj).keys[f.i].raw}":${indent === null ? '' : ' '}`);
    cur = arr ? (f.c as J[])[f.i] : (f.c as JObj).vals[f.i];
    f.i++;
  }
  return out.join('');
}

type Step = { key: string } | { idx: number; end: boolean };
/** A path read as far as it is good. SQLite reads a path while it walks, so a bad token only counts once everything before it was found. */
interface Path { text: string; steps: Step[]; starts: number[]; bad?: 'dot' | 'bracket' }

function parsePath(p: string): Path {
  if (p[0] !== '$') throw new SqlError(`bad JSON path: '${p}'`);
  const out: Path = { text: p, steps: [], starts: [] };
  let i = 1;
  while (i < p.length) {
    out.starts.push(i);
    if (p[i] === '.') {
      i++;
      let e: number;
      if (p[i] === '"') {
        e = p.indexOf('"', i + 1);
        if (e < 0) { out.bad = 'dot'; break; }
        out.steps.push({ key: p.slice(i + 1, e) });
        i = e + 1;
        if (i < p.length && p[i] !== '.' && p[i] !== '[') { out.steps.pop(); out.bad = 'dot'; break; }
      } else {
        e = i;
        while (e < p.length && p[e] !== '.' && p[e] !== '[') e++;
        if (e === i) { out.bad = 'dot'; break; }
        out.steps.push({ key: p.slice(i, e) });
        i = e;
      }
    } else if (p[i] === '[') {
      const e = p.indexOf(']', i), m = e < 0 ? null : /^(?:([0-9]+)|#(?:-([0-9]+))?)$/.exec(p.slice(i + 1, e));
      if (!m) { out.bad = 'bracket'; break; }
      out.steps.push(m[1] !== undefined ? { idx: Number(m[1]), end: false } : { idx: m[2] === undefined ? 0 : Number(m[2]), end: true });
      i = e + 1;
    } else { out.bad = 'dot'; break; }
  }
  return out;
}

const findKey = (o: JObj, k: string) => { for (let i = 0; i < o.keys.length; i++) if (o.keys[i].s === k) return i; return -1; };
const position = (a: J[], s: { idx: number; end: boolean }) => s.end ? a.length - s.idx : s.idx;

function child(cur: J, s: Step): J | undefined {
  if ('key' in s) { if (!(cur instanceof JObj)) return undefined; const i = findKey(cur, s.key); return i < 0 ? undefined : cur.vals[i]; }
  if (!Array.isArray(cur)) return undefined;
  const i = position(cur, s);
  return i >= 0 && i < cur.length ? cur[i] : undefined;
}

function lookup(root: J, path: Path): J | undefined {
  let cur: J | undefined = root;
  for (const s of path.steps) { cur = child(cur, s); if (cur === undefined) return undefined; }
  if (path.bad) { if (path.bad === 'dot' || Array.isArray(cur)) throw new SqlError(`bad JSON path: '${path.text}'`); return undefined; }
  return cur;
}

function parent(root: J, steps: Step[]): J | undefined {
  let cur: J | undefined = root;
  for (let k = 0; k < steps.length - 1; k++) { cur = child(cur, steps[k]); if (cur === undefined) return undefined; }
  return cur;
}

/** json_set (create or replace), json_insert (create only) and json_replace (replace only). Returns the new root. */
function put(root: J, path: Path, v: J, mode: 'set' | 'insert' | 'replace'): J {
  const steps = path.steps;
  if (path.bad) { lookup(root, path); return root; }
  if (!steps.length) return mode === 'insert' ? root : v;
  let cur: J | undefined = root;
  for (let k = 0; k < steps.length - 1; k++) {
    let next = child(cur, steps[k]);
    if (next === undefined) {
      // what is missing on the way is made: an object for a key, an array for a first element
      const s = steps[k];
      let made: J = v;
      for (let r = steps.length - 1; r > k; r--) {
        const t = steps[r];
        if ('idx' in t) { if (t.idx !== 0) return root; made = [made]; } else { const o = new JObj(); o.keys.push(new JStr(escape(t.key))); o.vals.push(made); made = o; }
      }
      if (mode === 'replace') return root;
      if (cur instanceof JObj && 'key' in s) { cur.keys.push(new JStr(escape(s.key))); cur.vals.push(made); } else if (Array.isArray(cur) && 'idx' in s && position(cur, s) === cur.length) cur.push(made);
      return root;
    }
    cur = next;
  }
  const p = cur, s = steps[steps.length - 1];
  if (p instanceof JObj && 'key' in s) {
    const i = findKey(p, s.key);
    if (i >= 0) { if (mode !== 'insert') p.vals[i] = v; } else if (mode !== 'replace') { p.keys.push(new JStr(escape(s.key))); p.vals.push(v); }
  } else if (Array.isArray(p) && 'idx' in s) {
    const i = position(p, s);
    if (i >= 0 && i < p.length) { if (mode !== 'insert') p[i] = v; } else if (i === p.length && mode !== 'replace') p.push(v);
  }
  return root;
}

/** json_remove. undefined when the whole document goes. */
function remove(root: J, path: Path): J | undefined {
  const steps = path.steps;
  if (path.bad) { lookup(root, path); return root; }
  if (!steps.length) return undefined;
  const p = parent(root, steps), s = steps[steps.length - 1];
  if (p instanceof JObj && 'key' in s) { const i = findKey(p, s.key); if (i >= 0) { p.keys.splice(i, 1); p.vals.splice(i, 1); } } else if (Array.isArray(p) && 'idx' in s) { const i = position(p, s); if (i >= 0 && i < p.length) p.splice(i, 1); }
  return root;
}

/** RFC 7396 merge patch, by a loop over the pairs of objects still to merge. */
function patch(target: J, p: J): J {
  if (!(p instanceof JObj)) return p;
  const root = target instanceof JObj ? target : new JObj();
  const work: [JObj, JObj][] = [[root, p]];
  while (work.length) {
    const [a, b] = work.pop()!;
    for (let i = 0; i < b.keys.length; i++) {
      const k = b.keys[i], v = b.vals[i], j = findKey(a, k.s);
      if (v === null) { if (j >= 0) { a.keys.splice(j, 1); a.vals.splice(j, 1); } } else if (v instanceof JObj) {
        let c = j >= 0 ? a.vals[j] : undefined;
        if (!(c instanceof JObj)) { c = new JObj(); if (j >= 0) a.vals[j] = c; else { a.keys.push(k); a.vals.push(c); } }
        work.push([c, v]);
      } else if (j >= 0) a.vals[j] = v; else { a.keys.push(k); a.vals.push(v); }
    }
  }
  return root;
}

const typeName = (v: J) => v === null ? 'null' : v === true ? 'true' : v === false ? 'false' : v instanceof JNum ? (v.int ? 'integer' : 'real') : v instanceof JStr ? 'text' : Array.isArray(v) ? 'array' : 'object';

/** A JSON value as an SQL one: containers come out as minified text. */
function toSql(v: J, limit: number): Value {
  if (v === null) return null;
  if (v === true) return 1n;
  if (v === false) return 0n;
  if (v instanceof JNum) { if (v.int) { const n = BigInt(v.text); if (fits(n)) return n; } return Number(v.text); }
  if (v instanceof JStr) return v.s;
  return render(v, null, limit);
}

/** An SQL value as JSON text for json_array() and friends; `isJson` says it already is JSON and must nest. */
function elementText(v: Value, isJson: boolean, limit: number): string {
  if (v === null) return 'null';
  if (typeof v === 'bigint') return String(v);
  if (typeof v === 'number') return Number.isNaN(v) ? 'null' : !Number.isFinite(v) ? (v > 0 ? '9.0e999' : '-9.0e999') : realText(v);
  if (v instanceof Uint8Array) throw new SqlError('JSON cannot hold BLOB values');
  if (isJson) return render(parseJson(v), null, limit);
  if (v.length > limit) throw tooBig();
  return `"${escape(v)}"`;
}

const toJ = (v: Value, isJson: boolean, limit: number): J => parseJson(elementText(v, isJson, limit));

function doc(v: Value): J {
  if (v instanceof Uint8Array) throw bad();
  return parseJson(toText(v));
}

const pathStr = (v: Value) => toText(v);
const odd = (name: string, n: number) => { if ((n & 1) === 0) throw new SqlError(`${name}() needs an odd number of arguments`); };

/** The `->` and `->>` operators. */
export function arrow(json: Value, path: Value, asJson: boolean): Value {
  if (json === null) return null;
  const d = doc(json);
  if (path === null) return null;
  if (path === '') throw new SqlError("bad JSON path: ''");
  const p: Path = typeof path === 'bigint' ? { text: '', starts: [], steps: [path < 0n ? { idx: Number(-path), end: true } : { idx: Number(path), end: false }] } : typeof path === 'string' && path[0] === '$' ? parsePath(path) : { text: '', starts: [], steps: [{ key: toText(path) }] };
  const hit = lookup(d, p);
  if (hit === undefined) return null;
  return asJson ? render(hit, null, Infinity) : toSql(hit, Infinity);
}

/** The rows of json_each and json_tree: key, value, type, atom, id, parent, fullkey, path. */
export function jsonRows(json: Value, path: Value | undefined, tree: boolean, host: FunctionHost): Value[][] {
  if (json === null || path === null) return [];
  const root = doc(json), base = path === undefined ? '$' : pathStr(path), pp = parsePath(base), steps = pp.steps;
  const start = lookup(root, pp);
  if (start === undefined) return [];
  const rows: Value[][] = [];
  const quote = (k: string) => /^[A-Za-z_][A-Za-z0-9_]*$/.test(k) ? '.' + k : `."${k}"`;
  const emit = (key: Value, v: J, full: string, from: string, par: Value) => {
    const container = isC(v);
    const val = toSql(v, host.maxLength);
    rows.push([key, val, typeName(v), container ? null : val, BigInt(rows.length), par, full, from]);
    if ((rows.length & 4095) === 0) host.tick(4096);
  };
  const last = steps[steps.length - 1];
  const isC = (v: J) => v !== null && typeof v === 'object' && !(v instanceof JNum) && !(v instanceof JStr);
  // SQLite cuts the path at its last dot, so '$.b[1]' has the key 'b[1]'
  const dot = base.lastIndexOf('.');
  const rootKey: Value = !last || !tree && !isC(start) ? null : 'key' in last ? last.key : dot < 0 ? BigInt(last.idx) : base.slice(dot + 1);
  const parentText = !steps.length ? base : dot < 0 ? '$' : base.slice(0, dot);
  if (!tree && !isC(start)) { emit(rootKey, start, base, base, null); return rows; }
  if (tree) emit(rootKey, start, base, parentText, null);
  const stack: { c: J[] | JObj; i: number; full: string; id: bigint }[] = [];
  const open = (c: J, full: string, id: bigint) => { if (isC(c)) stack.push({ c: c as J[] | JObj, i: 0, full, id }); };
  open(start, base, 0n);
  while (stack.length) {
    const f = stack[stack.length - 1], arr = Array.isArray(f.c), len = arr ? (f.c as J[]).length : (f.c as JObj).vals.length;
    if (f.i >= len) { stack.pop(); continue; }
    const i = f.i++, v = arr ? (f.c as J[])[i] : (f.c as JObj).vals[i];
    const key: Value = arr ? BigInt(i) : (f.c as JObj).keys[i].s, full = f.full + (arr ? `[${i}]` : quote(key as string));
    const id = BigInt(rows.length);
    emit(key, v, full, f.full, tree ? f.id : null);
    if (tree) open(v, full, id);
  }
  return rows;
}

const one = (v: Value, i: number, json: boolean[], limit: number) => elementText(v, json[i] === true, limit);

const J_SCALARS: [string, ScalarFunction][] = [
  ['json', { min: 1, max: 1, json: true, call: (a, h) => a[0] === null ? null : render(doc(a[0]), null, h.maxLength) }],
  ['json_valid', { min: 1, max: 2, call(a) {
    if (a[0] === null) return null;
    if (a[0] instanceof Uint8Array) return 0n;
    try { parseJson(toText(a[0])); return 1n; } catch { return 0n; }
  } }],
  ['json_array', { min: 0, max: 127, json: true, call(a, h, j) {
    let size = 2;
    const parts = a.map((v, i) => { const t = one(v, i, j, h.maxLength); size += t.length + 1; if (size > h.maxLength) throw tooBig(); return t; });
    return '[' + parts.join(',') + ']';
  } }],
  ['json_object', { min: 0, max: 127, json: true, call(a, h, j) {
    if (a.length & 1) throw new SqlError('json_object() requires an even number of arguments');
    const parts: string[] = [];
    for (let i = 0; i < a.length; i += 2) {
      if (typeof a[i] !== 'string') throw new SqlError('json_object() labels must be TEXT');
      parts.push(`"${escape(a[i] as string)}":${one(a[i + 1], i + 1, j, h.maxLength)}`);
    }
    const out = '{' + parts.join(',') + '}';
    if (out.length > h.maxLength) throw tooBig();
    return out;
  } }],
  ['json_quote', { min: 1, max: 1, json: true, call: (a, h, j) => one(a[0], 0, j, h.maxLength) }],
  ['json_array_length', { min: 1, max: 2, call(a) {
    if (a[0] === null) return null;
    const d = doc(a[0]);
    if (a[1] === null) return null;
    const v = a.length > 1 ? lookup(d, parsePath(pathStr(a[1]))) : d;
    return v === undefined ? null : Array.isArray(v) ? BigInt(v.length) : 0n;
  } }],
  ['json_type', { min: 1, max: 2, call(a) {
    if (a[0] === null) return null;
    const d = doc(a[0]);
    if (a[1] === null) return null;
    const v = a.length > 1 ? lookup(d, parsePath(pathStr(a[1]))) : d;
    return v === undefined ? null : typeName(v);
  } }],
  ['json_extract', { min: 2, max: 127, call(a, h) {
    if (a[0] === null) return null;
    const d = doc(a[0]);
    if (a.length === 2) { if (a[1] === null) return null; const v = lookup(d, parsePath(pathStr(a[1]))); return v === undefined ? null : toSql(v, h.maxLength); }
    const parts: string[] = [];
    for (let i = 1; i < a.length; i++) {
      if (a[i] === null) return null;
      const v = lookup(d, parsePath(pathStr(a[i])));
      parts.push(v === undefined ? 'null' : render(v, null, h.maxLength));
    }
    const out = '[' + parts.join(',') + ']';
    if (out.length > h.maxLength) throw tooBig();
    return out;
  } }],
  ...(['set', 'insert', 'replace'] as const).map((mode): [string, ScalarFunction] => ['json_' + mode, { min: 1, max: 127, json: true, call(a, h, j) {
    odd('json_' + mode, a.length);
    if (a[0] === null) return null;
    let d = doc(a[0]);
    for (let i = 1; i < a.length; i += 2) {
      if (a[i] === null) continue; // SQLite skips a NULL path
      d = put(d, parsePath(pathStr(a[i])), toJ(a[i + 1], j[i + 1] === true, h.maxLength), mode);
    }
    return render(d, null, h.maxLength);
  } }]),
  ['json_remove', { min: 1, max: 127, json: true, call(a, h) {
    if (a[0] === null) return null;
    let d: J | undefined = doc(a[0]);
    for (let i = 1; i < a.length; i++) {
      if (a[i] === null) return null;
      d = remove(d, parsePath(pathStr(a[i])));
      if (d === undefined) return null;
    }
    return render(d, null, h.maxLength);
  } }],
  ['json_patch', { min: 2, max: 2, json: true, call(a, h) {
    if (a[0] === null) return null;
    const t = doc(a[0]);
    return a[1] === null ? null : render(patch(t, doc(a[1])), null, h.maxLength);
  } }],
  ['json_pretty', { min: 1, max: 2, json: true, call: (a, h) => a[0] === null ? null : render(doc(a[0]), a.length > 1 && a[1] !== null ? toText(a[1]) : '    ', h.maxLength) }],
];

export const JSON_SCALARS = J_SCALARS;

export const JSON_AGGREGATES: [string, { min: number; max: number; json: boolean; start(host: FunctionHost): Aggregate }][] = [
  ['json_group_array', { min: 1, max: 1, json: true, start(h) {
    const parts: string[] = [];
    let size = 2;
    return {
      step(a, j) { const t = one(a[0], 0, j, h.maxLength); size += t.length + 1; if (size > h.maxLength) throw tooBig(); parts.push(t); },
      result: () => '[' + parts.join(',') + ']',
    };
  } }],
  ['json_group_object', { min: 2, max: 2, json: true, start(h) {
    const parts: string[] = [];
    let size = 2;
    return {
      step(a, j) {
        const t = `"${escape(a[0] === null ? '' : toText(a[0]))}":${one(a[1], 1, j, h.maxLength)}`;
        size += t.length + 1;
        if (size > h.maxLength) throw tooBig();
        parts.push(t);
      },
      result: () => '{' + parts.join(',') + '}',
    };
  } }],
];
