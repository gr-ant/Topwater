// `api serve FOLDER`: an API from a folder in a machine, at the machine's address + /api/. The folder has a SQLite file
// and an api.json, which says what SQL each endpoint runs. The SQL is only ever the author's: what a caller sends is
// bound as values, never put into the text. The engine is the shell's own (../../typescript/src/sqlite).
import { ShellError } from '../../typescript/src/index.js';
import { SqliteDatabase } from '../../typescript/src/sqlite/database.js';
import { parse } from '../../typescript/src/sqlite/parse.js';
import { SqlError } from '../../typescript/src/sqlite/values.js';

export const SQL_MEMORY_MB = 48; // a Worker has 128 MB for everything
export const API_CALLS = 1000; // a day, for one machine: they don't count as its 200 calls
const STATE = '.api-serving'; // in the home folder: which folder is served, so it is kept, and undone, with the machine's other files
const MAX_CONFIG = 256 << 10, MAX_ENDPOINTS = 200, MAX_ANSWER = 2 << 20, MAX_MS = 10_000; // characters, except the time
const ALLOWED = { GET: ['select'], POST: ['select', 'insert', 'update', 'delete'] };
const USAGE = `usage: api serve FOLDER   serve the API that FOLDER describes, at this machine's address + /api/
       api stop           stop serving it
       api                say what is served

FOLDER holds a SQLite file and api.json, which gives each endpoint one SQL statement. Write SQL in a heredoc, as here,
so that its quotes, such as in 'Grandma''s', can't break the command:

  mkdir shop
  sqlite3 shop/data.db <<'END'
  create table orders(id integer primary key, sku text not null, qty integer check (qty > 0));
  END
  cat > shop/api.json <<'END'
  { "database": "data.db",
    "endpoints": {
      "GET /orders": { "sql": "select * from orders where sku = :sku" },
      "POST /orders": { "sql": "insert into orders(sku, qty) values (:sku, :qty)" } } }
  END
  api serve shop

Then:
  curl -d '{"sku":"net","qty":3}' ADDRESS/api/orders
  curl 'ADDRESS/api/orders?sku=net'
  curl ADDRESS/api/                    lists the endpoints and the values they take: show this to whoever will call them

A GET runs a select; a POST runs an insert, update, delete or select. :name takes the caller's value of that name, from the
URL (GET) or from a JSON object or form (POST), and is only ever a value, never SQL. Rows come back as JSON.

- The caller has to send every value. For a filter that can be left empty: where :sku = '' or sku = :sku, called with ?sku=
- To search for part of a name, with capitals or not: where name like '%' || :name || '%'
- Paths are fixed, so an id is a value too: /order?id=1, not /order/1.
- An endpoint can't create or change tables: do that here with sqlite3, before or while the API is served. The files are
  used as they are when a call comes, so changes to them and to api.json count at once.
- An error comes as {"error": "..."}: 400 for a missing or wrong value, 404 for no such endpoint, 409 when a rule of the table
  refuses it, such as check (qty > 0), unique or references. Give your tables such rules.
- A write that matched no row is not an error: it answers with "changes":0.
- A tool that can only open URLs can read with GET, and add data by running sqlite3 here:
  ADDRESS?run=sqlite3 shop/data.db "insert into orders(sku, qty) values ('net', 3)"

It answers for 30 days after its last use, and takes ${API_CALLS} calls a day. SQL may use ${SQL_MEMORY_MB} MB of memory, and a value or
an answer can have 2 MB. The API only ever answers JSON: files in the machine come out at ADDRESS/FILE as downloads,
never as web pages.
Whoever has the address can also run commands in the machine: give it only to people and programs you trust with that.
`;

class ConfigError extends Error {}
const home = shell => `/home/${shell.options.user}`;

/** The folder being served, or null. */
export function servedFolder(shell) {
  try { return shell.fs.as(shell.options.user).readText(`${home(shell)}/${STATE}`) || null; } catch (e) { if (e instanceof ShellError) return null; throw e; }
}

