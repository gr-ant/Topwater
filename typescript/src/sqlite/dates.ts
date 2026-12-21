/** SQLite's date and time functions: time values, modifiers and strftime. The machine's zone is UTC, so 'localtime' and 'utc' change nothing. */
import { SqlError, parseNumber, toText, type Value } from './values.js';
import type { FunctionHost, ScalarFunction } from './functions.js';

// A date is a Julian day in milliseconds (jd), or a calendar date and a time of day, whichever was set last; the flags say which are current.
interface Dt { jd: number; Y: number; M: number; D: number; h: number; m: number; s: number; tz: number; vJD: boolean; vYMD: boolean; vHMS: boolean; vTZ: boolean; raw: boolean; err: boolean; sub: boolean }

const UNIX = 210866760000000, MAXJD = 464269060799999;
const isSpace = (c: string | undefined) => c === ' ' || c === '\t' || c === '\n' || c === '\v' || c === '\f' || c === '\r';
const isDigit = (c: string | undefined) => c !== undefined && c >= '0' && c <= '9';
const fresh = (): Dt => ({ jd: 0, Y: 0, M: 0, D: 0, h: 0, m: 0, s: 0, tz: 0, vJD: false, vYMD: false, vHMS: false, vTZ: false, raw: false, err: false, sub: false });

function toJD(p: Dt): void {
  if (p.vJD) return;
  let Y = p.vYMD ? p.Y : 2000, M = p.vYMD ? p.M : 1;
  const D = p.vYMD ? p.D : 1;
  if (M <= 2) { Y--; M += 12; }
  const A = Math.trunc(Y / 100), B = 2 - A + Math.trunc(A / 4), X1 = Math.trunc(36525 * (Y + 4716) / 100), X2 = Math.trunc(30.6001 * (M + 1));
  p.jd = Math.trunc((X1 + X2 + D + B - 1524.5) * 86400000);
  p.vJD = true;
  if (p.vHMS) {
    p.jd += p.h * 3600000 + p.m * 60000 + Math.trunc(p.s * 1000 + 0.5);
    if (p.vTZ) { p.jd -= p.tz * 60000; p.vYMD = p.vHMS = p.vTZ = false; }
  }
}

function toYMD(p: Dt): void {
  if (p.vYMD) return;
  if (!p.vJD) { p.Y = 2000; p.M = 1; p.D = 1; } else if (p.jd < 0 || p.jd > MAXJD) { p.err = true; return; } else {
    const Z = Math.trunc((p.jd + 43200000) / 86400000), alpha = Math.trunc((Z - 1867216.25) / 36524.25), A = Z + 1 + alpha - Math.trunc(alpha / 4), B = A + 1524;
    const C = Math.trunc((B - 122.1) / 365.25), D = Math.trunc(36525 * (C & 32767) / 100), E = Math.trunc((B - D) / 30.6001), X1 = Math.trunc(30.6001 * E);
    p.D = B - D - X1; p.M = E < 14 ? E - 1 : E - 13; p.Y = p.M > 2 ? C - 4716 : C - 4715;
  }
  p.vYMD = true;
}

function toHMS(p: Dt): void {
  if (p.vHMS) return;
  toJD(p);
  let s = (p.jd + 43200000) % 86400000;
  p.s = s / 1000;
  s = Math.trunc(p.s);
  p.s -= s;
  p.h = Math.trunc(s / 3600);
  s -= p.h * 3600;
  p.m = Math.trunc(s / 60);
  p.s += s - p.m * 60;
  p.vHMS = true;
}

const toYMDHMS = (p: Dt) => { toYMD(p); toHMS(p); };
const clear = (p: Dt) => { p.vYMD = p.vHMS = p.vTZ = false; };

