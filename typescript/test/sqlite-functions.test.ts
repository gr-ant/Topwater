// The SQL functions against real SQLite (node:sqlite) as an oracle: the same value, the same type, or an error in both.
import { DatabaseSync } from 'node:sqlite';
import { describe, expect, test } from 'vitest';
import { AGGREGATES, SCALARS, arrow, glob, jsonRows, like, type FunctionHost } from '../src/sqlite/functions.js';
import { SqlError, type Value } from '../src/sqlite/values.js';

process.env.TZ = 'UTC'; // 'localtime' must change nothing
const NOW = Date.UTC(2023, 5, 15, 12, 34, 56, 789);
const mkHost = (over: Partial<FunctionHost> = {}): FunctionHost => ({ now: () => NOW, random: () => 0x0123456789abcdefn, maxLength: 1_000_000, tick() {}, ...over });
const host = mkHost();
const db = new DatabaseSync(':memory:');

/** A function call used as an argument, so json_array(json('[1]')) can nest. */
class Call { constructor(readonly name: string, readonly args: Arg[]) {} }
type Arg = Value | Call;
const call = (name: string, ...args: Arg[]) => new Call(name, args);
const X = (hex: string) => Uint8Array.from(Buffer.from(hex, 'hex'));
const MAX = 9223372036854775807n, MIN = -9223372036854775808n;

function lit(v: Arg): string {
  if (v instanceof Call) return `${v.name}(${v.args.map(lit).join(',')})`;
  if (v === null) return 'NULL';
  if (typeof v === 'bigint') return String(v);
  if (typeof v === 'number') return !Number.isFinite(v) ? (v > 0 ? '9e999' : '-9e999') : /[.e]/.test(String(v)) ? String(v) : v + '.0';
  if (typeof v === 'string') return `'${v.replace(/'/g, "''")}'`;
  return `X'${Buffer.from(v).toString('hex')}'`;
}

function theirs(expr: string): Value | Error {
  try {
    const s = db.prepare(`select typeof(${expr}) t, ${expr} v`);
    s.setReadBigInts(true);
    const r = s.get() as { t: string; v: Value };
    // typeof tells 1 from 1.0 when the driver cannot
    return r.t === 'real' && typeof r.v === 'bigint' ? Number(r.v) : r.v;
  } catch (e) { return e as Error; }
}

function evalMine(a: Arg): Value {
  if (!(a instanceof Call)) return a;
  const f = SCALARS.get(a.name)!;
  return f.call(a.args.map(evalMine), host, a.args.map(x => x instanceof Call && SCALARS.get(x.name)!.json === true));
}
const mine = (c: Call): Value | Error => { try { return evalMine(c); } catch (e) { return e as Error; } };

function same(a: Value | Error, b: Value | Error, tol: boolean): boolean {
  if (a instanceof Error || b instanceof Error) return a instanceof Error && b instanceof Error;
  if (a === null || b === null) return a === b;
  if (typeof a !== typeof b) return false;
  if (a instanceof Uint8Array) return b instanceof Uint8Array && Buffer.compare(a, b as Uint8Array) === 0;
  if (typeof a === 'number') return a === b || (tol && Math.abs(a - (b as number)) <= 1e-12 * Math.max(1, Math.abs(a)));
  return a === b;
}
const show = (v: Value | Error) => v instanceof Error ? `ERROR ${v.message}` : typeof v === 'bigint' ? v + 'n' : v instanceof Uint8Array ? 'x' + Buffer.from(v).toString('hex') : typeof v === 'number' ? String(v) + 'r' : JSON.stringify(v);

// Where this engine and SQLite 3.54 differ on purpose: [function, argument test, reason].
const KNOWN: [string, (a: Arg[]) => boolean, string][] = [
  // 3.54 accepts a negative weekday and 'auto' on a time value that is not a number; 3.45 does not
  ['*', a => a.includes('weekday -1') || (a.includes('auto') && typeof a[0] === 'string' && /:|^-?\d{4}-/.test(a[0])), 'newer date modifiers'],
  // a number too big for a Julian day: 3.54 goes on with 2000-01-01 for 'localtime' and garbage for 'utc'
  ['*', a => (a.includes('localtime') || a.includes('utc')) && (typeof a[0] === 'bigint' || typeof a[0] === 'number') && Math.abs(Number(a[0])) >= 5373484.5, 'out-of-range number with localtime/utc'],
];
const known = (c: Call) => KNOWN.find(([n, t]) => (n === '*' || n === c.name) && t(c.args))?.[2];

let compared = 0;
function compareAll(cases: Call[], tol = false) {
  const bad: string[] = [];
  for (const c of cases) {
    if (known(c)) continue;
    compared++;
    let m = mine(c);
    if (typeof m === 'string') m = m.split('\0')[0]; // node:sqlite reads text as a C string
    const t = theirs(lit(c));
    if (!same(m, t, tol)) bad.push(`${lit(c)}\n   mine:   ${show(m)}\n   sqlite: ${show(t)}`);
  }
  expect(bad.slice(0, 12).join('\n')).toBe('');
  expect(bad.length).toBe(0);
}

const cross = (name: string, ...pools: Arg[][]): Call[] => pools.reduce<Arg[][]>((acc, p) => acc.flatMap(a => p.map(v => [...a, v])), [[]]).map(a => call(name, ...a));

