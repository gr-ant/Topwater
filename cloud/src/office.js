// `office create`: Word, Excel and PowerPoint files from Markdown, CSV or the office-open library's JSON. It only writes
// documents; reading one is the shell's own `to-markdown`, so nothing here opens a file somebody else made.
import { generateDocument } from '@office-open/docx';
import { generatePresentation } from '@office-open/pptx';
import { generateWorkbook } from '@office-open/xlsx';
import { converterLimits, toMarkdown } from '../../typescript/src/convert.js';
import { ShellError } from '../../typescript/src/index.js';

converterLimits.maxUncompressedBytes = 16 << 20; // a Worker has 128 MB of memory, not the 100 MB a document may take elsewhere

const MAX_SOURCE = 1 << 20, PREVIEW = 600; // characters
const MAX_SLIDES = 200; // each is several files in the zip, so a deck costs far more than its text
const USAGE = `usage: office create FILE.docx|FILE.xlsx|FILE.pptx SOURCE

Makes a Word, Excel or PowerPoint file. SOURCE is a file, or - to read what is piped in.
  Word        Markdown: # headings, - lists, | tables |, **bold**, *italic*, \`code\`
  PowerPoint  Markdown: each # or ## heading starts a slide; the lines under it go on the slide
  Excel       CSV: numbers become numbers, and a cell starting with = is a formula
  any         a .json file in the office-open format, for full control: https://www.office-open.com

  printf '# Q3 review\\n\\nSales are up **12%%**.\\n\\n- Nets\\n- Fuel\\n' | office create report.docx -
  printf 'Item,Cost\\nNets,340\\nFuel,615\\nTotal,=SUM(B2:B3)\\n' | office create budget.xlsx -
  printf '# Spring trip\\n\\n- Meet at 5:30\\n' | office create trip.pptx -

To change a document, change its source and create it again. Read one with: to-markdown FILE
`;

/** Markdown's inline marks as runs of text. */
function runs(text) {
  const out = [];
  let from = 0;
  for (const m of text.matchAll(/\*\*(.+?)\*\*|(?<![\w*])[*_](?=\S)([^*_]+?)[*_](?!\w)|`([^`]+)`/g)) {
    if (m.index > from) out.push({ text: text.slice(from, m.index) });
    out.push(m[1] !== undefined ? { text: m[1], bold: true } : m[2] !== undefined ? { text: m[2], italic: true } : { text: m[3], code: true });
    from = m.index + m[0].length;
  }
  if (from < text.length || !out.length) out.push({ text: text.slice(from) });
  return out;
}

/** Markdown as a flat list of blocks: heading, bullet, code (a line of it), table, text. */
function blocks(markdown) {
  const out = [], lines = markdown.split(/\r?\n/);
  let code = false, open = false; // open: the last text block takes the next line too
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i], trimmed = line.trim();
    if (/^(```|~~~)/.test(trimmed)) { code = !code; open = false; continue; }
    if (code) { out.push({ code: line }); continue; }
    const heading = /^(#{1,6})\s+(.*?)\s*#*$/.exec(trimmed), bullet = /^(\s*)[-*+]\s+(.*)$/.exec(line);
    if (heading) out.push({ heading: heading[1].length, text: heading[2] });
    else if (/^\|.*\|$/.test(trimmed)) {
      const rows = [];
      for (; i < lines.length && /^\|.*\|$/.test(lines[i].trim()); i++) {
        const cells = lines[i].trim().slice(1, -1).split(/(?<!\\)\|/).map(c => c.trim().replaceAll('\\|', '|'));
        if (!cells.every(c => /^:?-+:?$/.test(c))) rows.push(cells);
      }
      i--;
      if (rows.length) out.push({ table: rows });
    } else if (bullet) out.push({ bullet: Math.min(8, Math.floor(bullet[1].replaceAll('\t', '  ').length / 2)), text: bullet[2] });
    else if (trimmed && !/^([-*_])( ?\1){2,}$/.test(trimmed)) {
      if (open && !/^\d+[.)]\s/.test(trimmed)) { out.at(-1).text += ' ' + trimmed; continue; }
      out.push({ text: trimmed });
      open = true;
      continue;
    }
    open = false;
  }
  return out;
}

