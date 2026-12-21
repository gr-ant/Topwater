/** SQLite's built-in scalar and aggregate functions, LIKE and GLOB, and printf. Pure TypeScript: it also runs where there is no Node. */
import { SqlError, compare, fromUtf8, parseNumber, realText, toBlob, toInt, toNumber, toText, toUtf8, truth, type Value } from './values.js';
import { DATE_FUNCTIONS } from './dates.js';
import { JSON_AGGREGATES, JSON_SCALARS } from './json.js';

export { arrow, jsonRows } from './json.js';

export interface FunctionHost {
  /** Milliseconds since 1970, fixed during one statement. */
  now(): number;
  /** A random signed 64-bit integer. */
  random(): bigint;
  /** The longest string or blob, in bytes: a result over it is SqlError('string or blob too big', 18), checked before it is built. */
  maxLength: number;
  /** Tells the host about long loops (every few thousand steps); it throws when time is up. */
  tick(steps: number): void;
}
/** `json[i]` says argument i is itself the result of a JSON function, so json_array(json('[1]')) nests it instead of quoting it. */
export interface ScalarFunction { min: number; max: number; json?: boolean; call(args: Value[], host: FunctionHost, json: boolean[]): Value }
export interface Aggregate { step(args: Value[], json: boolean[]): void; result(): Value }
export interface AggregateFunction { min: number; max: number; json?: boolean; start(host: FunctionHost): Aggregate }

const tooBig = () => new SqlError('string or blob too big', 18);
const check = (host: FunctionHost, n: number) => { if (n > host.maxLength) throw tooBig(); };
const SURROGATE = /[\ud800-\udfff]/;
const clen = (s: string) => SURROGATE.test(s) ? Array.from(s).length : s.length;
const isNull = (a: Value[]) => a.some(v => v === null);
const int = (n: number | bigint) => BigInt(n);
const MAX64 = (1n << 63n) - 1n;

// LIKE and GLOB: the pattern is cut into tokens and matched in one pass that remembers only the last '*', so there is no exponential case.

const STAR = -1, ANY = -2;
type Token = number | { not: boolean; ranges: number[] };

function checkPattern(p: string) {
  if (p.length * 3 > 50000 && toUtf8(p).length > 50000) throw new SqlError('LIKE or GLOB pattern too complex');
}

function run(toks: Token[], t: number[], host: FunctionHost, match: (tok: Token, c: number) => boolean): boolean {
  let pi = 0, ti = 0, starP = -1, starT = 0, steps = 0;
  while (ti < t.length) {
    const tok = toks[pi];
    if (pi < toks.length && tok !== STAR && match(tok, t[ti])) { pi++; ti++; } else if (tok === STAR && pi < toks.length) { starP = pi++; starT = ti; } else if (starP >= 0) { pi = starP + 1; ti = ++starT; } else return false;
    steps += typeof tok === 'object' ? tok.ranges.length / 2 + 1 : 1;
    if (steps >= 4096) { host.tick(steps); steps = 0; }
  }
  while (toks[pi] === STAR) pi++;
  return pi === toks.length;
}

const lowerCp = (c: number) => c >= 65 && c <= 90 ? c + 32 : c;
const points = (s: string, fold: boolean) => { const a: number[] = []; for (const ch of s) a.push(fold ? lowerCp(ch.codePointAt(0)!) : ch.codePointAt(0)!); return a; };

/** `text LIKE pattern ESCAPE escape`: % and _, ASCII letters match in either case. */
export function like(pattern: string, text: string, escape: string | null, host: FunctionHost): boolean {
  checkPattern(pattern);
  let esc = -1;
  if (escape !== null) {
    const e = Array.from(escape);
    if (e.length !== 1) throw new SqlError('ESCAPE expression must be a single character');
    esc = lowerCp(e[0].codePointAt(0)!);
  }
  const p = points(pattern, true), toks: Token[] = [];
  for (let i = 0; i < p.length; i++) {
    if (p[i] === esc) { if (++i >= p.length) return false; toks.push(p[i]); } else toks.push(p[i] === 37 ? STAR : p[i] === 95 ? ANY : p[i]);
  }
  return run(toks, points(text, true), host, (tok, c) => tok === ANY || tok === c);
}