const LIMITS: Record<string, [number, number]> = { a: [12, 0], b: [14, 0], c: [24, 0], d: [31, 0], e: [59, 0], f: [9999, 0] };
/** Reads fixed-width numbers such as "20c:20e": two digits up to 24, a colon, two digits up to 59. Returns the values and where it stopped. */
function getDigits(z: string, at: number, fmt: string): [number[], number] | null {
  const out: number[] = [];
  for (let k = 0; k < fmt.length;) {
    const n = Number(fmt[k]), [mx, mn] = LIMITS[fmt[k + 2]]; // a token is: digit count, a flag SQLite uses for its own checks, the limit's letter
    let v = 0;
    for (let j = 0; j < n; j++) { if (!isDigit(z[at])) return null; v = v * 10 + z.charCodeAt(at++) - 48; }
    if (v > mx || v < mn) return null;
    out.push(v);
    k += 3;
    if (k < fmt.length && !isDigit(fmt[k])) { if (z[at] !== fmt[k]) return null; at++; k++; }
  }
  return [out, at];
}

function parseTimezone(z: string, at: number, p: Dt): boolean {
  while (isSpace(z[at])) at++;
  p.tz = 0;
  const c = z[at];
  if (c === '-' || c === '+') {
    const r = getDigits(z, at + 1, '20b:20e');
    if (!r) return true;
    p.tz = (c === '-' ? -1 : 1) * (r[0][1] + r[0][0] * 60);
    at = r[1];
  } else if (c === 'Z' || c === 'z') at++;
  else return c !== undefined;
  while (isSpace(z[at])) at++;
  return at < z.length;
}

/** HH:MM[:SS[.fff]] then an optional zone. Returns true when it is not one. */
function parseHhMmSs(z: string, at: number, p: Dt): boolean {
  const r = getDigits(z, at, '20c:20e');
  if (!r) return true;
  let [[h, m]] = [r[0]], s = 0, ms = 0;
  at = r[1];
  if (z[at] === ':') {
    const q = getDigits(z, at + 1, '20e');
    if (!q) return true;
    s = q[0][0]; at = q[1];
    if (z[at] === '.' && isDigit(z[at + 1])) {
      let scale = 1;
      at++;
      while (isDigit(z[at])) { ms = ms * 10 + z.charCodeAt(at) - 48; scale *= 10; at++; }
      ms /= scale;
    }
  }
  p.vJD = false; p.raw = false; p.vHMS = true; p.h = h; p.m = m; p.s = s + ms;
  if (parseTimezone(z, at, p)) return true;
  p.vTZ = p.tz !== 0;
  return false;
}

function parseYmd(z: string): Dt | null {
  const p = fresh();
  let at = 0, neg = false;
  if (z[0] === '-') { neg = true; at = 1; }
  const r = getDigits(z, at, '40f-20a-20d');
  if (!r) return null;
  at = r[1];
  while (isSpace(z[at]) || z[at] === 'T') at++;
  if (parseHhMmSs(z, at, p)) { if (at < z.length) return null; p.vHMS = false; }
  p.vJD = false; p.vYMD = true; p.Y = neg ? -r[0][0] : r[0][0]; p.M = r[0][1]; p.D = r[0][2];
  if (p.vTZ) toJD(p);
  return p;
}

function setRaw(p: Dt, r: number): void {
  p.s = r; p.raw = true;
  if (r >= 0 && r < 5373484.5) { p.jd = Math.trunc(r * 86400000 + 0.5); p.vJD = true; }
}

function parseTimeValue(z: string, host: FunctionHost): Dt | null {
  let p = parseYmd(z);
  if (p) return p;
  p = fresh();
  if (!parseHhMmSs(z, 0, p)) return p;
  p = fresh();
  if (z.toLowerCase() === 'now') { p.jd = Math.trunc(host.now()) + UNIX; p.vJD = true; return p; }
  const n = parseNumber(z, true);
  if (n === null) return null;
  setRaw(p, Number(n));
  return p;
}

// name, largest magnitude, milliseconds in one
const UNITS: [string, number, number][] = [['second', 4.6427e+14, 1000], ['minute', 7.7379e+12, 60000], ['hour', 1.2897e+11, 3600000], ['day', 5373485.0, 86400000], ['month', 176546.0, 2592000000], ['year', 14713.0, 31536000000]];