const wordRun = ({ code, ...run }) => code ? { ...run, font: 'Consolas' } : run;

function wordFrom(markdown) {
  // 9000 below: the width between the margins, in twentieths of a point
  const border = { style: 'single', size: 4, color: 'BFBFBF' };
  const children = blocks(markdown).map(b => {
    if (b.table) {
      const columns = Math.max(...b.table.map(r => r.length));
      return { table: { columnWidths: Array(columns).fill(Math.floor(9000 / columns)), borders: { top: border, bottom: border, left: border, right: border, insideHorizontal: border, insideVertical: border },
        rows: b.table.map((row, i) => ({ cells: Array.from({ length: columns }, (_, c) => ({ children: [{ paragraph: { children: runs(row[c] ?? '').map(r => wordRun(i ? r : { ...r, bold: true })) } }] })) })) } };
    }
    if (b.code !== undefined) return { paragraph: { children: [{ text: b.code, font: 'Consolas' }] } };
    return { paragraph: { ...(b.heading && { heading: `Heading${b.heading}` }), ...(b.bullet !== undefined && { bullet: { level: b.bullet } }), children: runs(b.text).map(wordRun) } };
  });
  return { sections: [{ children }] };
}

function slidesFrom(markdown) {
  const slides = [];
  for (const b of blocks(markdown)) {
    if (b.heading && b.heading <= 2) { slides.push({ title: b.text, body: [] }); continue; }
    if (!slides.length) slides.push({ title: '', body: [] });
    const { body } = slides.at(-1);
    if (b.table) body.push(...b.table.map(r => ({ text: r.join('   ') })));
    else body.push(b.code !== undefined ? { text: b.code, code: true } : b);
  }
  if (slides.length > MAX_SLIDES) throw new ShellError(`${slides.length} slides is too many (at most ${MAX_SLIDES}): each # or ## heading starts one`);
  const paragraph = (b, size) => ({
    ...(b.bullet !== undefined && { properties: { bullet: { type: 'char', char: '•' }, marginIndent: 342900 * (b.bullet + 1), indent: -342900 } }),
    children: (b.code ? [{ text: b.text, code: true }] : runs(b.text)).map(({ code, ...r }) => ({ ...r, size, ...(b.heading && { bold: true }), ...(code && { font: 'Consolas' }) })),
  });
  return { slides: slides.map(({ title, body }) => {
    const lines = body.reduce((n, b) => n + Math.max(1, Math.ceil(b.text.length / 60)), 0);
    const size = lines <= 8 ? 24 : lines <= 12 ? 18 : lines <= 18 ? 14 : 10; // what fits the slide
    const box = (y, height, paragraphs) => ({ shape: { x: '1.7cm', y, width: '30cm', height, textBody: { paragraphs } } });
    return { children: [...(title ? [box('1cm', '2.8cm', [paragraph({ text: title, heading: 1 }, 36)])] : []), ...(body.length ? [box(title ? '4.2cm' : '1cm', title ? '13.8cm' : '17cm', body.map(b => paragraph(b, size)))] : [])] };
  }) };
}

function csvRows(text) {
  const rows = [[]];
  let cell = '', quoted = false, was = false;
  const end = () => { rows.at(-1).push(was ? cell : cellValue(cell)); cell = ''; was = false; };
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quoted) { if (c !== '"') cell += c; else if (text[i + 1] === '"') { cell += '"'; i++; } else quoted = false; }
    else if (c === '"' && !cell) quoted = was = true;
    else if (c === ',') end();
    else if (c === '\n') { end(); rows.push([]); }
    else if (c !== '\r') cell += c;
  }
  if (cell || was || rows.at(-1).length) end(); else rows.pop();
  return rows;
}

/** A number only when nothing is lost by it: a postcode 01234 or a long account number stays text. */
const cellValue = s => /^-?(0|[1-9]\d{0,14})(\.\d+)?$/.test(s.trim()) ? Number(s) : s;