const V: Value[] = [null, 0n, 1n, -1n, 7n, 255n, MAX, MIN, 1.5, -2.5, 0.5, 1e20, 123456.789, '', 'abc', 'ABC', ' a b ', '12', '1.5', '  7  ', '12abc', '0x10', '1e3', 'héllo', '日本語', 'a😀b', X(''), X('c3a941'), X('6162')];
const T: Value[] = [null, '', 'abc', 'héllo', 'a😀b', '12345', X('010203'), 1234n, 'aXbXc'];
const N: Value[] = [null, 0n, 1n, 2n, 3n, -1n, -2n, -4n, 5n, 6n, 100n, MAX, '2', 1.9, 'x'];

describe('scalar functions against SQLite', () => {
  test('unary functions over many values', () => {
    for (const f of ['hex', 'length', 'octet_length', 'quote', 'typeof', 'sign']) compareAll(cross(f, [X('00ff41'), X('00'), X('ff')]));
    for (const f of ['abs', 'hex', 'length', 'lower', 'upper', 'octet_length', 'quote', 'sign', 'typeof', 'unicode', 'trim', 'ltrim', 'rtrim', 'likely', 'unlikely', 'unhex', 'round', 'json_valid', 'json_quote']) compareAll(cross(f, V));
  });
  test('maths functions', () => {
    for (const f of ['acos', 'asin', 'atan', 'ceil', 'ceiling', 'cos', 'degrees', 'exp', 'floor', 'ln', 'log', 'log10', 'log2', 'radians', 'sin', 'sqrt', 'tan', 'trunc', 'sinh', 'cosh', 'tanh', 'asinh', 'acosh', 'atanh']) compareAll(cross(f, V), true);
    compareAll(cross('pi'), true);
    for (const f of ['atan2', 'mod', 'pow', 'power', 'log']) compareAll(cross(f, V.slice(0, 20), V.slice(0, 20)), true);
  });
  test('two-argument functions', () => {
    for (const f of ['instr', 'nullif', 'ifnull', 'coalesce', 'max', 'min', 'trim', 'ltrim', 'rtrim', 'glob', 'like', 'concat', 'concat_ws', 'unhex', 'round']) compareAll(cross(f, V, V));
  });
  test('three-argument functions', () => {
    const S: Value[] = [null, '', 'abc', 'aXbXc', 'é', X('6162'), 5n];
    for (const f of ['replace', 'iif', 'coalesce', 'max', 'min', 'concat', 'concat_ws']) compareAll(cross(f, S, S, S));
    compareAll(cross('like', ['a%', 'A_C', '%\\%%', '%'], ['abc', 'a%', 'ABC'], ['\\', '', 'x', null]));
  });
  test('substr and substring', () => {
    compareAll(cross('substr', T, N));
    compareAll(cross('substr', T, N, N));
    compareAll(cross('substring', T.slice(0, 5), N, N));
  });
  test('char, zeroblob, randomblob, random', () => {
    compareAll([call('char'), call('char', 72n, 105n), call('char', 8364n), call('char', -1n), call('char', 1114112n), call('char', 128512n, 65n), call('char', 55296n), call('length', call('char', 0n, 65n)), call('length', call('char', null))]);
    compareAll([...[-5n, 0n, 1n, 10n, null, '3', 2.5].map(n => call('zeroblob', n)), ...[-5n, 0n, 1n, 10n, 17n, '3'].map(n => call('length', call('randomblob', n)))]);
    expect(SCALARS.get('random')!.call([], host, [])).toBe(0x0123456789abcdefn);
    expect(SCALARS.get('randomblob')!.call([9n], host, [])).toEqual(Uint8Array.from([0xef, 0xcd, 0xab, 0x89, 0x67, 0x45, 0x23, 0x01, 0xef]));
  });
  test('likelihood', () => {
    compareAll([call('likelihood', 5n, 0.5), call('likelihood', 5n, 2n), call('likelihood', 'a', 0n), call('likelihood', null, 1n)]);
  });
});

describe('printf', () => {
  const formats = ['%d', '%i', '%5d', '%-5d|', '%05d', '%+d', '% d', '%.3d', '%10.4d|', '%x', '%X', '%#x', '%o', '%#o', '%u', '%c', '%5c|', '%-5c|', '%s', '%10s|', '%-10s|', '%.2s', '%10.3s|', '%q', '%Q', '%w', '%z',
    '%f', '%.2f', '%.0f', '%10.3f|', '%-10.3f|', '%010.3f', '%+.1f', '%e', '%.3e', '%E', '%g', '%G', '%.3g', '%#g', '%.10g', '%#.0f', '%%', '%5%', '%lld', '%ld', '%5.1f%%', 'plain', 'a%sb%dc', '', '%', 'x%', '%y', '%s %s', '%d %d %d'];
  const args: Value[] = [null, 0n, 1n, -1n, 42n, -42n, 255n, MAX, MIN, 0.0, 1.5, -1.5, 2.675, 0.1, 1e10, 1e-5, 123456789.0, 1e100, 9.995, 0.5, 2.5, 'abc', '12', '3.7', 'héllo', "it's", 'a"b', '', X('4142')];
  test('formats against arguments', () => {
    const cases: Call[] = [];
    for (const f of formats) for (const a of args) cases.push(call('printf', f, a));
    for (const a of [3n, -4n, 0n]) for (const b of [1.23456, 'abcdef', 7n]) cases.push(call('printf', '%*d|%-*d|%.*f|%.*s', a, b, a, b, a, b, a, 'abcdef'));
    cases.push(call('printf'), call('printf', null), call('printf', 'x', 1n), call('printf', 5n), call('format', '%d-%s', 1n, 'a'));
    compareAll(cases);
  });
  test('Inf and zero', () => {
    compareAll([call('printf', '%f', Infinity), call('printf', '%5.1f|', -Infinity), call('printf', '%e', 0.0), call('printf', '%g', 0.0), call('printf', '%.0e', 15.0), call('printf', '%.2e', 9.995), call('printf', '%.15f', 2.675), call('printf', '%.20f', 0.1), call('printf', '%.1f', 0.25), call('printf', '%.1f', 0.35)]);
  });
});