/** Reads and checks api.json. */
function readConfig(shell, folder) {
  const fs = shell.fs.as(shell.options.user);
  let text, config;
  try { text = fs.readText(`${folder}/api.json`); } catch (e) { if (e instanceof ShellError) throw new ConfigError(`cannot read ${folder}/api.json`); throw e; }
  if (text.length > MAX_CONFIG) throw new ConfigError('api.json is too long: 256 KB is the most');
  try { config = JSON.parse(text); } catch (e) { throw new ConfigError(`api.json is not valid JSON: ${e.message}`); }
  const { database, endpoints } = config ?? {};
  if (typeof database !== 'string' || !database || /[\0:]/.test(database)) throw new ConfigError('api.json needs "database", the name of the SQLite file, such as "data.db"');
  if (!endpoints || typeof endpoints !== 'object' || Array.isArray(endpoints)) throw new ConfigError('api.json needs "endpoints", such as {"GET /orders": {"sql": "select * from orders"}}');
  const all = new Map();
  for (const [name, value] of Object.entries(endpoints)) {
    if (!/^(GET|POST) \/[\w.~-]+(\/[\w.~-]+)*$/.test(name) || name.length > 200) throw new ConfigError(`${JSON.stringify(name.slice(0, 100))} is not an endpoint: write GET or POST and a path, such as "GET /orders"`);
    if (typeof value?.sql !== 'string') throw new ConfigError(`${name} needs "sql"`);
    all.set(name, value.sql);
  }
  if (all.size === 0 || all.size > MAX_ENDPOINTS) throw new ConfigError(`api.json needs from 1 to ${MAX_ENDPOINTS} endpoints`);
  return { path: database.startsWith('/') ? database : `${folder}/${database}`, endpoints: all };
}

/** Opens the database, for as long as `work` takes. It is saved when `work` returns and the caller may write. */
function withDatabase(shell, path, write, work) {
  const fs = shell.fs.as(shell.options.user), end = Date.now() + MAX_MS, trouble = [];
  if (!fs.isFile(path)) throw new ConfigError(`there is no database at ${path}: make it with sqlite3`);
  const db = SqliteDatabase.open({ fs, shell, resolvePath: p => p, remainingMs: () => end - Date.now(), stderr: { write: s => trouble.push(s) } }, { maxMemoryMb: SQL_MEMORY_MB, budget: { used: 0 } }, path, !write);
  if (typeof db === 'string') throw new ConfigError(db);
  let done = false;
  try {
    db.engine.query('pragma foreign_keys = on'); // SQLite leaves references unchecked otherwise, and an endpoint can't ask for it
    const result = work(db);
    done = true;
    return result;
  } finally {
    db.close(done && write);
    if (done && trouble.length) throw new Error(`not saved: ${trouble.join('').trim()}`);
  }
}

/** The endpoint's statement, checked before the engine compiles it: one, and of a kind its method may run. */
function prepare(db, name, sql) {
  const { statement: first, params, next } = parse(sql, 0), allowed = ALLOWED[name.split(' ')[0]];
  if (!first) throw new ConfigError(`${name}: there is no SQL`);
  if (!allowed.includes(first.k)) throw new ConfigError(`${name}: a ${name.split(' ')[0]} can only run ${allowed.length > 1 ? 'an insert, update, delete or select' : 'a select'}`);
  if (parse(sql, next).statement) throw new ConfigError(`${name}: write one SQL statement, not more`);
  const names = params.map(n => {
    if (!/^[:@$]\w+$/.test(n)) throw new ConfigError(`${name}: give each value a name, such as :sku`);
    return n.slice(1);
  });
  return { statement: db.prepare(sql), names };
}

const count = n => `${n} endpoint${n === 1 ? '' : 's'}`;

export function registerApi(shell) {
  shell.register('api', ctx => {
    const say = text => { ctx.stdout.write(text); return 0; }, fail = text => { ctx.stderr.write(`api: ${text}\n`); return 1; };
    const [what, folder, ...more] = ctx.args, fs = shell.fs.as(shell.options.user), state = `${home(shell)}/${STATE}`, served = servedFolder(shell);
    if (what === '--help' || what === '-h' || what === 'help') return say(USAGE);
    if (what === undefined) return say(served ? `Serving ${served} at this machine's address + /api/\n` : 'Not serving anything. See: api --help\n');
    if (what === 'stop' && folder === undefined) {
      if (!served) return say('Nothing was being served.\n');
      fs.delete(state);
      return say('Stopped. The machine is now deleted 10 minutes after its last command.\n');
    }
    if (what !== 'serve' || folder === undefined || more.length) { ctx.stderr.write(USAGE); return 2; }
    try {
      const path = ctx.resolvePath(folder), { path: file, endpoints } = readConfig(shell, path);
      const lines = withDatabase(shell, file, false, db => [...endpoints].map(([name, sql]) => {
        try { const { names } = prepare(db, name, sql); return `  ${name}${names.length ? `   takes ${names.join(', ')}` : ''}\n`; } catch (e) { if (e instanceof SqlError) throw new ConfigError(`${name}: ${e.message}`); throw e; }
      }));
      fs.writeText(state, path);
      return say(`Serving ${count(endpoints.size)} at this machine's address + /api/ (such as ADDRESS/api${[...endpoints.keys()][0].split(' ')[1]}):\n${lines.join('')}It answers for 30 days after its last use. Whoever has the address can also run commands here.\n`);
    } catch (e) {
      if (e instanceof ConfigError || e instanceof SqlError || e instanceof ShellError || e instanceof RangeError) return fail(e.message);
      throw e;
    }
  }, 'serve an API from a folder with a SQLite file and an api.json', USAGE);
}