function bookFrom(rows) {
  const widths = [];
  for (const row of rows) row.forEach((v, i) => { widths[i] = Math.min(60, Math.max(widths[i] ?? 9, String(v).startsWith('=') ? 9 : String(v).length + 2)); });
  // a first row of words is a header
  if (rows.length > 1 && rows[0].every(v => typeof v === 'string' && !v.startsWith('='))) rows = [rows[0].map(value => ({ value, style: { font: { name: 'Calibri', size: 11, bold: true } } })), ...rows.slice(1)];
  return { worksheets: [{ name: 'Sheet1', columns: Array.from(widths, (width, i) => ({ min: i + 1, max: i + 1, width, customWidth: true })), rows }] };
}

/** The library leaves out a cell that is a bare value; an agent writes just that, so make it what was meant. */
function tidyBook(book) {
  if (!Array.isArray(book?.worksheets) || !book.worksheets.length) throw new ShellError('the JSON needs "worksheets": [{ "name": "Sheet1", "rows": [["Item", 5]] }]');
  for (const sheet of book.worksheets) {
    if (sheet.name !== undefined && !/^(?!')[^\\/?*[\]:]{1,31}(?<!')$/.test(sheet.name)) throw new ShellError(`${JSON.stringify(sheet.name)}: Excel doesn't take this sheet name (at most 31 characters, none of \\ / ? * [ ] :)`);
    sheet.rows = (sheet.rows ?? []).map(row => {
      const r = Array.isArray(row) ? { cells: row } : row;
      return { ...r, cells: (r.cells ?? []).map(c => c !== null && typeof c === 'object' ? c : typeof c === 'string' && /^=./.test(c) ? { formula: c.slice(1) } : c === null || c === '' ? {} : { value: c }) };
    });
  }
  return book;
}

// not allowed in a document's XML: control characters and halves of a pair
const CONTROL = /[\0-\x08\x0b\x0c\x0e-\x1f￾￿]|[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/g;
const FORMATS = {
  docx: { make: generateDocument, from: wordFrom },
  pptx: { make: generatePresentation, from: slidesFrom },
  xlsx: { make: data => generateWorkbook(tidyBook(data)), from: text => bookFrom(csvRows(text)) },
};

export function registerOffice(shell) {
  shell.register('office', async ctx => {
    const [verb, file, source, ...more] = ctx.args;
    if (verb === undefined || verb === 'help' || verb === '--help') { ctx.stdout.write(USAGE); return 0; }
    if (verb !== 'create' || !file || !source || more.length) throw new ShellError('usage: office create FILE.docx|FILE.xlsx|FILE.pptx SOURCE (see office --help)', 2);
    const type = /\.([a-z]+)$/i.exec(file)?.[1].toLowerCase(), format = Object.hasOwn(FORMATS, type ?? '') ? FORMATS[type] : null;
    if (!format) throw new ShellError(`${file}: the name has to end in .docx, .xlsx or .pptx`, 2);
    const text = source === '-' ? ctx.stdinText : ctx.fs.readText(ctx.resolvePath(source));
    if (text.length > MAX_SOURCE) throw new ShellError(`${source}: too long (over ${MAX_SOURCE} characters)`);
    if (!text.trim()) throw new ShellError(`${source}: nothing in it`);
    const json = /\.json$/i.test(source) || (source === '-' && /^\s*\{/.test(text));
    let data;
    try { data = json ? JSON.parse(text, (_, v) => typeof v === 'string' ? v.replace(CONTROL, '') : v) : format.from(text.replace(CONTROL, '')); }
    catch (e) { throw e instanceof ShellError ? e : new ShellError(`${source}: not valid JSON: ${e.message}`); }
    let bytes;
    try { bytes = new Uint8Array(await format.make(data)); } catch (e) { throw e instanceof ShellError ? e : new ShellError(`${source}: ${e.message}`); }
    ctx.fs.writeBytes(ctx.resolvePath(file), bytes);
    // read back, so that anything the library left out shows
    const reads = toMarkdown(bytes, `x.${type}`).trim();
    ctx.stdout.write(`Created ${file} (${bytes.length} bytes). It reads:\n\n${reads ? reads.slice(0, PREVIEW) + (reads.length > PREVIEW ? '\n[...]' : '') : '[empty: no text got in, check the source]'}\n`);
    return 0;
  }, 'Make a Word, Excel or PowerPoint file from Markdown, CSV or JSON', USAGE);
}