describe('LIKE and GLOB', () => {
  test('patterns', () => {
    const pats = ['', '%', '_', 'a%', '%c', 'a_c', '%b%', 'a%c', 'A%', '%%', '_%_', 'ab', '%a%b%c%', 'é%', '_é', '[a-c]*', 'a[bc]c', 'a[^b]c', 'a[]]c', '[a-]', '*', '?', '*b*', 'a?c', 'a*c', '[é-ü]', '[', 'a[', '[^', '[a-c-e]', '[c-a]', '[!a]', 'a\\*'];
    const texts = ['', 'a', 'abc', 'ABC', 'aXc', 'a]c', 'é', 'ü', 'éa', '-', 'a*c', 'abcabc', 'a😀c', '___'];
    const cases: Call[] = [];
    for (const p of pats) for (const t of texts) { cases.push(call('glob', p, t), call('like', p, t)); }
    compareAll(cases);
  });
  test('escape character', () => {
    const cases: Call[] = [];
    for (const p of ['a\\%', 'a\\_', '\\\\', 'a\\', '\\a%', '%\\%', 'x%x%']) for (const t of ['a%', 'ab', 'a_', '\\', 'a', 'xax', 'x%x']) for (const e of ['\\', '', 'x', '%', null]) cases.push(call('like', p, t, e));
    compareAll(cases);
  });
  test('direct calls', () => {
    expect(like('a%', 'ABC', null, host)).toBe(true);
    expect(like('a_c', 'abc', null, host)).toBe(true);
    expect(like('a\\%', 'a%', '\\', host)).toBe(true);
    expect(glob('[a-c]*', 'bx', host)).toBe(true);
    expect(glob('A*', 'abc', host)).toBe(false);
    expect(() => like('a', 'a', 'ab', host)).toThrow('ESCAPE expression must be a single character');
  });
});

describe('dates', () => {
  const times: Arg[] = ['2023-06-15', '2023-06-15 12:34:56', '2023-06-15T12:34:56.789', '2023-06-15 12:34', '2023-06-15 12:34:56Z', '2023-06-15 12:34:56+02:00', '2023-06-15 12:34:56 -05:30', '12:34:56', '12:34', '12:34:56.5', '2023-02-30', '2024-02-29', '2023-02-29 24:00', '0000-01-01', '0001-01-01 00:00:00', '9999-12-31 23:59:59.999', '2023-13-01', '2023-06-32', '2023-06-15 25:00', '2023-6-15', 'garbage', '', ' 2023-06-15 ', '2023-06-15 12:34:56.', '2460000.5', '2460000', '0', '-1', '1e3', '5373484.5', '5373484', null, 2460000.5, 0n, 2460000n, -1n, 1686830096n, 1686830096.5, 253402300799n, 1e10, 1234567890123n, 1.5, 'now2', '2023-06-15 12:34:56.789012', '2023-06-15 1:2:3', '2023-06-15x', '2023-06-15 12:34:56 +14:00', '2023-06-15 12:34:56+15:00', '2023-06-15 12:34:56+02', '2023-12-31', '2023-01-01', '2021-01-03', '2020-12-31', '2026-01-01', '2024-12-30'];
  const mods = ['+1 day', '-1 day', '+1.5 days', '+36 hours', '+90 minutes', '+30 seconds', '+1 month', '-1 month', '+13 months', '-25 months', '+1 year', '-1 year', '+0.5 months', '+1.5 years', 'start of month', 'start of year', 'start of day', 'start of week', 'weekday 0', 'weekday 3', 'weekday 6', 'weekday 7', 'weekday 1.5', 'weekday -1', 'unixepoch', 'julianday', 'auto', 'localtime', 'utc', 'subsec', 'subsecond', 'SUBSEC', '+01:30', '-01:30:15.5', '+25:00', '+0001-02-03', '-0001-02-03 04:05:06', '+0000-01-01', '+0000-12-01', '1 day', '2 days', '+1 days', '+1 DAY', '+1 fortnight', '+ 1 day', '+1  day', 'bad', '', '+100000 years', '+1e3 days', '+99999999999 seconds', '+1 sec', '+1 Days ', '-0001-00-00', '+0010-01-01 12:00', '+0010-01-01 12:00:30.25', '+1 hour', '+1 minute', '+1 second', '+1 month', '+1 months'];
  test('single time values', () => {
    for (const f of ['date', 'time', 'datetime', 'julianday', 'unixepoch']) compareAll(times.map(t => call(f, t)), true);
  });
  test('each modifier', () => {
    const base = ['2023-06-15 12:34:56.789', '2024-01-31', '2023-03-01 23:59:59', 1686830096n, '2023-12-31 23:59:59.999'];
    for (const f of ['date', 'datetime', 'julianday', 'unixepoch']) for (const b of base) compareAll(mods.map(m => call(f, b, m)), true);
    compareAll(['unixepoch', 'auto', 'julianday'].flatMap(m => times.map(t => call('datetime', t, m))));
    compareAll(mods.map(m => call('datetime', 1686830096n, m)));
    compareAll(mods.map(m => call('datetime', 2460111.25, m)), true);
    compareAll(mods.map(m => call('datetime', null, m)));
  });
  test('modifier pairs', () => {
    const ms = ['+1 month', 'start of month', '-1 day', 'weekday 0', 'start of year', '+1.5 hours', 'unixepoch', '+01:30', 'start of day'];
    const cases: Call[] = [];
    for (const a of ms) for (const b of ms) { cases.push(call('datetime', '2023-01-31 10:20:30', a, b), call('datetime', 1686830096n, a, b), call('datetime', '2024-02-29', a, b, 'start of day')); }
    cases.push(call('datetime', '2023-01-31', '+1 month', '+1 month', '+1 month', 'start of month', '-1 day'));
    compareAll(cases);
  });
  test('subsec output', () => {
    compareAll([call('time', '12:34:56.789', 'subsec'), call('datetime', '2023-06-15 12:34:56.789', 'subsec'), call('unixepoch', '2023-06-15 12:34:56.789', 'subsec'), call('time', '12:34:56.789'), call('datetime', '2023-06-15 12:34:56.7899', 'subsecond')]);
  });
  test('strftime', () => {
    const fmts = ['%Y-%m-%d %H:%M:%S', '%d', '%e', '%f', '%F', '%H', '%I', '%j', '%J', '%k', '%l', '%m', '%M', '%p', '%P', '%R', '%s', '%S', '%T', '%u', '%w', '%W', '%U', '%V', '%G', '%g', '%y', '%Y', '%a', '%A', '%b', '%B', '%h', '%%', 'plain', '', '%Q', '%', 'a%', '%Y%%%m', '%c', '%x', '%X', '%D', '%n', '%t', '%Z', '%z', '%C', '%E'];
    const ts = ['2023-06-15 12:34:56.789', '2023-01-01', '2021-01-03', '2020-12-31', '2024-12-30', '2026-01-01', '2016-01-03', '2024-02-29 00:00:00', '2023-12-31 23:59:59', '0001-01-01', '9999-12-31', '2023-06-15 00:30:00', '2023-06-15 13:00:00'];
    compareAll(fmts.flatMap(f => ts.map(t => call('strftime', f, t))), true);
    compareAll([call('strftime', null, '2023-01-01'), call('strftime', '%Y', null), call('strftime', '%Y', '2023-01-01', '+1 year'), call('strftime', '%Y', 'bad'), call('strftime', 5n, 1686830096n, 'unixepoch'), call('strftime', '%s', 1686830096n, 'unixepoch')]);
    for (let y = 2018; y <= 2027; y++) for (const d of ['01-01', '01-02', '01-03', '01-04', '12-28', '12-29', '12-30', '12-31', '06-15']) compareAll([call('strftime', '%G-%V-%u %W %U %j', `${y}-${d}`)]);
  });
  test('now', () => {
    const f = (n: string, ...a: Value[]) => SCALARS.get(n)!.call(a, host, []);
    expect(f('datetime')).toBe('2023-06-15 12:34:56');
    expect(f('datetime', 'now')).toBe('2023-06-15 12:34:56');
    expect(f('date', 'now', 'start of month', '+1 month', '-1 day')).toBe('2023-06-30');
    expect(f('time')).toBe('12:34:56');
    expect(f('unixepoch')).toBe(1686832496n);
    expect(f('strftime', '%f', 'now')).toBe('56.789');
    expect(f('julianday', 'now')).toBeCloseTo(2460111.0242, 3);
    expect(f('datetime', 'NOW', 'weekday 0')).toBe('2023-06-18 12:34:56');
  });
});

