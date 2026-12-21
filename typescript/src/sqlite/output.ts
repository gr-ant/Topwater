import { tooLarge, type Writer } from '../command.js';
import type { Shell } from '../shell.js';
import { quoteIdentifier } from './database.js';
import { isKeyword } from './parse.js';
import { fromUtf8, toText, type Value } from './values.js';

type Real = (r: number) => string;

/** As list mode prints it: text, a number's text, a blob's bytes up to the first NUL. */
function plain(v: Value, nullValue: string): string {
  if (v === null) return nullValue;
  if (!(v instanceof Uint8Array)) return toText(v);
  const end = v.indexOf(0);
  return fromUtf8(end < 0 ? v : v.subarray(0, end));
}

/** An identifier, quoted only when it needs it, as .dump writes table names. */
export const maybeQuote = (name: string) => /^[A-Za-z_][A-Za-z0-9_]*$/.test(name) && !isKeyword(name) ? name : quoteIdentifier(name);
const quoteString = (s: string) => `'${s.replaceAll("'", "''")}'`;

/** A value as an SQL literal: quote mode, and .dump, which spells line breaks with char(). */
export function literal(v: Value, real: Real, dump: boolean): string {
  if (v === null) return 'NULL';
  if (typeof v === 'number') return real(v);
  if (v instanceof Uint8Array) return `X'${Array.from(v, b => b.toString(16).padStart(2, '0')).join('')}'`;
  return typeof v === 'bigint' ? String(v) : dump ? dumpString(v) : quoteString(v);
}

// shortcut: text that already holds a backslash-n reads back with a newline there; the real shell picks another marker then.
function dumpString(s: string): string {
  let text = quoteString(s.replaceAll('\r', '\\r').replaceAll('\n', '\\n'));
  if (s.includes('\r')) text = `replace(${text},'\\r',char(13))`;
  return s.includes('\n') ? `replace(${text},'\\n',char(10))` : text;
}