/** What a caller sent, as names and values: the URL's part after ? for a GET, else the body. Null when it isn't an object or a form. */
function parseSent(method, text, type) {
  if (!text.trim()) return {};
  if (method === 'GET') return Object.fromEntries(new URLSearchParams(text));
  if (/^application\/json\b/i.test(type) || text.trimStart().startsWith('{')) { // curl -d says it is a form, whatever it is
    try { const value = JSON.parse(text); return value && typeof value === 'object' && !Array.isArray(value) ? value : null; } catch { return null; }
  }
  return Object.fromEntries(new URLSearchParams(text));
}

function toSql(v) {
  if (v === null || typeof v === 'string') return v;
  if (typeof v === 'boolean') return v ? 1n : 0n;
  if (typeof v === 'number') return Number.isSafeInteger(v) ? BigInt(v) : v;
  return undefined; // a list or an object
}
function toJson(v) {
  if (typeof v === 'bigint') return Number.isSafeInteger(Number(v)) ? Number(v) : String(v); // a program would read a longer one wrong
  if (v instanceof Uint8Array) return v.toBase64 ? v.toBase64() : btoa(Array.from(v, b => String.fromCharCode(b)).join(''));
  return typeof v === 'number' && !Number.isFinite(v) ? null : v;
}

/** One call. `path`: what comes after /api, `text` and `type`: what was sent, and its Content-Type. Gives `{ status, body, changed }`; `body` is JSON text. */
export function callApi(shell, folder, method, path, text, type) {
  const answer = (status, value, changed = false) => ({ status, body: JSON.stringify(value), changed });
  try {
    const { path: file, endpoints } = readConfig(shell, folder), name = `${method} ${path}`, sql = endpoints.get(name);
    if (path === '/' && method === 'GET') {
      return answer(200, { endpoints: withDatabase(shell, file, false, db => [...endpoints].map(([n, s]) => { const [m, p] = n.split(' '); return { method: m, path: p, values: prepare(db, n, s).names }; })) });
    }
    if (sql === undefined) return endpoints.has(`${method === 'GET' ? 'POST' : 'GET'} ${path}`) ? answer(405, { error: `Use ${method === 'GET' ? 'POST' : 'GET'} for ${path}.` }) : answer(404, { error: 'There is no such endpoint. GET /api/ lists them.' });
    const sent = parseSent(method, text, type);
    if (!sent) return answer(400, { error: 'Send a JSON object, such as {"sku":"net"}, or a form.' });
    return withDatabase(shell, file, method === 'POST', db => {
      const { statement, names } = prepare(db, name, sql), missing = names.filter(n => !Object.hasOwn(sent, n));
      if (missing.length) return answer(400, { error: `Missing: ${missing.join(', ')}` });
      const values = names.map(n => toSql(sent[n])), wrong = names.filter((_, i) => values[i] === undefined);
      if (wrong.length) return answer(400, { error: `Send one value, not a list or an object: ${wrong.join(', ')}` });
      const { columns } = statement, rows = [];
      let size = 2;
      for (const row of statement.rows(values)) {
        const text = JSON.stringify(Object.fromEntries(columns.map((c, i) => [c, toJson(row[i])])));
        if ((size += text.length + 1) > MAX_ANSWER) throw new SqlError('the answer is over 2 MB: add a limit to the SQL', 18);
        rows.push(text);
      }
      const { k } = statement.statement;
      if (k === 'select' || columns.length) return { status: 200, body: `[${rows.join(',')}]`, changed: k !== 'select' };
      const [[changes, id]] = db.engine.query('select changes(), last_insert_rowid()');
      return answer(200, { changes: toJson(changes), ...k === 'insert' && { lastInsertRowid: toJson(id) } }, true);
    });
  } catch (e) {
    if (e instanceof SqlError) return answer(e.code === 19 ? 409 : e.code === 20 ? 400 : [7, 9, 18].includes(e.code) ? 503 : 500, { error: e.code === 7 ? 'That query needs too much memory.' : e.message });
    if (e instanceof ConfigError) return answer(500, { error: `The API is not set up right: ${e.message}` });
    if (e instanceof ShellError || e instanceof RangeError) return answer(500, { error: e.message });
    throw e;
  }
}