/** Applies the idx'th modifier (1-based); returns true when it is not a valid one. */
function modify(p: Dt, mod: string, idx: number): boolean {
  if (mod.length > 30 || mod.length < 1) return true;
  const z = mod.toLowerCase();
  switch (z) {
    case 'auto': {
      if (idx > 1 || !p.raw) return true;
      const r = p.s;
      if (r >= 0 && r < 5373484.5) p.jd = Math.trunc(r * 86400000 + 0.5);
      else if (r >= -210866760000 && r <= 253402300799) p.jd = Math.trunc(r * 1000 + UNIX + 0.5);
      else return true;
      p.vJD = true; clear(p);
      return false;
    }
    case 'julianday': if (idx > 1) return true; if (p.vJD && p.raw) { p.raw = false; return false; } return true;
    case 'unixepoch': {
      if (idx > 1 || !p.raw) return true;
      const r = p.s * 1000 + UNIX;
      if (!(r >= 0 && r < 464269060800000)) return true;
      clear(p); p.jd = Math.trunc(r + 0.5); p.vJD = true; p.raw = false;
      return false;
    }
    case 'localtime': case 'utc': return false;
    case 'subsec': case 'subsecond': p.sub = true; return false;
  }
  if (z.startsWith('start of ')) {
    if (!p.vJD && !p.vYMD && !p.vHMS) return true;
    const w = z.slice(9);
    if (w !== 'month' && w !== 'year' && w !== 'day') return true;
    toYMD(p);
    p.vHMS = true; p.h = p.m = 0; p.s = 0; p.raw = false; p.vTZ = false; p.vJD = false;
    if (w === 'month') p.D = 1; else if (w === 'year') { p.M = 1; p.D = 1; }
    return false;
  }
  if (z.startsWith('weekday ')) {
    const n = parseNumber(z.slice(8), true);
    if (n === null || Number(n) < 0 || Number(n) >= 7 || !Number.isInteger(Number(n))) return true;
    toYMDHMS(p); p.vTZ = false; p.vJD = false; toJD(p);
    let Z = Math.trunc((p.jd + 129600000) / 86400000) % 7;
    if (Z > Number(n)) Z -= 7;
    p.jd += (Number(n) - Z) * 86400000;
    clear(p);
    return false;
  }
  const c = z[0];
  if (c !== '+' && c !== '-' && !isDigit(c)) return true;
  let n = 1;
  for (; n < z.length; n++) {
    if (z[n] === ':' || isSpace(z[n])) break;
    if (z[n] === '-' && ((n === 5 && /^\d{4}$/.test(z.slice(1, 5))) || (n === 6 && /^\d{5}$/.test(z.slice(1, 6))))) break;
  }
  const num = parseNumber(z.slice(0, n), true);
  if (num === null) return true;
  let r = Number(num), z2 = 0, n2 = n;
  if (z[n] === '-') {
    // (+|-)YYYY-MM-DD [HH:MM[:SS[.fff]]] moves by years, months and days
    if (c !== '+' && c !== '-') return true;
    const dd = n === 5 ? getDigits(z, 1, '40f-20a-20d') : null; // shortcut: five-digit years are not supported
    if (!dd) return true;
    let [Y, M, D] = dd[0];
    if (M >= 12 || D >= 31) return true;
    toYMDHMS(p);
    p.vJD = false;
    if (c === '-') { p.Y -= Y; p.M -= M; D = -D; } else { p.Y += Y; p.M += M; }
    const x = p.M > 0 ? Math.trunc((p.M - 1) / 12) : Math.trunc((p.M - 12) / 12);
    p.Y += x; p.M -= x * 12;
    toJD(p);
    p.vHMS = false; p.vYMD = false;
    p.jd += D * 86400000;
    const end = 11;
    if (z.length === end) return false;
    if (isSpace(z[end]) && getDigits(z, end + 1, '20c:20e')) { z2 = end + 1; n2 = 2; } else return true;
  }
  if (z[z2 + n2] === ':') {
    // (+|-)HH:MM[:SS[.fff]] moves by that much time
    const tx = fresh();
    if (!isDigit(z[z2])) z2++;
    if (parseHhMmSs(z, z2, tx)) return true;
    toJD(tx);
    tx.jd -= 43200000;
    tx.jd -= Math.trunc(tx.jd / 86400000) * 86400000;
    if (c === '-') tx.jd = -tx.jd;
    toJD(p); clear(p);
    p.jd += tx.jd;
    return false;
  }
  // (+|-)NNN unit
  let u = z.slice(n).replace(/^[ \t\n\v\f\r]+/, '');
  if (u.length > 10 || u.length < 3) return true;
  if (u.endsWith('s')) u = u.slice(0, -1);
  toJD(p);
  const rounder = r < 0 ? -0.5 : 0.5;
  const i = UNITS.findIndex(([name, lim]) => name === u && r > -lim && r < lim);
  if (i < 0) { clear(p); return true; }
  if (i === 4) {
    toYMDHMS(p);
    p.M += Math.trunc(r);
    const x = p.M > 0 ? Math.trunc((p.M - 1) / 12) : Math.trunc((p.M - 12) / 12);
    p.Y += x; p.M -= x * 12;
    p.vJD = false;
    r -= Math.trunc(r);
  } else if (i === 5) {
    toYMDHMS(p);
    p.Y += Math.trunc(r);
    p.vJD = false;
    r -= Math.trunc(r);
  }
  toJD(p);
  p.jd += Math.trunc(r * UNITS[i][2] + rounder);
  clear(p);
  return false;
}