/** `text GLOB pattern`: * ? and [set], case sensitive. */
export function glob(pattern: string, text: string, host: FunctionHost): boolean {
  checkPattern(pattern);
  const p = points(pattern, false), toks: Token[] = [];
  for (let i = 0; i < p.length; i++) {
    const c = p[i];
    if (c === 42) toks.push(STAR); else if (c === 63) toks.push(ANY); else if (c !== 91) toks.push(c); else {
      const set = { not: false, ranges: [] as number[] };
      if (p[++i] === 94) { set.not = true; i++; }
      let prior = -1, first = true;
      for (; i < p.length && (p[i] !== 93 || first); i++, first = false) {
        if (p[i] === 45 && prior >= 0 && i + 1 < p.length && p[i + 1] !== 93) { set.ranges.push(prior, p[++i]); prior = -1; } else { set.ranges.push(p[i], p[i]); prior = p[i]; }
      }
      if (i >= p.length) return false; // no closing ]
      toks.push(set);
    }
  }
  return run(toks, points(text, false), host, (tok, c) => {
    if (typeof tok === 'number') return tok === ANY || tok === c;
    let seen = false;
    for (let k = 0; k < tok.ranges.length && !seen; k += 2) seen = c >= tok.ranges[k] && c <= tok.ranges[k + 1];
    return seen !== tok.not;
  });
}

// printf

/** The exact decimal digits of a positive double, and the exponent of the first. */
function exactDigits(r: number): { d: string; e: number } {
  const dv = new DataView(new ArrayBuffer(8));
  dv.setFloat64(0, r);
  const hi = dv.getUint32(0);
  let exp = (hi >>> 20) & 0x7ff, m = (BigInt(hi & 0xfffff) << 32n) | BigInt(dv.getUint32(4));
  if (exp === 0) exp = 1; else m |= 1n << 52n;
  exp -= 1075;
  if (exp >= 0) { const d = (m << BigInt(exp)).toString(); return { d: d.replace(/0+$/, '') || '0', e: d.length - 1 }; }
  const d = (m * 5n ** BigInt(-exp)).toString();
  return { d: d.replace(/0+$/, '') || '0', e: d.length - 1 + exp };
}

/** `keep` significant digits of a positive double, rounded half up on its exact value; past 16 digits SQLite prints zeros. */
function sig(r: number, keep: number, full = false): { d: string; e: number } {
  if (r === 0) return { d: '0'.repeat(keep), e: 0 };
  const all = exactDigits(r), { e } = all;
  // with the ! flag, SQLite 3.45 works with the first 18 digits, or 19 of a large number that begins low enough
  const d = full ? all.d.slice(0, r > 9.2e18 && all.d.slice(0, 3) <= '922' ? 19 : 18) : all.d, k = Math.min(keep, full ? 20 : 16);
  let head = d.slice(0, k).padEnd(k, '0'), ee = e;
  if (d.length > k && d[k] >= '5') { const n = (BigInt(head) + 1n).toString(); if (n.length > k) { ee++; head = n.slice(0, k); } else head = n; }
  return { d: head.padEnd(keep, '0'), e: ee };
}

/** Digits D with the first at exponent E, as a fixed-point number with `prec` decimals. */
function place(d: string, e: number, prec: number): string {
  const int = e >= 0 ? d.slice(0, e + 1).padEnd(e + 1, '0') : '0';
  const frac = (e >= 0 ? d.slice(e + 1) : '0'.repeat(-e - 1) + d).slice(0, prec).padEnd(prec, '0');
  return prec > 0 ? `${int}.${frac}` : int;
}

