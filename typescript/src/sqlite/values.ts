/** SQLite's values and the rules for comparing and converting them. An INTEGER is a bigint and a REAL is a number, so 1 and 1.0 stay apart. */
export type Value = null | bigint | number | string | Uint8Array;
export type Affinity = 'INTEGER' | 'REAL' | 'NUMERIC' | 'TEXT' | 'BLOB';
export type Collation = 'BINARY' | 'NOCASE' | 'RTRIM';

/** An error SQLite would give. `code` is its result code: 1 for a wrong statement, 19 for a constraint, ... */
export class SqlError extends Error {
  constructor(message: string, readonly code = 1) { super(message); }
}

const encoder = new TextEncoder(), decoder = new TextDecoder('utf-8', { ignoreBOM: true });
export const toUtf8 = (s: string) => encoder.encode(s);
export const fromUtf8 = (b: Uint8Array) => decoder.decode(b);

const MIN = -(1n << 63n), MAX = (1n << 63n) - 1n;
export const fits = (n: bigint) => n >= MIN && n <= MAX;

/** The affinity of a declared column type. */
export function affinityOf(type: string): Affinity {
  const t = type.toUpperCase();
  return t.includes('INT') ? 'INTEGER' : /CHAR|CLOB|TEXT/.test(t) ? 'TEXT' : t === '' || t.includes('BLOB') ? 'BLOB' : /REAL|FLOA|DOUB/.test(t) ? 'REAL' : 'NUMERIC';
}

/** A REAL as text: 15 significant digits, always with a point ("2.0", "1.0e+20"). */
export function realText(r: number, digits = 15): string {
  if (Number.isNaN(r)) return '';
  if (!Number.isFinite(r)) return r > 0 ? 'Inf' : '-Inf';
  if (r === 0) return '0.0';
  const [m, e] = (digits > 15 ? r.toExponential() : r.toExponential(digits - 1)).split('e'), exp = Number(e), sign = m.startsWith('-') ? '-' : '';
  const figures = m.replace(/[-.]/g, '').replace(/0+$/, '') || '0';
  if (exp < -4 || exp >= digits) return `${sign}${figures[0]}.${figures.slice(1) || '0'}e${exp < 0 ? '-' : '+'}${String(Math.abs(exp)).padStart(2, '0')}`;
  if (exp < 0) return `${sign}0.${'0'.repeat(-exp - 1)}${figures}`;
  return `${sign}${figures.slice(0, exp + 1).padEnd(exp + 1, '0')}.${figures.slice(exp + 1) || '0'}`;
}

const NUMBER = /^[ \t\n\v\f\r]*([+-]?(?:\d+(\.\d*)?|(\.\d+))([eE][+-]?\d+)?)/;

/** The number a text starts with. `whole`: only when all of it is a number, else null. */
export function parseNumber(s: string, whole: boolean): bigint | number | null {
  const m = NUMBER.exec(s);
  if (!m || (whole && s.slice(m[0].length).trim() !== '')) return whole ? null : 0n;
  if (m[2] === undefined && m[3] === undefined && m[4] === undefined) { const n = BigInt(m[1].replace('+', '')); if (fits(n)) return n; }
  return Number(m[1]);
}

/** A REAL as an INTEGER when nothing is lost by it. */
export function exactInt(r: number): bigint | null {
  return Number.isInteger(r) && Math.abs(r) < 9.2e18 ? BigInt(r) : null;
}

/** What storing `v` in a column of this affinity makes of it. */
export function applyAffinity(v: Value, a: Affinity): Value {
  if (a === 'BLOB' || v === null || v instanceof Uint8Array) return v;
  if (a === 'TEXT') return typeof v === 'string' ? v : toText(v);
  const n = typeof v === 'string' ? parseNumber(v, true) : v;
  if (n === null) return v;
  if (a === 'REAL') return Number(n);
  // text such as '3.0' becomes an integer; a real only in an INTEGER or NUMERIC column, which is here
  return typeof n === 'number' ? exactInt(n) ?? n : n;
}