/** Reads args[first] as a time value and the rest as modifiers. Null when the result is NULL. */
function readDate(args: Value[], first: number, host: FunctionHost): Dt | null {
  let p: Dt | null;
  const v = args[first];
  if (first >= args.length) { p = fresh(); p.jd = Math.trunc(host.now()) + UNIX; p.vJD = true; }
  else if (v === null) return null;
  else if (typeof v === 'bigint' || typeof v === 'number') { p = fresh(); setRaw(p, Number(v)); }
  else { p = parseTimeValue(toText(v), host); if (!p) return null; }
  for (let i = first + 1; i < args.length; i++) {
    const m = args[i];
    if (m === null) return null;
    const t = toText(m);
    // a number too large for a Julian day only means something to 'unixepoch' and 'auto'
    if (p.raw && !p.vJD && !/^(unixepoch|auto)$/i.test(t)) return null;
    if (modify(p, t, i - first)) return null;
  }
  if (p.raw && !p.vJD) return null;
  toJD(p);
  if (p.err || p.jd < 0 || p.jd > MAXJD) return null;
  clear(p); // what was parsed may name day 30 of February: from here on only the Julian day counts
  return p;
}

const pad = (n: number, w: number) => String(n).padStart(w, '0');

function timeText(p: Dt, withMs: boolean): string {
  toHMS(p);
  return withMs || p.sub ? `${pad(p.h, 2)}:${pad(p.m, 2)}:${p.s.toFixed(3).padStart(6, '0')}` : `${pad(p.h, 2)}:${pad(p.m, 2)}:${pad(Math.trunc(p.s), 2)}`;
}