/** A REAL for %f: |r| with `prec` decimals. */
export function fixed(r: number, prec: number, full = false): string {
  if (r === 0) return place('0', 0, prec);
  const { d, e } = exactDigits(r), keep = e + 1 + prec;
  if (keep < 0) return place('0', 0, prec);
  if (keep === 0) return d[0] >= '5' ? place('1', e + 1, prec) : place('0', 0, prec);
  const s = sig(r, keep, full);
  return place(s.d, s.e, prec);
}

const expo = (e: number, up: boolean) => (up ? 'E' : 'e') + (e < 0 ? '-' : '+') + String(Math.abs(e)).padStart(2, '0');

function floatText(r: number, c: string, prec: number, alt: boolean, full: boolean): string {
  if (full) return plainText(r, c, prec, true).replace(/(\.\d*?)0*(?=e|E|$)/, (_, m: string) => m === '.' ? '.0' : m);
  return plainText(r, c, prec, alt, false);
}
function plainText(r: number, c: string, prec: number, alt: boolean, full = alt): string {
  if (c === 'f') { const s = fixed(r, prec, full); return alt && prec === 0 ? s + '.' : s; }
  const up = c === 'E' || c === 'G';
  if (c === 'e' || c === 'E') {
    const s = sig(r, prec + 1, full);
    return s.d[0] + (prec > 0 ? '.' + s.d.slice(1) : alt ? '.' : '') + expo(s.e, up);
  }
  const P = prec === 0 ? 1 : prec, s = sig(r, P, full);
  let body: string;
  if (s.e < -4 || s.e >= P) {
    let m = s.d[0] + '.' + s.d.slice(1);
    if (!alt) m = m.replace(/\.?0+$/, '').replace(/\.$/, '');
    body = (alt && !m.includes('.') ? m + '.' : m) + expo(s.e, up);
  } else {
    body = place(s.d, s.e, Math.max(0, P - 1 - s.e));
    if (!alt && body.includes('.')) body = body.replace(/0+$/, '').replace(/\.$/, '');
    else if (alt && !body.includes('.')) body += '.';
  }
  return body;
}