export function toText(v: Value): string {
  return v === null ? '' : typeof v === 'string' ? v : typeof v === 'bigint' ? v.toString() : typeof v === 'number' ? realText(v) : fromUtf8(v);
}
export const toBlob = (v: Value): Uint8Array => v instanceof Uint8Array ? v : toUtf8(toText(v));
/** A value as a number for arithmetic; not for NULL. */
export const toNumber = (v: Value): bigint | number => typeof v === 'bigint' || typeof v === 'number' ? v : parseNumber(toText(v), false)!;
/** A number cut to an INTEGER, as CAST does. */
export function toInt(v: Value): bigint {
  // the digits a text starts with: '1e3' casts to 1
  if (typeof v === 'string' || v instanceof Uint8Array) { const n = BigInt(/^\s*([+-]?\d+)/.exec(toText(v))?.[1].replace('+', '') ?? 0); return n > MAX ? MAX : n < MIN ? MIN : n; }
  if (typeof v === 'bigint') return v;
  if (v === null || Number.isNaN(v)) return 0n;
  return v >= 9.223372036854775807e18 ? MAX : v <= -9.223372036854775808e18 ? MIN : BigInt(Math.trunc(v));
}

export function cast(v: Value, a: Affinity): Value {
  if (v === null) return null;
  switch (a) {
    case 'TEXT': return toText(v);
    case 'BLOB': return toBlob(v);
    case 'INTEGER': return toInt(v);
    case 'REAL': return Number(toNumber(v));
    default: { if (typeof v === 'bigint' || typeof v === 'number') return v; const n = toNumber(v); return typeof n === 'number' ? exactInt(n) ?? n : n; }
  }
}

export function truth(v: Value): boolean | null {
  if (v === null) return null;
  const n = toNumber(v);
  return typeof n === 'bigint' ? n !== 0n : n !== 0;
}

/** Folds a text the way a collation compares it. NOCASE is ASCII only, as in SQLite. */
export const fold = (s: string, c: Collation) => c === 'BINARY' ? s : c === 'NOCASE' ? s.replace(/[A-Z]+/g, m => m.toLowerCase()) : s.replace(/ +$/, '');

function compareText(a: string, b: string): number {
  if (a === b) return 0;
  const n = Math.min(a.length, b.length);
  for (let i = 0; i < n; i++) {
    const x = a.charCodeAt(i), y = b.charCodeAt(i);
    // by code point, which is the order of the UTF-8 bytes: a surrogate stands for something above U+FFFF
    if (x !== y) return (x >= 0xd800 && x < 0xe000 ? x + 0x10000 : x) - (y >= 0xd800 && y < 0xe000 ? y + 0x10000 : y);
  }
  return a.length - b.length;
}

function compareBytes(a: Uint8Array, b: Uint8Array): number {
  for (let i = 0; i < a.length && i < b.length; i++) if (a[i] !== b[i]) return a[i] - b[i];
  return a.length - b.length;
}

const rank = (v: Value) => v === null ? 0 : typeof v === 'bigint' || typeof v === 'number' ? 1 : typeof v === 'string' ? 2 : 3;

/** The order of two values: NULL, numbers, text, blobs. */
export function compare(a: Value, b: Value, c: Collation = 'BINARY'): number {
  const x = rank(a), y = rank(b);
  if (x !== y) return x - y;
  if (x === 0) return 0;
  if (x === 1) return a! < b! ? -1 : a! > b! ? 1 : 0; // a bigint and a number compare exactly
  return x === 2 ? compareText(fold(a as string, c), fold(b as string, c)) : compareBytes(a as Uint8Array, b as Uint8Array);
}

/** A string that is the same for two values exactly when they compare equal. */
export function keyOf(v: Value, c: Collation = 'BINARY'): string {
  if (v === null) return '0';
  if (typeof v === 'bigint') return 'n' + v;
  if (typeof v === 'number') return 'n' + (Number.isInteger(v) && Math.abs(v) < 2 ** 63 ? BigInt(v) : v);
  if (typeof v === 'string') { const t = fold(v, c); return 't' + t.length.toString(36) + ':' + t; }
  let hex = 'b' + v.length.toString(36) + ':';
  for (const b of v) hex += String.fromCharCode(b);
  return hex;
}