describe('JSON', () => {
  const docs: Value[] = ['null', 'true', 'false', '0', '-0', '1', '-12', '1.5', '1e3', '1E-2', '12345678901234567890', '9223372036854775807', '"x"', '"a\\nb"', '"\\u00e9\\ud83d\\ude00"', '""', '[]', '{}', '[1,2,3]', '[ 1 , 2 ,\n3 ]', '{"a":1}', '{"a":1,"b":[1,2,{"c":null}],"d":"x"}', '{"b":1,"a":2}', '{"a":1,"a":2}', '{"":1}', '{"1":"x","__proto__":2}', '{"a b":1,"c.d":2,"e\\"f":3}', '[[1,[2,[3]]],{"a":{"b":{"c":4}}}]', '[1.0,1.50,-0.0,1e+2]', '[true,false,null]', '{"a":[]}', '{"a":{}}', ' [1] ', '[1', '{"a"}', '{"a":}', '{,}', 'nul', '01', '"\\x"', '[1] x', '', '  ', 'x', 1n, 1.5, null, 1234567890123n];
  const paths: Value[] = ['$', '$.a', '$.b', '$.b[1]', '$.b[2].c', '$.b[#-1]', '$.b[#-2]', '$[0]', '$[1]', '$[2]', '$[5]', '$[#-1]', '$[#]', '$[0][1]', '$[1].a.b.c', '$.a.b', '$."a b"', '$."c.d"', '$.d', '$.""', '$.1', '$[00]', 'a', '$.', '$[', '$[x]', '$[-1]', '$.a[', '$..a', '$.a.', '', null, 1n];
  test('minify, validity, quote', () => {
    for (const f of ['json', 'json_valid', 'json_pretty', 'json_array_length', 'json_type', 'json_quote']) compareAll(cross(f, docs));
  });
  test('extract, type and length at paths', () => {
    const d = docs.filter(v => typeof v === 'string' && v.length > 0 && v.trim().length > 0);
    for (const f of ['json_extract', 'json_type', 'json_array_length']) compareAll(cross(f, d, paths));
    compareAll(cross('json_extract', d.slice(0, 22), ['$.a', '$[0]', '$'], ['$.b', '$[1]', '$.a.b', 'x']));
    compareAll(cross('json_extract', d.slice(18, 28), ['$.a', '$[0]'], ['$.b', '$[1]'], ['$.d', '$']));
  });
  test('arrow operators', () => {
    const d = docs.filter(v => typeof v === 'string' && v.length > 1);
    const ps: Value[] = ['$.a', '$.b[1]', 'a', 'b', '$', '$[0]', 0n, 1n, 2n, -1n, 'c.d', '$.b[#-1]', '', null, '$.x', '$.[', '$[1.5]'];
    const lits = (d: Value, p: Value) => `${lit(d)}, ${lit(p)}`;
    const bad: string[] = [];
    for (const doc of d) for (const p of ps) for (const asJson of [true, false]) {
      let m: Value | Error;
      try { m = arrow(doc, p, asJson); } catch (e) { m = e as Error; }
      const t = theirs(`(${lit(doc)} ${asJson ? '->' : '->>'} ${lit(p)})`);
      if (!same(m, t, false)) bad.push(`${lits(doc, p)} ${asJson}: mine ${show(m)} sqlite ${show(t)}`);
    }
    expect(bad.slice(0, 10).join('\n')).toBe('');
  });
  test('json_array and json_object', () => {
    const vs: Arg[] = [null, 1n, -5n, MAX, 1.5, 1e20, 'x', 'q"uote\\', 'é', "line\nbreak\ttab\u0001", '', call('json', '[1, 2]'), call('json', '{"a" : 1}'), call('json_array', 1n), call('json_object', 'k', 'v'), call('json_quote', 'x'), '[1,2]', X('41')];
    compareAll(cross('json_array', vs));
    compareAll(cross('json_array', vs, vs));
    compareAll([call('json_array'), call('json_array', 1n, 'a', null, 2.5)]);
    compareAll(cross('json_object', ['a', 'b c', '', 'é', 'q"', null, 1n], vs));
    compareAll([call('json_object'), call('json_object', 'a'), call('json_object', 'a', 1n, 'b', call('json', '[1]'), 'a', 2n)]);
  });
  test('set, insert, replace, remove', () => {
    const ds: Value[] = ['{"a":1,"b":[1,2,3]}', '[1,2,3]', '{}', '[]', '5', '{"a":{"b":1}}', 'null', '{"a":1', null];
    const ps: Value[] = ['$', '$.a', '$.c', '$.a.b', '$.a.x', '$.b[0]', '$.b[3]', '$.b[#]', '$.b[#-1]', '$.b[9]', '$[0]', '$[1]', '$[3]', '$[#]', '$[#-1]', '$.c.d', '$[0].x', '$.b[1].x', 'bad', '$.', null];
    const vals: Arg[] = [5n, 'text', null, 1.5, call('json', '{"x":[1]}'), call('json', '[]'), '{"x":1}'];
    for (const f of ['json_set', 'json_insert', 'json_replace']) { compareAll(cross(f, ds, ps, vals)); }
    compareAll([call('json_set', '{}', '$.a', 1n, '$.b', 2n, '$.a', 3n), call('json_insert', '[1]', '$[#]', 2n, '$[#]', 3n), call('json_set', '{}'), call('json_set', '{}', '$.a'), call('json_replace', '{"a":1}', '$.a', 2n, '$.b', 3n), call('json_set', '{"a":1}', '$.a', 'x', '$.a.b', 1n)]);
    compareAll(cross('json_remove', ds, ps));
    compareAll([call('json_remove', '[1,2,3]', '$[0]', '$[0]'), call('json_remove', '[1,2,3]', '$[#-1]'), call('json_remove', '{"a":1,"b":2}', '$.a', '$.b'), call('json_remove', '{"a":1}'), call('json_remove', '[1,2,3]', '$[1]', null)]);
  });
  test('json_patch', () => {
    const ts: Value[] = ['{"a":1,"b":2}', '{}', '[1]', '5', 'null', '{"a":{"b":1,"c":2}}', null, '{"a":1', '{"a":[1,2]}'];
    const ps: Value[] = ['{"a":null}', '{"b":3}', '{"a":{"b":null,"d":4}}', '[2]', '5', 'null', '{}', '{"x":{"y":null}}', '{"a":[3]}', '{"a":{"z":{"q":null}}}', null, 'x'];
    compareAll(cross('json_patch', ts, ps));
  });
  test('json_pretty with an indent', () => {
    compareAll([call('json_pretty', '[1,{"a":[],"b":{}},[2]]'), call('json_pretty', '{"a":{"b":[1,2]}}', '  '), call('json_pretty', '[1]', ''), call('json_pretty', '[1]', null)]);
  });
  test('nested JSON values are not quoted twice', () => {
    compareAll([call('json_array', call('json', '[1]'), '[1]'), call('json_object', 'a', call('json_array', 1n, call('json_object', 'b', null))), call('json_set', '{}', '$.a', call('json', '[1,2]')), call('json_set', '{}', '$.a', '[1,2]'), call('json_insert', '[]', '$[0]', call('json_quote', 'q'))]);
  });
  test('big integers and odd keys are exact', () => {
    const f = (n: string, ...a: Value[]) => SCALARS.get(n)!.call(a, host, []);
    expect(f('json', '[123456789012345678901234567890, 9007199254740993]')).toBe('[123456789012345678901234567890,9007199254740993]');
    expect(f('json_extract', '[9007199254740993]', '$[0]')).toBe(9007199254740993n);
    expect(f('json_extract', '[123456789012345678901234567890]', '$[0]')).toBe(1.2345678901234568e29);
    expect(f('json', '{"__proto__":1,"1":2,"constructor":3,"__proto__":4}')).toBe('{"__proto__":1,"1":2,"constructor":3,"__proto__":4}');
    expect(f('json_extract', '{"__proto__":{"x":1}}', '$.__proto__.x')).toBe(1n);
    expect(f('json_set', '{}', '$.__proto__', 1n, '$.toString', 2n)).toBe('{"__proto__":1,"toString":2}');
    expect(({} as Record<string, unknown>).x).toBeUndefined();
  });
  test('errors carry SQLite messages', () => {
    const f = (n: string, ...a: Value[]) => SCALARS.get(n)!.call(a, host, []);
    expect(() => f('json', '[1,')).toThrow('malformed JSON');
    expect(() => f('json_extract', '[1]', 'x')).toThrow("bad JSON path: 'x'");
    expect(() => f('json_object', 'a')).toThrow('requires an even number');
    expect(() => f('json_object', 1n, 2n)).toThrow('labels must be TEXT');
    expect(() => f('json_array', X('00'))).toThrow('BLOB');
  });
  test('json_each and json_tree', () => {
    const ds = ['[1,"a",null,true,1.5,[2],{"k":3}]', '{"a":1,"b":[1,2],"c":{"d":null},"e f":"x"}', '5', '"s"', 'null', '[]', '{}', '[[]]'];
    const ps: (string | undefined)[] = [undefined, '$', '$.b', '$[5]', '$[6]', '$.c.d', '$.x', '$.c', '$.b[1]'];
    const bad: string[] = [];
    for (const tree of [false, true]) for (const d of ds) for (const p of ps) {
      const fn = tree ? 'json_tree' : 'json_each';
      let t: Value[][] | Error;
      try {
        const s = db.prepare(`select key, value, type, atom, id is null, parent is null, fullkey, path, typeof(key), typeof(value), typeof(atom) from ${fn}(${lit(d)}${p === undefined ? '' : ', ' + lit(p)})`);
        s.setReadBigInts(true);
        t = s.all().map(r => Object.values(r as object) as Value[]);
      } catch (e) { t = e as Error; }
      let m: Value[][] | Error;
      try { m = jsonRows(d, p, tree, host).map(r => [r[0], r[1], r[2], r[3], r[4] === null ? 1n : 0n, r[5] === null ? 1n : 0n, r[6], r[7], r[0] === null ? 'null' : typeof r[0] === 'bigint' ? 'integer' : 'text', 'x', 'x']); } catch (e) { m = e as Error; }
      if (t instanceof Error || m instanceof Error) { if (!(t instanceof Error && m instanceof Error)) bad.push(`${fn} ${d} ${p}: error mismatch ${t instanceof Error ? t.message : 'rows'} / ${m instanceof Error ? m.message : 'rows'}`); continue; }
      const strip = (r: Value[]) => r.slice(0, 8).map(show).join(' | ');
      const a = m.map(r => strip(r)).join('\n'), b = t.map(r => strip(r)).join('\n');
      if (a !== b) bad.push(`${fn} ${d} ${p}\n mine:\n${a}\n sqlite:\n${b}`);
    }
    expect(bad.slice(0, 6).join('\n\n')).toBe('');
  });
});