const JSON_ESCAPES: Record<string, string> = { '"': '\\"', '\\': '\\\\', '\b': '\\b', '\f': '\\f', '\n': '\\n', '\r': '\\r', '\t': '\\t' };
const json = (s: string) => `"${s.replace(/["\\\x00-\x1f]/g, c => JSON_ESCAPES[c] ?? '\\u' + c.charCodeAt(0).toString(16).padStart(4, '0'))}"`;
const csv = (s: string, separator: string) => s === '' || /[\x00-\x20"'\x7f-\uffff]/.test(s) || (separator !== '' && s.includes(separator)) ? quoteIdentifier(s) : s;

const width = (s: string) => { let n = 0; for (const _ of s) n++; return n; };
const pad = (s: string, w: number) => s + ' '.repeat(Math.max(0, w - width(s)));
const center = (s: string, w: number) => { const gap = Math.max(0, w - width(s)), left = Math.floor(gap / 2); return ' '.repeat(left) + s + ' '.repeat(gap - left); };
const widest = (all: Iterable<string>, least = 0) => { let w = least; for (const s of all) w = Math.max(w, width(s)); return w; };

const ESCAPES: Record<string, string> = { n: '\n', t: '\t', r: '\r', 0: '\0' };
/** Turns the backslash escapes of a dot-command's argument into characters. */
export const unescape = (s: string) => s.replace(/\\([^])/g, (_, c: string) => ESCAPES[c] ?? c);

/** Lays names out in columns, 80 characters wide, as .tables and .indexes do. */
export function columns(w: Writer, names: readonly string[]): void {
  if (names.length === 0) return;
  const wide = widest(names), rows = Math.ceil(names.length / Math.max(1, Math.floor(80 / (wide + 2))));
  for (let r = 0; r < rows; r++) w.write(names.filter((_, j) => j % rows === r).map(n => pad(n, wide)).join('  ') + '\n');
}

const MODES = ['box', 'column', 'csv', 'json', 'line', 'list', 'markdown', 'quote', 'table', 'tabs'];
const SEPARATORS: Record<string, string> = { list: '|', csv: ',', tabs: '\t', quote: ',' };

/** How results are printed: what .mode, .headers, the separators and the options set. */
export class Output {
  mode = 'list';
  headers = false;
  headersSet = false;
  columnSeparator = '|';
  rowSeparator = '\n';
  nullValue = '';

  setHeaders(on: boolean): void { this.headers = on; this.headersSet = true; }

  /** `dot`: as `.mode` does it, which also resets the row separator (CSV rows end in CRLF there) and shows headers in column mode. */
  setMode(name: string, dot: boolean): boolean {
    const mode = name === 'lines' ? 'line' : name === 'columns' ? 'column' : name;
    if (!MODES.includes(mode)) return false;
    this.mode = mode;
    this.columnSeparator = SEPARATORS[mode] ?? this.columnSeparator;
    if (dot) {
      this.rowSeparator = mode === 'csv' ? '\r\n' : '\n';
      if (mode === 'column' && !this.headersSet) this.headers = true;
    }
    return true;
  }

  /** Prints the rows as they come. */
  run(names: string[], results: Iterable<Value[]>, w: Writer, real: Real, shell: Shell): void {
    const columnar = ['column', 'table', 'box', 'markdown'].includes(this.mode), rows: string[][] = [];
    let held = 0, count = 0;
    for (const cells of results) {
      if (columnar) { // these line up the whole result, so it is held until the end
        const row = cells.map(c => plain(c, this.nullValue));
        held += row.reduce((n, v) => n + v.length + 2, 0);
        if (held > shell.options.maxStringBytes) throw tooLarge('output', shell.options.maxStringBytes, 'use list or csv mode, or select fewer rows');
        rows.push(row);
      } else this.row(w, names, cells, count, real);
      count++;
    }
    if (rows.length > 0) this.columnar(w, names, rows);
    else if (this.mode === 'json' && count > 0) w.write(']\n');
  }

  private row(w: Writer, names: string[], cells: Value[], index: number, real: Real): void {
    if (this.mode === 'line') {
      const wide = widest(names, 5);
      w.write((index > 0 ? '\n' : '') + cells.map((c, i) => `${' '.repeat(wide - width(names[i]))}${names[i]} = ${plain(c, this.nullValue)}\n`).join(''));
    } else if (this.mode === 'json') {
      const value = (v: Value) => v === null ? 'null' : typeof v === 'number' ? real(v) : typeof v === 'bigint' ? String(v) : json(toText(v));
      w.write((index === 0 ? '[{' : ',\n{') + cells.map((c, i) => `${json(names[i])}:${value(c)}`).join(',') + '}');
    } else {
      const { mode, columnSeparator: sep } = this;
      const header = (n: string) => mode === 'csv' ? csv(n, sep) : mode === 'quote' ? quoteString(n) : n;
      const value = (v: Value) => mode === 'quote' ? literal(v, real, false) : mode !== 'csv' || v === null || typeof v === 'bigint' || typeof v === 'number' ? plain(v, this.nullValue) : csv(plain(v, ''), sep);
      w.write((index === 0 && this.headers ? names.map(header).join(sep) + this.rowSeparator : '') + cells.map(value).join(sep) + this.rowSeparator);
    }
  }

  private columnar(w: Writer, names: string[], rows: string[][]): void {
    const widths = names.map((h, i) => widest(rows.map(r => r[i]), width(h)));
    const rule = (left: string, fill: string, mid: string, right: string) => left + widths.map(x => fill.repeat(x + 2)).join(mid) + right + '\n';
    const cells = (all: string[], put: (s: string, w: number) => string, [left, mid, right]: string[]) => left + all.map((v, i) => put(v, widths[i])).join(mid) + right + '\n';
    if (this.mode === 'column') {
      const bare = ['', '  ', ''];
      if (this.headers) w.write(cells(names, pad, bare) + widths.map(x => '-'.repeat(x)).join('  ') + '\n');
      w.write(rows.map(r => cells(r, pad, bare)).join(''));
      return;
    }
    const box = this.mode === 'box', edges = box ? ['│ ', ' │ ', ' │'] : ['| ', ' | ', ' |'];
    const [top, middle, bottom] = box ? [rule('┌', '─', '┬', '┐'), rule('├', '─', '┼', '┤'), rule('└', '─', '┴', '┘')]
      : this.mode === 'table' ? Array(3).fill(rule('+', '-', '+', '+')) : ['', rule('|', '-', '|', '|'), ''];
    w.write(top + cells(names, center, edges) + middle + rows.map(r => cells(r, pad, edges)).join('') + bottom);
  }
}