/** printf() and format(). Anything it does not know ends the output there, as in SQLite. */
export function formatPrintf(fmt: string, args: Value[], host: FunctionHost): string {
  let out = '', ai = 0, i = 0, count = 0;
  const arg = (): Value => ai < args.length ? args[ai++] : null;
  const add = (s: string) => { if (out.length + s.length > host.maxLength) throw tooBig(); out += s; };
  const num = (): number => { let n = 0; while (fmt[i] >= '0' && fmt[i] <= '9') n = Math.min(n * 10 + fmt.charCodeAt(i++) - 48, 2e9); return n; };
  const starArg = () => { const n = toInt(arg()); return n > 2000000000n ? 2000000000 : n < -2000000000n ? -2000000000 : Number(n); };
  while (i < fmt.length) {
    const at = fmt.indexOf('%', i);
    if (at < 0) { add(fmt.slice(i)); break; }
    add(fmt.slice(i, at));
    i = at + 1;
    if ((++count & 4095) === 0) host.tick(4096);
    let left = false, plus = false, space = false, zero = false, alt = false, chars = false, comma = false;
    for (;; i++) {
      const f = fmt[i];
      if (f === '-') left = true; else if (f === '+') plus = true; else if (f === ' ') space = true; else if (f === '0') zero = true; else if (f === '#') alt = true; else if (f === '!') chars = true; else if (f === ',') comma = true; else break;
    }
    const commas = (s: string) => comma ? s.replace(/^\d+/, n => n.replace(/\B(?=(\d{3})+$)/g, ',')) : s;
    let width = 0, prec = -1;
    if (fmt[i] === '*') { i++; width = starArg(); if (width < 0) { left = true; width = -width; } } else width = num();
    if (fmt[i] === '.') { i++; prec = fmt[i] === '*' ? Math.abs(starArg()) : num(); if (fmt[i] === '*') i++; }
    while (fmt[i] === 'l') i++;
    const c = fmt[i++];
    if (c === undefined) { add('%'); break; }
    if (width > host.maxLength || prec > host.maxLength) throw tooBig();
    // width and precision count bytes of UTF-8, or characters with the ! flag
    const size = (s: string) => chars ? clen(s) : toUtf8(s).length;
    const padText = (s: string) => { const n = width - size(s); return n <= 0 ? s : left ? s + ' '.repeat(n) : ' '.repeat(n) + s; };
    // sign and prefix go before zeros that fill the width
    const padNum = (sign: string, body: string) => {
      const n = width - sign.length - body.length;
      return n <= 0 ? sign + body : zero ? sign + '0'.repeat(n) + body : left ? sign + body + ' '.repeat(n) : ' '.repeat(n) + sign + body;
    };
    if (c === '%') { add(padText('%')); continue; }
    if (c === 'd' || c === 'i' || c === 'u' || c === 'x' || c === 'X' || c === 'o') {
      let n = toInt(arg());
      const neg = (c === 'd' || c === 'i') && n < 0n;
      if (c !== 'd' && c !== 'i') n = BigInt.asUintN(64, n); else if (neg) n = -n;
      let s = n.toString(c === 'o' ? 8 : c === 'u' || c === 'd' || c === 'i' ? 10 : 16);
      if (c === 'X') s = s.toUpperCase();
      if (prec >= 0) s = s.padStart(prec, '0');
      let sign = neg ? '-' : plus ? '+' : space ? ' ' : '';
      if (alt && n !== 0n) { if (c === 'x') sign += '0x'; else if (c === 'X') sign += '0X'; else if (c === 'o' && s[0] !== '0') s = '0' + s; }
      add(padNum(c === 'x' || c === 'X' || c === 'o' || c === 'u' ? sign.replace(/^[+ ]/, '') : sign, c === 'd' || c === 'i' ? commas(s) : s));
    } else if (c === 'e' || c === 'E' || c === 'f' || c === 'g' || c === 'G') {
      const v = arg(), r = v === null ? 0 : Number(toNumber(v));
      const sign = r < 0 ? '-' : plus ? '+' : space ? ' ' : '';
      if (Number.isNaN(r)) add(padText('NaN')); else if (!Number.isFinite(r)) add(padText(sign + 'Inf')); else {
        const p = prec < 0 ? 6 : prec;
        add(padNum(sign, commas(floatText(Math.abs(r), c, p, alt, chars))));
      }
    } else if (c === 'c') { const v = arg(); add(padText(v === null ? '\0' : Array.from(toText(v))[0] ?? '\0')); } else if (c === 's' || c === 'z' || c === 'q' || c === 'Q' || c === 'w') {
      const v = arg();
      let s = v === null ? (c === 'Q' ? 'NULL' : c === 'q' || c === 'w' ? '(NULL)' : '') : toText(v);
      const isNullQ = v === null && c === 'Q';
      if (prec >= 0 && !isNullQ && size(s) > prec) s = chars ? Array.from(s).slice(0, prec).join('') : fromUtf8(toUtf8(s).slice(0, prec));
      if (!isNullQ && v !== null) {
        if (c === 'q' || c === 'Q') s = s.replace(/'/g, "''"); else if (c === 'w') s = s.replace(/"/g, '""');
        if (c === 'Q') s = `'${s}'`;
      }
      add(padText(s));
    } else break;
  }
  return out;
}

// Dates and JSON come from their own files; the rest are here.

const isInt = (v: Value) => typeof v === 'bigint';
/** The number a value is when SQLite would read it as one whole (numeric text counts); null otherwise. */
const numeric = (v: Value): bigint | number | null => typeof v === 'bigint' || typeof v === 'number' ? v : typeof v === 'string' ? parseNumber(v, true) : null;
const dbl = (v: Value): number => Number(toNumber(v));

function hexOf(b: Uint8Array): string {
  let s = '';
  for (let i = 0; i < b.length; i++) s += (b[i] < 16 ? '0' : '') + b[i].toString(16);
  return s.toUpperCase();
}

function quoteValue(v: Value): string {
  if (v === null) return 'NULL';
  if (typeof v === 'bigint') return String(v);
  if (typeof v === 'number') { if (!Number.isFinite(v)) return v > 0 ? '9.0e+999' : '-9.0e+999'; const s = realText(v); return Number(s) === v ? s : /[.e]/.test(String(v)) ? String(v) : String(v) + '.0'; }
  if (v instanceof Uint8Array) return `X'${hexOf(v)}'`;
  return `'${v.replace(/'/g, "''")}'`;
}

function trimmer(left: boolean, right: boolean): ScalarFunction {
  return { min: 1, max: 2, call(a) {
    if (isNull(a)) return null;
    const s = Array.from(toText(a[0])), set = new Set(a.length > 1 ? Array.from(toText(a[1])) : [' ']);
    let lo = 0, hi = s.length;
    if (left) while (lo < hi && set.has(s[lo])) lo++;
    if (right) while (hi > lo && set.has(s[hi - 1])) hi--;
    return s.slice(lo, hi).join('');
  } };
}

function substr(a: Value[]): Value {
  if (isNull(a)) return null;
  const blob = a[0] instanceof Uint8Array, bytes = blob ? a[0] as Uint8Array : null, text = blob ? '' : toText(a[0]);
  const chars = blob || !SURROGATE.test(text) ? null : Array.from(text);
  const len = blob ? bytes!.length : chars ? chars.length : text.length;
  let p1 = toInt(a[1]), p2 = a.length > 2 ? toInt(a[2]) : MAX64, negZ = false;
  if (a.length > 2 && p2 < 0n) { p2 = -p2; negZ = true; }
  if (p1 < 0n) { p1 += int(len); if (p1 < 0n) { p2 += p1; if (p2 < 0n) p2 = 0n; p1 = 0n; } } else if (p1 > 0n) p1--; else if (p2 > 0n) p2--;
  if (negZ) { p1 -= p2; if (p1 < 0n) { p2 += p1; p1 = 0n; } }
  const from = p1 > int(len) ? len : Number(p1), n = Number(p2 > int(len) ? int(len) : p2), to = Math.min(len, from + n);
  return blob ? bytes!.slice(from, to) : chars ? chars.slice(from, to).join('') : text.slice(from, to);
}

function unhex(a: Value[]): Value {
  if (isNull(a)) return null;
  const s = toText(a[0]), skip = new Set(a.length > 1 ? Array.from(toText(a[1])) : []), out: number[] = [];
  const hv = (c: string | undefined) => c === undefined ? -1 : /^[0-9a-fA-F]$/.test(c) ? parseInt(c, 16) : -1;
  for (let i = 0; i < s.length;) {
    const h = hv(s[i]);
    if (h < 0) { if (!skip.has(s[i])) return null; i++; continue; }
    const l = hv(s[i + 1]);
    if (l < 0) return null;
    out.push(h * 16 + l);
    i += 2;
  }
  return Uint8Array.from(out);
}

function instr(a: Value[]): Value {
  if (isNull(a)) return null;
  if (a[0] instanceof Uint8Array && a[1] instanceof Uint8Array) {
    const h = a[0], n = a[1];
    if (!n.length) return 1n;
    for (let i = 0; i + n.length <= h.length; i++) { let k = 0; while (k < n.length && h[i + k] === n[k]) k++; if (k === n.length) return int(i + 1); }
    return 0n;
  }
  const h = toText(a[0]), at = h.indexOf(toText(a[1]));
  return at < 0 ? 0n : int(clen(h.slice(0, at)) + 1);
}

function replace(a: Value[], host: FunctionHost): Value {
  if (a[0] === null || a[1] === null) return null;
  const x = toText(a[0]), y = toText(a[1]);
  if (!y) return x;
  if (a[2] === null) return null;
  const z = toText(a[2]);
  let count = 0;
  for (let i = x.indexOf(y); i >= 0; i = x.indexOf(y, i + y.length)) count++;
  check(host, toUtf8(x).length + count * (toUtf8(z).length - toUtf8(y).length));
  return x.split(y).join(z);
}

function round(a: Value[]): Value {
  if (isNull(a)) return null;
  let n = a.length > 1 ? Number(toInt(a[1])) : 0;
  n = n < 0 ? 0 : n > 30 ? 30 : n;
  const r = dbl(a[0]);
  if (n === 0 && Math.abs(r) < 4503599627370496) return Math.trunc(r + (r < 0 ? -0.5 : 0.5));
  if (!Number.isFinite(r) || Math.abs(r) >= 4503599627370496) return r;
  return Number((r < 0 ? '-' : '') + fixed(Math.abs(r), n));
}

function printfFn(a: Value[], host: FunctionHost): Value {
  return a.length === 0 || a[0] === null ? null : formatPrintf(toText(a[0]), a.slice(1), host);
}

const fn = (min: number, max: number, call: ScalarFunction['call']): ScalarFunction => ({ min, max, call });
const math1 = (f: (x: number) => number): ScalarFunction => fn(1, 1, a => { const n = numeric(a[0]); if (n === null) return null; const r = f(Number(n)); return Number.isNaN(r) ? null : r; });
const math2 = (f: (x: number, y: number) => number): ScalarFunction => fn(2, 2, a => { const x = numeric(a[0]), y = numeric(a[1]); if (x === null || y === null) return null; const r = f(Number(x), Number(y)); return Number.isNaN(r) ? null : r; });
const rounder = (f: (x: number) => number): ScalarFunction => fn(1, 1, a => { const n = numeric(a[0]); return n === null ? null : isInt(n) ? n : f(n as number); });
const same = (min: number, max: number): ScalarFunction => fn(min, max, a => a[0]);
const positive = (f: (x: number) => number) => math1(x => x <= 0 ? NaN : f(x));

const SCALAR_LIST: [string, ScalarFunction][] = [
  ['abs', fn(1, 1, a => {
    const v = a[0];
    if (v === null) return null;
    if (typeof v === 'bigint') { if (v === -(1n << 63n)) throw new SqlError('integer overflow'); return v < 0n ? -v : v; }
    return Math.abs(dbl(v));
  })],
  ['char', fn(0, 127, a => a.map(v => { const c = Number(toInt(v)); return c >= 0xd800 && c < 0xe000 ? '\ufffd\ufffd\ufffd' : c < 0 || c > 0x10ffff ? '\ufffd' : String.fromCodePoint(c); }).join(''))],
  ['coalesce', fn(2, 127, a => a.find(v => v !== null) ?? null)],
  ['ifnull', fn(2, 2, a => a[0] ?? a[1])],
  ['concat', fn(1, 127, (a, h) => { const s = a.map(toText).join(''); check(h, s.length); return s; })],
  ['concat_ws', fn(2, 127, (a, h) => {
    if (a[0] === null) return null;
    const sep = toText(a[0]), parts = a.slice(1).filter(v => v !== null).map(toText);
    check(h, parts.reduce((n, s) => n + s.length, 0) + sep.length * parts.length);
    return parts.join(sep);
  })],
  ['format', fn(0, 127, printfFn)],
  ['printf', fn(0, 127, printfFn)],
  ['glob', fn(2, 2, (a, h) => isNull(a) ? null : glob(toText(a[0]), toText(a[1]), h) ? 1n : 0n)],
  ['like', fn(2, 3, (a, h) => isNull(a) ? null : like(toText(a[0]), toText(a[1]), a.length > 2 ? toText(a[2]) : null, h) ? 1n : 0n)],
  ['hex', fn(1, 1, (a, h) => { const b = a[0] === null ? new Uint8Array() : toBlob(a[0]); check(h, b.length * 2); return hexOf(b); })],
  ['unhex', fn(1, 2, unhex)],
  ['iif', fn(3, 3, a => truth(a[0]) ? a[1] : a[2])],
  ['instr', fn(2, 2, instr)],
  ['length', fn(1, 1, a => {
    const v = a[0];
    if (v === null) return null;
    if (v instanceof Uint8Array) return int(v.length);
    const s = toText(v), nul = s.indexOf('\0');
    return int(clen(nul < 0 ? s : s.slice(0, nul)));
  })],
  ['octet_length', fn(1, 1, a => a[0] === null ? null : int(toBlob(a[0]).length))],
  ['lower', fn(1, 1, a => a[0] === null ? null : toText(a[0]).replace(/[A-Z]+/g, m => m.toLowerCase()))],
  ['upper', fn(1, 1, a => a[0] === null ? null : toText(a[0]).replace(/[a-z]+/g, m => m.toUpperCase()))],
  ['ltrim', trimmer(true, false)], ['rtrim', trimmer(false, true)], ['trim', trimmer(true, true)],
  ['max', fn(2, 127, a => isNull(a) ? null : a.reduce((m, v) => compare(v, m) > 0 ? v : m))],
  ['min', fn(2, 127, a => isNull(a) ? null : a.reduce((m, v) => compare(v, m) < 0 ? v : m))],
  ['nullif', fn(2, 2, a => compare(a[0], a[1]) === 0 && a[0] !== null ? null : a[0])],
  ['quote', fn(1, 1, a => quoteValue(a[0]))],
  ['random', fn(0, 0, (_a, h) => h.random())],
  ['randomblob', fn(1, 1, (a, h) => {
    const n = Math.max(1, Number(toInt(a[0])));
    check(h, n);
    const out = new Uint8Array(n);
    for (let i = 0; i < n; i += 8) { let r = BigInt.asUintN(64, h.random()); for (let k = i; k < Math.min(n, i + 8); k++) { out[k] = Number(r & 255n); r >>= 8n; } if ((i & 0xffff) === 0) h.tick(1); }
    return out;
  })],
  ['zeroblob', fn(1, 1, (a, h) => { const n = Math.max(0, Number(toInt(a[0]))); check(h, n); return new Uint8Array(n); })],
  ['replace', fn(3, 3, replace)],
  ['round', fn(1, 2, round)],
  ['sign', fn(1, 1, a => { const n = numeric(a[0]); return n === null ? null : n > 0 ? 1n : n < 0 ? -1n : 0n; })],
  ['substr', fn(2, 3, substr)], ['substring', fn(2, 3, substr)],
  ['typeof', fn(1, 1, a => { const v = a[0]; return v === null ? 'null' : typeof v === 'bigint' ? 'integer' : typeof v === 'number' ? 'real' : typeof v === 'string' ? 'text' : 'blob'; })],
  ['unicode', fn(1, 1, a => { if (a[0] === null) return null; const s = toText(a[0]); return s ? int(s.codePointAt(0)!) : null; })],
  ['likely', same(1, 1)], ['unlikely', same(1, 1)],
  ['likelihood', fn(2, 2, a => { const p = a[1]; if (typeof p !== 'number' || p < 0 || p > 1) throw new SqlError('second argument to likelihood() must be a constant between 0.0 and 1.0'); return a[0]; })],
  ['acos', math1(Math.acos)], ['asin', math1(Math.asin)], ['atan', math1(Math.atan)], ['atan2', math2(Math.atan2)],
  ['ceil', rounder(Math.ceil)], ['ceiling', rounder(Math.ceil)], ['floor', rounder(Math.floor)], ['trunc', rounder(Math.trunc)],
  ['cos', math1(Math.cos)], ['sin', math1(Math.sin)], ['tan', math1(Math.tan)],
  ['degrees', math1(x => x * (180 / Math.PI))], ['radians', math1(x => x * (Math.PI / 180))],
  ['exp', math1(Math.exp)], ['ln', positive(Math.log)], ['log10', positive(Math.log10)], ['log2', positive(Math.log2)],
  ['log', { min: 1, max: 2, call: (a, h, j) => a.length === 1 ? SCALARS_BY_NAME.get('log10')!.call(a, h, j) : (() => { const b = numeric(a[0]), x = numeric(a[1]); return b === null || x === null || Number(b) <= 1 || Number(x) <= 0 ? null : Math.log(Number(x)) / Math.log(Number(b)); })() }],
  ['mod', math2((x, y) => x % y)],
  ['pi', fn(0, 0, () => Math.PI)],
  ['pow', math2((x, y) => x === 1 ? 1 : Math.pow(x, y))], ['power', math2((x, y) => x === 1 ? 1 : Math.pow(x, y))],
  ['sqrt', math1(Math.sqrt)], ['sinh', math1(Math.sinh)], ['cosh', math1(Math.cosh)], ['tanh', math1(Math.tanh)],
  ['asinh', math1(Math.asinh)], ['acosh', math1(Math.acosh)], ['atanh', math1(Math.atanh)],
  ...DATE_FUNCTIONS,
  ...JSON_SCALARS,
];

const SCALARS_BY_NAME = new Map<string, ScalarFunction>(SCALAR_LIST);
/** The scalar functions, by lower-case name. */
export const SCALARS: ReadonlyMap<string, ScalarFunction> = SCALARS_BY_NAME;

// Aggregates

/** Kahan-Babuska-Neumaier summation, as SQLite sums reals. */
class Sum {
  s = 0; c = 0;
  add(x: number) {
    const t = this.s + x;
    this.c += Math.abs(this.s) < Math.abs(x) ? (x - t) + this.s : (this.s - t) + x;
    this.s = t;
  }
  get value() { return Number.isFinite(this.s) ? this.s + this.c : this.s; }
}

function summer(kind: 'sum' | 'total' | 'avg'): AggregateFunction {
  return { min: 1, max: 1, start: () => {
    const k = new Sum();
    let n = 0, isum = 0n, approx = false, overflow = false;
    return {
      step(a) {
        const v = a[0];
        if (v === null) return;
        const t = v instanceof Uint8Array ? null : numeric(v);
        n++;
        if (typeof t === 'bigint') {
          k.add(Number(t));
          if (!approx && !overflow) { isum += t; if (isum > MAX64 || isum < -MAX64 - 1n) overflow = true; }
        } else { approx = true; overflow = false; k.add(t === null ? dbl(v) : t); }
      },
      result() {
        if (kind === 'total') return k.value;
        if (n === 0) return null;
        if (kind === 'avg') return k.value / n;
        if (overflow) throw new SqlError('integer overflow');
        return approx ? k.value : isum;
      },
    };
  } };
}

function extreme(sign: 1 | -1): AggregateFunction {
  return { min: 1, max: 1, start: () => {
    let best: Value = null, have = false;
    return {
      step(a) { const v = a[0]; if (v === null) return; if (!have || compare(v, best) * sign > 0) { best = v; have = true; } },
      result: () => best,
    };
  } };
}

function concatAgg(): AggregateFunction {
  return { min: 1, max: 2, start: h => {
    let out = '', first = true;
    return {
      step(a) {
        if (a[0] === null) return;
        const s = toText(a[0]), sep = first ? '' : a.length > 1 ? toText(a[1]) : ',';
        check(h, out.length + sep.length + s.length);
        out += sep + s;
        first = false;
      },
      result: () => first ? null : out,
    };
  } };
}

const AGG_LIST: [string, AggregateFunction][] = [
  ['count', { min: 0, max: 1, start: () => { let n = 0n; return { step: a => { if (a.length === 0 || a[0] !== null) n++; }, result: () => n }; } }],
  ['sum', summer('sum')], ['total', summer('total')], ['avg', summer('avg')],
  ['min', extreme(-1)], ['max', extreme(1)],
  ['group_concat', concatAgg()],
  ['string_agg', { ...concatAgg(), min: 2, max: 2 }],
  ...JSON_AGGREGATES,
];

/** The aggregate functions, by lower-case name. */
export const AGGREGATES: ReadonlyMap<string, AggregateFunction> = new Map(AGG_LIST);