describe('aggregates against SQLite', () => {
  function oracle(name: string, rows: Value[][], distinctArgs = ''): Value | Error {
    try {
      const n = Math.max(1, rows[0]?.length ?? distinctArgs.split(',').length);
      const values = rows.length ? 'values ' + rows.map(r => `(${r.map(lit).join(',')})`).join(',') : `select ${Array(n).fill('NULL').join(',')} where 0`;
      const cols = Array.from({ length: n }, (_, i) => 'c' + i);
      const s = db.prepare(`with t(${cols.join(',')}) as (${values}) select typeof(${name}(${distinctArgs})), ${name}(${distinctArgs}) from t`);
      s.setReadBigInts(true);
      const r = Object.values(s.get() as object) as [string, Value];
      return r[0] === 'real' && typeof r[1] === 'bigint' ? Number(r[1]) : r[1];
    } catch (e) { return e as Error; }
  }
  function run(name: string, rows: Value[][], star = false): Value | Error {
    try {
      const a = AGGREGATES.get(name)!.start(host);
      for (const r of rows) a.step(star ? [] : r, r.map(() => false));
      return a.result();
    } catch (e) { return e as Error; }
  }
  const sets: Value[][] = [[], [null], [1n], [1n, 2n, 3n], [1n, null, 3n], [1.5, 2n], [0.1, 0.2, 0.3], ['1', '2'], ['1.5', 2n], ['abc', 1n], ['abc'], ['12abc', 5n], [X('31'), 1n], [MAX, 1n], [MAX, -1n], [MIN, -1n], [MAX, 0.5], [0.5, MAX, 1n], [MIN, MIN], [1e308, 1e308], [-1e308, 1e308], [1n, 2n, 'b', 'a'], ['b', 'a', 'c'], [X('02'), X('01'), 'z'], [2n, 1.5, 'x', null], [1e100, 1n, -1e100], ['', 'a'], [3n, 3.0, 3n], [0.1, 0.1, 0.1, 0.1, 0.1, 0.1, 0.1, 0.1, 0.1, 0.1]];
  test('count, sum, total, avg, min, max', () => {
    const bad: string[] = [];
    for (const name of ['count', 'sum', 'total', 'avg', 'min', 'max']) for (const s of sets) {
      const rows = s.map(v => [v]), m = run(name, rows), t = oracle(name, rows, 'c0');
      if (!same(m, t, name === 'avg' || name === 'sum' || name === 'total')) bad.push(`${name}(${s.map(lit).join(',')}): mine ${show(m)} sqlite ${show(t)}`);
    }
    for (const n of [0, 1, 4]) { const rows = Array.from({ length: n }, () => [null as Value]); if (!same(run('count', rows, true), oracle('count', n ? rows : [], '*'), false)) bad.push(`count(*) over ${n}`); }
    expect(bad.slice(0, 10).join('\n')).toBe('');
  });
  test('group_concat and string_agg', () => {
    const bad: string[] = [];
    const rowsets: Value[][][] = [[], [['a']], [['a'], ['b'], ['c']], [['a'], [null], ['c']], [[1n], [2.5], ['x']], [['a', '-'], ['b', '-'], ['c', '-']], [['a', '-'], ['b', '+'], ['c', null]], [['a', null], ['b', ','], ['c', '']], [[null], [null]], [[X('4142')], ['c']], [['é', '😀'], ['b', '😀']]];
    for (const rows of rowsets) {
      for (const name of rows[0]?.length === 2 ? ['group_concat', 'string_agg'] : ['group_concat']) {
        const m = run(name, rows), t = oracle(name, rows, rows[0]?.length === 2 ? 'c0, c1' : 'c0');
        if (!same(m, t, false)) bad.push(`${name} ${JSON.stringify(rows, (_k, v) => typeof v === 'bigint' ? Number(v) : v)}: mine ${show(m)} sqlite ${show(t)}`);
      }
    }
    expect(bad.slice(0, 10).join('\n')).toBe('');
  });
  test('json_group_array and json_group_object', () => {
    const bad: string[] = [];
    const arrays: Value[][] = [[], [1n], [1n, 'a', null], [1.5, 'q"x'], ['[1]', '{"a":1}']];
    for (const s of arrays) { const rows = s.map(v => [v]), m = run('json_group_array', rows), t = oracle('json_group_array', rows, 'c0'); if (!same(m, t, false)) bad.push(`array ${s.map(lit)}: ${show(m)} / ${show(t)}`); }
    const objs: Value[][][] = [[], [['a', 1n]], [['a', 1n], ['b', null], ['a', 'x']], [['k', 1.5], ['l', 'q"x']]];
    for (const rows of objs) { const m = run('json_group_object', rows), t = oracle('json_group_object', rows, 'c0, c1'); if (!same(m, t, false)) bad.push(`object ${JSON.stringify(rows, (_k, v) => typeof v === 'bigint' ? Number(v) : v)}: ${show(m)} / ${show(t)}`); }
    expect(bad.slice(0, 10).join('\n')).toBe('');
    const a = AGGREGATES.get('json_group_array')!.start(host);
    a.step(['[1]'], [true]); a.step(['[1]'], [false]);
    expect(a.result()).toBe('[[1],"[1]"]');
  });
  test('sum overflow is an error, not a wrap', () => {
    const a = AGGREGATES.get('sum')!.start(host);
    a.step([MAX], [false]); a.step([1n], [false]);
    expect(() => a.result()).toThrow('integer overflow');
    expect(run('total', [[MAX], [1n]])).toBe(9223372036854775808);
  });
});