function strftime(fmt: string, p: Dt, host: FunctionHost): string | null {
  toYMDHMS(p);
  if (p.err) return null;
  const dayNum = (jd: number) => Math.floor((jd + 43200000) / 86400000);
  const yearStart = (y: number) => { const j = fresh(); j.vYMD = true; j.Y = y; j.M = 1; j.D = 1; toJD(j); return j.jd; };
  const yday = dayNum(p.jd) - dayNum(yearStart(p.Y)); // 0-based
  const wdMon = dayNum(p.jd) % 7, wdSun = Math.trunc((p.jd + 129600000) / 86400000) % 7;
  const iso = () => {
    // ISO 8601: the week belongs to the year of its Thursday, and week 1 holds the year's first Thursday
    const thu = fresh();
    thu.vJD = true; thu.jd = p.jd + (3 - wdMon) * 86400000;
    toYMD(thu);
    return [thu.Y, Math.floor((dayNum(thu.jd) - dayNum(yearStart(thu.Y))) / 7) + 1];
  };
  let out = '';
  const emit = (s: string) => { out += s; if (out.length > host.maxLength) throw new SqlError('string or blob too big', 18); };
  for (let i = 0; i < fmt.length; i++) {
    if (fmt[i] !== '%') { emit(fmt[i]); continue; }
    const c = fmt[++i];
    const h12 = p.h % 12 === 0 ? 12 : p.h % 12;
    switch (c) {
      case 'd': emit(pad(p.D, 2)); break;
      case 'e': emit(String(p.D).padStart(2, ' ')); break;
      case 'f': emit(p.s.toFixed(3).padStart(6, '0')); break;
      case 'F': emit(`${pad(p.Y, 4)}-${pad(p.M, 2)}-${pad(p.D, 2)}`); break;
      case 'g': emit(pad(iso()[0] % 100, 2)); break;
      case 'G': emit(pad(iso()[0], 4)); break;
      case 'H': emit(pad(p.h, 2)); break;
      case 'I': emit(pad(h12, 2)); break;
      case 'j': emit(pad(yday + 1, 3)); break;
      case 'J': emit(realG(p.jd / 86400000)); break;
      case 'k': emit(String(p.h).padStart(2, ' ')); break;
      case 'l': emit(String(h12).padStart(2, ' ')); break;
      case 'm': emit(pad(p.M, 2)); break;
      case 'M': emit(pad(p.m, 2)); break;
      case 'p': emit(p.h < 12 ? 'AM' : 'PM'); break;
      case 'P': emit(p.h < 12 ? 'am' : 'pm'); break;
      case 'R': emit(`${pad(p.h, 2)}:${pad(p.m, 2)}`); break;
      case 's': emit(String(Math.floor(p.jd / 1000) - UNIX / 1000)); break;
      case 'S': emit(pad(Math.trunc(p.s), 2)); break;
      case 'T': emit(`${pad(p.h, 2)}:${pad(p.m, 2)}:${pad(Math.trunc(p.s), 2)}`); break;
      case 'u': emit(String(wdSun === 0 ? 7 : wdSun)); break;
      case 'U': emit(pad(Math.trunc((yday + 7 - wdSun) / 7), 2)); break;
      case 'V': emit(pad(iso()[1], 2)); break;
      case 'w': emit(String(wdSun)); break;
      case 'W': emit(pad(Math.trunc((yday + 7 - wdMon) / 7), 2)); break;
      case 'Y': emit(pad(p.Y, 4)); break;
      case '%': emit('%'); break;
      default: return null;
    }
  }
  return out;
}

/** %.16g, as strftime('%J') prints it. */
function realG(r: number): string {
  const s = r.toPrecision(16);
  return (s.includes('e') ? s : s.includes('.') ? s.replace(/0+$/, '').replace(/\.$/, '') : s);
}

const DATES = (kind: 'date' | 'time' | 'datetime' | 'julianday' | 'unixepoch'): ScalarFunction => ({
  min: 0, max: 127,
  call(args, host) {
    const p = readDate(args, 0, host);
    if (!p) return null;
    switch (kind) {
      case 'date': toYMD(p); return `${pad(p.Y, 4)}-${pad(p.M, 2)}-${pad(p.D, 2)}`;
      case 'time': return timeText(p, false);
      case 'datetime': toYMD(p); return `${pad(p.Y, 4)}-${pad(p.M, 2)}-${pad(p.D, 2)} ${timeText(p, false)}`;
      case 'julianday': return p.jd / 86400000;
      default: return p.sub ? (p.jd - UNIX) / 1000 : BigInt(Math.floor(p.jd / 1000) - UNIX / 1000);
    }
  },
});

export const DATE_FUNCTIONS: [string, ScalarFunction][] = [
  ['date', DATES('date')], ['time', DATES('time')], ['datetime', DATES('datetime')], ['julianday', DATES('julianday')], ['unixepoch', DATES('unixepoch')],
  ['strftime', { min: 1, max: 127, call(args, host) {
    if (args[0] === null) return null;
    const p = readDate(args, 1, host);
    return p ? strftime(toText(args[0]), p, host) : null;
  } }],
];