test('the tables above compared thousands of cases', () => { expect(compared).toBeGreaterThan(15000); });

describe('limits and hostile input', () => {
  const small = mkHost({ maxLength: 100 });
  const f = (n: string, h: FunctionHost, ...a: Value[]) => SCALARS.get(n)!.call(a, h, a.map(() => false));
  const tooBig = (fn: () => unknown) => { try { fn(); } catch (e) { expect(e).toBeInstanceOf(SqlError); expect((e as SqlError).message).toBe('string or blob too big'); expect((e as SqlError).code).toBe(18); return; } throw new Error('no error'); };

  test('results over maxLength are refused', () => {
    tooBig(() => f('zeroblob', small, 101n));
    tooBig(() => f('zeroblob', small, MAX));
    tooBig(() => f('randomblob', small, 1000n));
    tooBig(() => f('hex', small, X('00'.repeat(51))));
    tooBig(() => f('replace', small, 'a'.repeat(50), 'a', 'bbb'));
    tooBig(() => f('printf', small, '%1000s', 'x'));
    tooBig(() => f('printf', small, '%.1000f', 1.5));
    tooBig(() => f('printf', small, '%*d', 2000000000n, 1n));
    tooBig(() => f('printf', small, '%.*s', 2000000000n, 'x'.repeat(10)));
    tooBig(() => f('concat', small, 'a'.repeat(60), 'b'.repeat(60)));
    tooBig(() => f('concat_ws', small, ',', 'a'.repeat(60), 'b'.repeat(60)));
    tooBig(() => f('json_array', small, 'a'.repeat(60), 'b'.repeat(60)));
    tooBig(() => f('json_quote', small, 'a'.repeat(101)));
    tooBig(() => f('json_object', small, 'k', 'a'.repeat(60), 'l', 'b'.repeat(60)));
    tooBig(() => f('json_set', small, '[]', '$[0]', 'x'.repeat(200)));
    tooBig(() => f('strftime', small, '%Y'.repeat(30), '2023-01-01'));
    const g = AGGREGATES.get('group_concat')!.start(small);
    g.step(['a'.repeat(60)], [false]);
    tooBig(() => g.step(['b'.repeat(60)], [false]));
    const ja = AGGREGATES.get('json_group_array')!.start(small);
    ja.step(['a'.repeat(60)], [false]);
    tooBig(() => ja.step(['b'.repeat(60)], [false]));
    expect(f('char', mkHost(), 65n, 66n)).toBe('AB');
    expect(f('zeroblob', small, 100n)).toHaveLength(100);
    expect(f('printf', small, '%5s', 'x')).toBe('    x');
  });

  test('LIKE and GLOB patterns over 50000 bytes are refused', () => {
    expect(() => like('a'.repeat(50001), 'a', null, host)).toThrow('LIKE or GLOB pattern too complex');
    expect(() => glob('é'.repeat(25001), 'a', host)).toThrow('LIKE or GLOB pattern too complex');
    expect(like('%'.repeat(50000), 'abc', null, host)).toBe(true);
    expect(glob('a'.repeat(50000), 'a', host)).toBe(false);
  });

  test('patterns that make a backtracking matcher explode finish fast', () => {
    const t0 = Date.now();
    const text = 'a'.repeat(5000);
    expect(like('%a'.repeat(300) + 'b', text, null, host)).toBe(false);
    expect(like('%' + 'a'.repeat(1000) + 'b', 'a'.repeat(20000), null, host)).toBe(false);
    expect(glob('*a'.repeat(300) + 'b', text, host)).toBe(false);
    expect(glob('*a*a*a*a*a*a*a*a*a*a*a*a*b', 'a'.repeat(2000), host)).toBe(false);
    expect(like('%_%_%_%_%_%_%_%_%_%_%z', 'a'.repeat(3000), null, host)).toBe(false);
    expect(glob('[a-c]*'.repeat(100) + 'z', 'abc'.repeat(1000), host)).toBe(false);
    expect(Date.now() - t0).toBeLessThan(3000);
  });

  test('long matches report their steps so the host can stop them', () => {
    let steps = 0;
    const counting = mkHost({ tick: n => { steps += n; if (steps > 100_000) throw new SqlError('interrupted', 9); } });
    expect(() => like('%' + 'a'.repeat(1000) + 'b', 'a'.repeat(20000), null, counting)).toThrow('interrupted');
  });

  test('deep JSON: 1000 levels are fine, more is malformed, nothing overflows the stack', () => {
    const nest = (n: number) => '['.repeat(n) + ']'.repeat(n);
    expect(f('json_valid', host, nest(1000))).toBe(1n);
    expect(f('json_valid', host, nest(1001))).toBe(0n);
    expect(f('json_valid', host, nest(500_000))).toBe(0n);
    expect(f('json', host, nest(1000))).toBe(nest(1000));
    expect(() => f('json', host, nest(200_000))).toThrow('malformed JSON');
    expect(() => f('json_extract', host, '{"a":'.repeat(100_000), '$.a')).toThrow('malformed JSON');
    expect(f('json_pretty', mkHost({ maxLength: 1e8 }), nest(1000)).length).toBeGreaterThan(1_000_000);
    expect(jsonRows(nest(1000), undefined, true, mkHost({ maxLength: 10_000_000 })).length).toBe(1000);
    expect(f('json_patch', host, nest(900), nest(900))).toBe(nest(900));
    const obj = (n: number) => '{"a":'.repeat(n) + '1' + '}'.repeat(n);
    expect(f('json_patch', host, obj(999), obj(999))).toBe(obj(999).replace(/1/, '1'));
  });

  test('big JSON and many steps finish fast', () => {
    const t0 = Date.now();
    const big = '[' + Array.from({ length: 200_000 }, (_, i) => i).join(',') + ']';
    expect(f('json_array_length', host, big)).toBe(200_000n);
    expect(f('json_extract', host, big, '$[199999]')).toBe(199999n);
    expect(jsonRows(big, undefined, false, host).length).toBe(200_000);
    const wide = '{' + Array.from({ length: 20_000 }, (_, i) => `"k${i}":${i}`).join(',') + '}';
    expect(f('json_extract', host, wide, '$.k19999')).toBe(19999n);
    expect(f('length', host, f('json_remove', host, wide, '$.k0', '$.k1', '$.k2') as string)).toBeGreaterThan(100000n);
    expect(f('length', host, f('replace', host, 'a'.repeat(500_000), 'a', 'bb'))).toBe(1_000_000n);
    expect(Date.now() - t0).toBeLessThan(5000);
  });

  test('hostile arguments do not crash', () => {
    for (const [name, fn] of SCALARS) {
      for (const a of [MAX, MIN, -1n, 0n, 1e300, -1e300, NaN, Infinity, '%'.repeat(10), '\\', '[', '{"a":', X('ff'), 'ß', '\ud800', '$[']) {
        for (let n = fn.min; n <= Math.min(fn.max, fn.min + 1); n++) {
          try { fn.call(Array(n).fill(a), host, Array(n).fill(false)); } catch (e) { expect(e).toBeInstanceOf(SqlError); }
        }
      }
    }
  });

  test('registry shape', () => {
    for (const n of ['abs', 'char', 'coalesce', 'concat', 'concat_ws', 'format', 'glob', 'hex', 'ifnull', 'iif', 'instr', 'length', 'like', 'lower', 'ltrim', 'max', 'min', 'nullif', 'octet_length', 'printf', 'quote', 'random', 'randomblob', 'replace', 'round', 'rtrim', 'sign', 'substr', 'substring', 'trim', 'typeof', 'unhex', 'unicode', 'upper', 'zeroblob', 'likely', 'unlikely', 'likelihood', 'date', 'time', 'datetime', 'julianday', 'unixepoch', 'strftime', 'json', 'json_valid', 'json_extract', 'json_array', 'json_object', 'json_array_length', 'json_type', 'json_quote', 'json_set', 'json_insert', 'json_replace', 'json_remove', 'json_patch', 'json_pretty', 'pi', 'log', 'mod', 'pow', 'tanh']) expect(SCALARS.has(n), n).toBe(true);
    for (const n of ['count', 'sum', 'total', 'avg', 'min', 'max', 'group_concat', 'string_agg', 'json_group_array', 'json_group_object']) expect(AGGREGATES.has(n), n).toBe(true);
    expect(SCALARS.get('json_array')!.json).toBe(true);
    expect(SCALARS.get('abs')!.json).toBeFalsy();
  });
});
